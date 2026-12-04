#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using OCRLibrary;

namespace MisakaTranslator_WPF
{
    public sealed class QuickOcrResult
    {
        public bool Ok { get; set; }
        public bool UsedHighAccuracy { get; set; }
        public string EngineTag { get; set; } = "";
        public List<OcrTextBlock> Blocks { get; set; } = new List<OcrTextBlock>();
        public string Text { get; set; } = "";
        public long ElapsedMs { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// 纯本地快捷提字服务（不经过任何大模型或网络翻译）：
    /// 1) 优先使用 PP-OCRv4 (RapidOnnxOCR) 高精度离线检测每行精确坐标与文本；
    /// 2) 未下载离线模型时，无缝降级为免弹窗多语言增强版 WindowsOCR；
    /// 3) 按行坐标智能拼接横行间距与段落换行。
    /// </summary>
    public static class QuickOcrService
    {
        public static async Task<QuickOcrResult> ExtractAsync(Bitmap source, string? preferredLang = null)
        {
            if (source == null)
                return new QuickOcrResult { Ok = false, Message = "输入图像为空" };

            var sw = Stopwatch.StartNew();
            string lang = string.IsNullOrWhiteSpace(preferredLang)
                ? (Common.appSettings?.GlobalOCRLang ?? "zh-cn")
                : preferredLang!;

            // 1. 优先尝试 PP-OCRv4 高精度本地推理
            if (RapidModelManager.IsReady)
            {
                try
                {
                    var rapid = new RapidOnnxOCR();
                    rapid.SetOCRSourceLang(lang);
                    if (rapid.OCR_Init("", ""))
                    {
                        var blocks = await rapid.RecognizeWithBoundsAsync(source);
                        if (string.IsNullOrEmpty(rapid.GetLastError()))
                        {
                            sw.Stop();
                            string text = FormatBlocksAsText(blocks);
                            return new QuickOcrResult
                            {
                                Ok = true,
                                UsedHighAccuracy = true,
                                EngineTag = "PP-OCRv4 离线高精度",
                                Blocks = blocks,
                                Text = text,
                                ElapsedMs = sw.ElapsedMilliseconds,
                                Message = blocks.Count > 0
                                    ? $"PP-OCRv4 识别 {blocks.Count} 行 · {text.Length} 字 ({sw.ElapsedMilliseconds}ms)"
                                    : $"未检测到文字 ({sw.ElapsedMilliseconds}ms)"
                            };
                        }
                    }
                }
                catch
                {
                    // RapidOCR 异常时静默降级至 WindowsOCR
                }
            }

            // 2. 零依赖回退：免弹窗增强版 WindowsOCR
            var (winBlocks, usedLang, winErr) = await WindowsOCR.RecognizeSilentWithBoundsAsync(source, lang);
            sw.Stop();
            if (!string.IsNullOrEmpty(winErr) && winBlocks.Count == 0)
            {
                return new QuickOcrResult
                {
                    Ok = false,
                    UsedHighAccuracy = false,
                    EngineTag = "WindowsOCR",
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Message = winErr
                };
            }

            string winText = FormatBlocksAsText(winBlocks);
            string tag = string.IsNullOrEmpty(usedLang) ? "WindowsOCR" : $"WindowsOCR ({usedLang})";
            string modelHint = RapidModelManager.IsReady ? "" : " · 可下载 PP-OCRv4 提升精度";
            return new QuickOcrResult
            {
                Ok = true,
                UsedHighAccuracy = false,
                EngineTag = tag,
                Blocks = winBlocks,
                Text = winText,
                ElapsedMs = sw.ElapsedMilliseconds,
                Message = winBlocks.Count > 0
                    ? $"{tag} 识别 {winBlocks.Count} 行 · {winText.Length} 字 ({sw.ElapsedMilliseconds}ms){modelHint}"
                    : $"未检测到文字 ({sw.ElapsedMilliseconds}ms)"
            };
        }

        public static string FormatBlocksAsText(IReadOnlyList<OcrTextBlock> blocks)
        {
            if (blocks == null || blocks.Count == 0)
                return string.Empty;

            var valid = blocks
                .Where(b => b != null && !string.IsNullOrWhiteSpace(b.Text))
                .Select(b => b.Clone())
                .ToList();

            if (valid.Count == 0)
                return string.Empty;

            valid.Sort((a, b) =>
            {
                float tol = Math.Max(8f, Math.Min(a.Bounds.Height, b.Bounds.Height) * 0.45f);
                if (Math.Abs(a.Bounds.Top - b.Bounds.Top) <= tol)
                    return a.Bounds.Left.CompareTo(b.Bounds.Left);
                return a.Bounds.Top.CompareTo(b.Bounds.Top);
            });

            var sb = new StringBuilder();
            for (int i = 0; i < valid.Count; i++)
            {
                var cur = valid[i];
                string lineText = cur.Text.Trim();
                if (sb.Length > 0)
                {
                    var prev = valid[i - 1];
                    float rowH = Math.Max(10f, Math.Min(prev.Bounds.Height, cur.Bounds.Height));
                    float prevCy = prev.Bounds.Top + prev.Bounds.Height * 0.5f;
                    float curCy = cur.Bounds.Top + cur.Bounds.Height * 0.5f;
                    bool sameVisualRow = Math.Abs(curCy - prevCy) <= rowH * 0.5f
                                         && cur.Bounds.Left >= prev.Bounds.Left - rowH * 0.3f;
                    if (sameVisualRow)
                    {
                        double hGap = cur.Bounds.Left - prev.Bounds.Right;
                        if (hGap > rowH * 1.4) sb.Append("  ");
                        else if (hGap > rowH * 0.12) sb.Append(" ");
                    }
                    else
                    {
                        double vGap = cur.Bounds.Top - prev.Bounds.Bottom;
                        sb.Append(vGap > rowH * 1.15 ? "\n\n" : "\n");
                    }
                }
                sb.Append(lineText);
            }

            return sb.ToString();
        }
    }
}
