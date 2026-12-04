#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OCRLibrary
{
    public sealed class RapidModelSpec
    {
        public string FileName { get; }
        public string[] CandidateUrls { get; }
        public long MinBytes { get; }

        public RapidModelSpec(string fileName, long minBytes, params string[] candidateUrls)
        {
            FileName = fileName;
            MinBytes = minBytes;
            CandidateUrls = candidateUrls;
        }
    }

    /// <summary>
    /// 离线高精度 PP-OCRv4 ONNX 模型发现与一键下载管理器（优先国内 ModelScope CDN，自动回退 HuggingFace）。
    /// </summary>
    public static class RapidModelManager
    {
        public const string DetFileName = "ch_PP-OCRv4_det_mobile.onnx";
        public const string ClsFileName = "ch_ppocr_mobile_v2.0_cls_mobile.onnx";
        public const string RecFileName = "ch_PP-OCRv4_rec_mobile.onnx";

        public static readonly RapidModelSpec[] RequiredSpecs =
        {
            new RapidModelSpec(
                DetFileName,
                1_000_000,
                "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master/onnx/PP-OCRv4/det/ch_PP-OCRv4_det_mobile.onnx",
                "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_det_infer.onnx"),
            new RapidModelSpec(
                ClsFileName,
                200_000,
                "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master/onnx/PP-OCRv4/cls/ch_ppocr_mobile_v2.0_cls_mobile.onnx",
                "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv3/ch_ppocr_mobile_v2.0_cls_train.onnx"),
            new RapidModelSpec(
                RecFileName,
                2_000_000,
                "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/master/onnx/PP-OCRv4/rec/ch_PP-OCRv4_rec_mobile.onnx",
                "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_rec_infer.onnx")
        };

        private static readonly SemaphoreSlim DownloadLock = new SemaphoreSlim(1, 1);

        public static string GetDefaultModelDir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DDDTranslator",
                "ocr_models",
                "ppocrv4");
        }

        public static string? ResolveModelDir()
        {
            string? embeddedDir = AppDomain.CurrentDomain.GetData("RapidOcrModelDir") as string;
            string[] candidates =
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocr_models", "ppocrv4"),
                Path.Combine(Environment.CurrentDirectory, "ocr_models", "ppocrv4"),
                embeddedDir ?? "",
                GetDefaultModelDir()
            };

            foreach (string dir in candidates)
            {
                if (IsDirReady(dir))
                    return dir;
            }
            return null;
        }

        public static bool IsReady => ResolveModelDir() != null;

        public static bool IsDirReady(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return false;

            // det 和 rec 为必需模型；cls 为可选方向分类模型
            return IsFileValid(Path.Combine(dir, DetFileName), RequiredSpecs[0].MinBytes)
                && IsFileValid(Path.Combine(dir, RecFileName), RequiredSpecs[2].MinBytes);
        }

        private static bool IsFileValid(string path, long minBytes)
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length >= minBytes;
            }
            catch
            {
                return false;
            }
        }

        public static (string DetPath, string? ClsPath, string RecPath)? GetModelPaths()
        {
            string? dir = ResolveModelDir();
            if (dir == null) return null;
            string det = Path.Combine(dir, DetFileName);
            string rec = Path.Combine(dir, RecFileName);
            string cls = Path.Combine(dir, ClsFileName);
            return (det, IsFileValid(cls, RequiredSpecs[1].MinBytes) ? cls : null, rec);
        }

        public static long GetInstalledSizeBytes()
        {
            string? dir = ResolveModelDir();
            if (dir == null) return 0;
            long total = 0;
            foreach (var spec in RequiredSpecs)
            {
                string p = Path.Combine(dir, spec.FileName);
                if (File.Exists(p))
                    total += new FileInfo(p).Length;
            }
            return total;
        }

        public static async Task<(bool Ok, string Message)> DownloadModelsAsync(
            IProgress<(string Stage, double Percent)>? progress = null,
            CancellationToken ct = default)
        {
            await DownloadLock.WaitAsync(ct);
            try
            {
                string dir = GetDefaultModelDir();
                Directory.CreateDirectory(dir);
                if (IsDirReady(dir))
                {
                    progress?.Report(("PP-OCRv4 离线模型已就绪", 100));
                    return (true, "PP-OCRv4 离线模型已就绪");
                }

                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("DDDTranslator/3.0");

                for (int i = 0; i < RequiredSpecs.Length; i++)
                {
                    var spec = RequiredSpecs[i];
                    string targetPath = Path.Combine(dir, spec.FileName);
                    if (IsFileValid(targetPath, spec.MinBytes))
                    {
                        progress?.Report(($"已存在 {spec.FileName}", (i + 1) * 100.0 / RequiredSpecs.Length));
                        continue;
                    }

                    Exception? lastEx = null;
                    bool downloaded = false;
                    foreach (string url in spec.CandidateUrls)
                    {
                        string tmpPath = targetPath + ".downloading";
                        try
                        {
                            progress?.Report(($"正在下载 {spec.FileName} ({i + 1}/{RequiredSpecs.Length})…", i * 100.0 / RequiredSpecs.Length));
                            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                            resp.EnsureSuccessStatusCode();

                            long? totalLen = resp.Content.Headers.ContentLength;
                            using (var src = await resp.Content.ReadAsStreamAsync())
                            using (var dst = File.Create(tmpPath))
                            {
                                var buf = new byte[65536];
                                long readTotal = 0;
                                int read;
                                while ((read = await src.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                                {
                                    await dst.WriteAsync(buf, 0, read, ct);
                                    readTotal += read;
                                    if (totalLen.HasValue && totalLen.Value > 0)
                                    {
                                        double fileFrac = (double)readTotal / totalLen.Value;
                                        double overall = (i + fileFrac) * 100.0 / RequiredSpecs.Length;
                                        progress?.Report(($"正在下载 {spec.FileName} ({readTotal / 1048576.0:F1}/{totalLen.Value / 1048576.0:F1} MB)…", overall));
                                    }
                                }
                            }

                            if (!IsFileValid(tmpPath, spec.MinBytes))
                                throw new InvalidDataException($"下载文件体积异常：{spec.FileName}");

                            if (File.Exists(targetPath))
                                File.Delete(targetPath);
                            File.Move(tmpPath, targetPath);
                            downloaded = true;
                            break;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            lastEx = ex;
                            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                        }
                    }

                    if (!downloaded)
                    {
                        return (false, $"模型 {spec.FileName} 下载失败：{lastEx?.Message ?? "网络异常"}");
                    }
                }

                progress?.Report(("PP-OCRv4 离线高精度模型就绪", 100));
                return (true, $"PP-OCRv4 离线高精度模型已安装（{GetInstalledSizeBytes() / 1048576.0:F1} MB）");
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消模型下载");
            }
            catch (Exception ex)
            {
                return (false, $"模型下载异常：{ex.Message}");
            }
            finally
            {
                DownloadLock.Release();
            }
        }
    }
}
