#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace OCRLibrary
{
    /// <summary>
    /// 纯 C# 实现的 RapidOCR (PP-OCRv4 Mobile ONNX) 离线高精度文字识别引擎：
    /// 无需 Python / OpenCvSharp / 大型外部推理框体，直接基于 ONNX Runtime + GDI+ 完成
    /// DBNet 文本框检测 -> 旋转框透视矫正 -> 方向分类 -> SVTR/CRNN CTC 解码。
    /// </summary>
    public class RapidOnnxOCR : OCREngine
    {
        private sealed class EngineBundle : IDisposable
        {
            public string Key { get; }
            public InferenceSession DetSession { get; }
            public InferenceSession? ClsSession { get; }
            public InferenceSession RecSession { get; }
            public string DetInputName { get; }
            public string? ClsInputName { get; }
            public string RecInputName { get; }
            public string[] CharDict { get; }

            public EngineBundle(string key, InferenceSession det, InferenceSession? cls, InferenceSession rec, string[] dict)
            {
                Key = key;
                DetSession = det;
                ClsSession = cls;
                RecSession = rec;
                DetInputName = FirstKey(det.InputMetadata, "x");
                ClsInputName = cls != null ? FirstKey(cls.InputMetadata, "x") : null;
                RecInputName = FirstKey(rec.InputMetadata, "x");
                CharDict = dict;
            }

            private static string FirstKey(IReadOnlyDictionary<string, NodeMetadata> meta, string fallback)
            {
                foreach (var k in meta.Keys) return k;
                return fallback;
            }

            public void Dispose()
            {
                DetSession.Dispose();
                ClsSession?.Dispose();
                RecSession.Dispose();
            }
        }

        private readonly struct BoxQuad
        {
            public readonly PointF TL, TR, BR, BL;
            public readonly float Score;

            public BoxQuad(PointF tl, PointF tr, PointF br, PointF bl, float score)
            {
                TL = tl; TR = tr; BR = br; BL = bl; Score = score;
            }

            public Rectangle BoundingInt(int maxW, int maxH)
            {
                float minX = Math.Min(Math.Min(TL.X, TR.X), Math.Min(BR.X, BL.X));
                float minY = Math.Min(Math.Min(TL.Y, TR.Y), Math.Min(BR.Y, BL.Y));
                float maxX = Math.Max(Math.Max(TL.X, TR.X), Math.Max(BR.X, BL.X));
                float maxY = Math.Max(Math.Max(TL.Y, TR.Y), Math.Max(BR.Y, BL.Y));
                int x = Math.Max(0, (int)Math.Floor(minX));
                int y = Math.Max(0, (int)Math.Floor(minY));
                int r = Math.Min(maxW, (int)Math.Ceiling(maxX));
                int b = Math.Min(maxH, (int)Math.Ceiling(maxY));
                return new Rectangle(x, y, Math.Max(1, r - x), Math.Max(1, b - y));
            }
        }

        private static readonly object BundleLock = new object();
        private static EngineBundle? _cachedBundle;

        private string _customModelDir = "";

        public override void SetOCRSourceLang(string lang)
        {
            // ch_PP-OCRv4_rec_mobile 原生兼顾简体中文、繁体、英文、数字及常见日文假名汉字
        }

        public override bool OCR_Init(string param1 = "", string param2 = "")
        {
            _customModelDir = (param1 ?? "").Trim();
            try
            {
                EnsureBundle();
                errorInfo = null;
                return true;
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
                return false;
            }
        }

        public override Task<string> OCRProcessAsync(Bitmap img)
        {
            return Task.Run(() =>
            {
                var blocks = RecognizeWithBoundsSync(img);
                if (blocks.Count == 0)
                    return errorInfo != null ? null! : string.Empty;
                return FormatBlocksAsText(blocks);
            });
        }

        public Task<List<OcrTextBlock>> RecognizeWithBoundsAsync(Bitmap img)
        {
            return Task.Run(() => RecognizeWithBoundsSync(img));
        }

        public static string FormatBlocksAsText(IReadOnlyList<OcrTextBlock> blocks)
        {
            if (blocks == null || blocks.Count == 0) return string.Empty;
            var sorted = new List<OcrTextBlock>(blocks);
            sorted.Sort((a, b) =>
            {
                float avgH = Math.Max(10f, Math.Min(a.Bounds.Height, b.Bounds.Height));
                if (Math.Abs(a.Bounds.Top - b.Bounds.Top) <= avgH * 0.45f)
                    return a.Bounds.Left.CompareTo(b.Bounds.Left);
                return a.Bounds.Top.CompareTo(b.Bounds.Top);
            });

            var sb = new StringBuilder();
            for (int i = 0; i < sorted.Count; i++)
            {
                var cur = sorted[i];
                if (string.IsNullOrWhiteSpace(cur.Text)) continue;
                if (sb.Length > 0)
                {
                    var prev = sorted[i - 1];
                    float rowH = Math.Max(10f, Math.Min(prev.Bounds.Height, cur.Bounds.Height));
                    float prevCy = prev.Bounds.Top + prev.Bounds.Height * 0.5f;
                    float curCy = cur.Bounds.Top + cur.Bounds.Height * 0.5f;
                    bool sameVisualRow = Math.Abs(curCy - prevCy) <= rowH * 0.5f
                                         && cur.Bounds.Left >= prev.Bounds.Left - rowH * 0.3f;
                    if (sameVisualRow)
                    {
                        int hGap = cur.Bounds.Left - prev.Bounds.Right;
                        if (hGap > rowH * 1.4f) sb.Append("  ");
                        else if (hGap > rowH * 0.12f) sb.Append(" ");
                    }
                    else
                    {
                        sb.Append("\n");
                    }
                }
                sb.Append(cur.Text.Trim());
            }
            return sb.ToString();
        }

        private List<OcrTextBlock> RecognizeWithBoundsSync(Bitmap img)
        {
            var result = new List<OcrTextBlock>();
            if (img == null)
            {
                errorInfo = "输入图片为空";
                return result;
            }

            EngineBundle bundle;
            try
            {
                bundle = EnsureBundle();
                errorInfo = null;
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
                return result;
            }

            try
            {
                // 四周加少量白边，避免贴边文字被 DBNet 边缘响应截断；同时放大过小图像提高小字检测率
                const int borderPad = 16;
                float upscale = 1f;
                int minDim = Math.Min(img.Width, img.Height);
                int maxDim = Math.Max(img.Width, img.Height);
                if (minDim < 80 && maxDim < 600)
                    upscale = 2f;

                int workW = Math.Max(1, (int)Math.Round(img.Width * upscale)) + borderPad * 2;
                int workH = Math.Max(1, (int)Math.Round(img.Height * upscale)) + borderPad * 2;

                using var workBmp = new Bitmap(workW, workH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(workBmp))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = upscale > 1f ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(img,
                        new Rectangle(borderPad, borderPad, workW - borderPad * 2, workH - borderPad * 2),
                        0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
                }

                var workBytes = LockBgraBytes(workBmp, out int workStride);
                var boxes = DetectTextBoxes(bundle, workBytes, workStride, workW, workH);

                if (boxes.Count == 0)
                {
                    // 单行极短/极窄截图未触发检测时，回退整张裁剪框直接送 Rec 模型尝试识别
                    boxes.Add(new BoxQuad(
                        new PointF(borderPad, borderPad),
                        new PointF(workW - borderPad, borderPad),
                        new PointF(workW - borderPad, workH - borderPad),
                        new PointF(borderPad, workH - borderPad),
                        1.0f));
                }

                foreach (var quad in boxes)
                {
                    var (cropBgra, cropW, cropH, isVertical) = CropRotatedQuad(workBytes, workStride, workW, workH, quad);
                    if (cropW < 3 || cropH < 3) continue;

                    if (bundle.ClsSession != null && bundle.ClsInputName != null && !isVertical)
                    {
                        if (ShouldFlip180(bundle.ClsSession, bundle.ClsInputName, cropBgra, cropW, cropH))
                            RotateBgra180InPlace(cropBgra, cropW, cropH);
                    }

                    var (text, conf, charCenters) = RecognizeTextLine(bundle, cropBgra, cropW, cropH);
                    if (string.IsNullOrWhiteSpace(text) || conf < 0.42f)
                        continue;

                    string trimmed = text.Trim();
                    // 同步裁掉首尾空格对应的 center
                    int leadTrim = 0;
                    while (leadTrim < text.Length && char.IsWhiteSpace(text[leadTrim])) leadTrim++;
                    int tailTrim = text.Length - 1;
                    while (tailTrim >= leadTrim && char.IsWhiteSpace(text[tailTrim])) tailTrim--;

                    List<OcrCharSpan>? charSpans = null;
                    if (!isVertical && charCenters.Count == text.Length && tailTrim >= leadTrim)
                    {
                        var trimmedCenters = new List<(char Ch, float CenterRel)>(trimmed.Length);
                        for (int k = leadTrim; k <= tailTrim; k++)
                            trimmedCenters.Add(charCenters[k]);
                        if (trimmedCenters.Count == trimmed.Length)
                            charSpans = OcrTextBlock.BuildCharSpansFromCenters(trimmedCenters);
                    }

                    // 还原回原图坐标（扣除 borderPad 与 upscale）
                    var wb = quad.BoundingInt(workW, workH);
                    float ox = Math.Max(0f, (wb.Left - borderPad) / upscale);
                    float oy = Math.Max(0f, (wb.Top - borderPad) / upscale);
                    float orr = Math.Min(img.Width, (wb.Right - borderPad) / upscale);
                    float ob = Math.Min(img.Height, (wb.Bottom - borderPad) / upscale);
                    if (orr - ox < 2 || ob - oy < 2) continue;

                    var origBounds = new Rectangle(
                        (int)Math.Floor(ox),
                        (int)Math.Floor(oy),
                        Math.Max(2, (int)Math.Ceiling(orr - ox)),
                        Math.Max(2, (int)Math.Ceiling(ob - oy)));

                    result.Add(new OcrTextBlock
                    {
                        Bounds = origBounds,
                        Text = trimmed,
                        LineCount = 1,
                        SourceLineHeight = origBounds.Height,
                        IsVertical = isVertical && trimmed.Length >= 2,
                        CharSpans = charSpans
                    });
                }

                // 阅读顺序排序（按行顶 Y 粗分桶 + 左坐标 X）
                result.Sort((a, b) =>
                {
                    float rowTol = Math.Max(8f, Math.Min(a.Bounds.Height, b.Bounds.Height) * 0.45f);
                    if (Math.Abs(a.Bounds.Top - b.Bounds.Top) <= rowTol)
                        return a.Bounds.Left.CompareTo(b.Bounds.Left);
                    return a.Bounds.Top.CompareTo(b.Bounds.Top);
                });
            }
            catch (Exception ex)
            {
                errorInfo = $"RapidOCR 推理失败：{ex.Message}";
            }

            return result;
        }

        private EngineBundle EnsureBundle()
        {
            string? detPath = null;
            string? clsPath = null;
            string? recPath = null;

            if (!string.IsNullOrWhiteSpace(_customModelDir) && RapidModelManager.IsDirReady(_customModelDir))
            {
                detPath = Path.Combine(_customModelDir, RapidModelManager.DetFileName);
                string c = Path.Combine(_customModelDir, RapidModelManager.ClsFileName);
                clsPath = File.Exists(c) ? c : null;
                recPath = Path.Combine(_customModelDir, RapidModelManager.RecFileName);
            }
            else
            {
                var found = RapidModelManager.GetModelPaths();
                if (found.HasValue)
                    (detPath, clsPath, recPath) = found.Value;
            }

            if (detPath == null || recPath == null)
                throw new FileNotFoundException("尚未下载 PP-OCRv4 离线高精度模型，请点击设置或提字浮窗中的「下载离线模型」按钮（约 15.4 MB）。");

            string bundleKey = $"{detPath}|{clsPath ?? ""}|{recPath}";
            lock (BundleLock)
            {
                if (_cachedBundle != null && string.Equals(_cachedBundle.Key, bundleKey, StringComparison.OrdinalIgnoreCase))
                    return _cachedBundle;

                _cachedBundle?.Dispose();
                _cachedBundle = null;

                using var opts = new SessionOptions();
                opts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                opts.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount));

                var det = new InferenceSession(detPath, opts);
                var cls = clsPath != null ? new InferenceSession(clsPath, opts) : null;
                var rec = new InferenceSession(recPath, opts);
                string[] dict = BuildCharDictionary(rec);

                _cachedBundle = new EngineBundle(bundleKey, det, cls, rec, dict);
                return _cachedBundle;
            }
        }

        private static string[] BuildCharDictionary(InferenceSession recSession)
        {
            var list = new List<string>(6700) { "blank" };
            if (recSession.ModelMetadata.CustomMetadataMap.TryGetValue("character", out string? rawChars) &&
                !string.IsNullOrEmpty(rawChars))
            {
                var lines = rawChars.Replace("\r\n", "\n").Split('\n');
                foreach (string line in lines)
                {
                    if (line.Length > 0)
                        list.Add(line);
                }
            }
            // PP-OCR use_space_char=true：输出维度末位为空格 token
            list.Add(" ");
            return list.ToArray();
        }

        private static byte[] LockBgraBytes(Bitmap bmp, out int stride)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                stride = Math.Abs(data.Stride);
                byte[] buf = new byte[stride * bmp.Height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                return buf;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static List<BoxQuad> DetectTextBoxes(EngineBundle bundle, byte[] bgra, int stride, int w, int h)
        {
            const int maxSideLen = 1280;
            float ratio = 1f;
            int longSide = Math.Max(w, h);
            if (longSide > maxSideLen)
                ratio = (float)maxSideLen / longSide;

            int scaledW = Math.Max(32, (int)Math.Round(w * ratio));
            int scaledH = Math.Max(32, (int)Math.Round(h * ratio));
            int padW = ((scaledW + 31) / 32) * 32;
            int padH = ((scaledH + 31) / 32) * 32;

            var inputData = new float[3 * padH * padW];
            int plane = padH * padW;
            const float meanB = 0.485f * 255f;
            const float meanG = 0.456f * 255f;
            const float meanR = 0.406f * 255f;
            const float invStdB = 1f / (0.229f * 255f);
            const float invStdG = 1f / (0.224f * 255f);
            const float invStdR = 1f / (0.225f * 255f);

            // 背景填充归一化白值 (255)
            float padB = (255f - meanB) * invStdB;
            float padG = (255f - meanG) * invStdG;
            float padR = (255f - meanR) * invStdR;
            for (int i = 0; i < plane; i++)
            {
                inputData[i] = padB;
                inputData[plane + i] = padG;
                inputData[2 * plane + i] = padR;
            }

            float mapX = (float)w / scaledW;
            float mapY = (float)h / scaledH;
            for (int y = 0; y < scaledH; y++)
            {
                float sy = (y + 0.5f) * mapY - 0.5f;
                int rowOff = y * padW;
                for (int x = 0; x < scaledW; x++)
                {
                    float sx = (x + 0.5f) * mapX - 0.5f;
                    SampleBgraBilinear(bgra, stride, w, h, sx, sy, out byte b, out byte g, out byte r);
                    int dstIdx = rowOff + x;
                    inputData[dstIdx] = (b - meanB) * invStdB;
                    inputData[plane + dstIdx] = (g - meanG) * invStdG;
                    inputData[2 * plane + dstIdx] = (r - meanR) * invStdR;
                }
            }

            var tensor = new DenseTensor<float>(inputData, new[] { 1, 3, padH, padW });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(bundle.DetInputName, tensor) };

            using var results = bundle.DetSession.Run(inputs);
            var probTensor = results[0].AsTensor<float>();
            var probMap = new float[padH * padW];
            for (int py = 0; py < padH; py++)
            {
                int row = py * padW;
                for (int px = 0; px < padW; px++)
                    probMap[row + px] = probTensor[0, 0, py, px];
            }

            const float thresh = 0.30f;
            const float boxThresh = 0.48f;
            const float unclipRatio = 1.6f;

            var visited = new bool[scaledW * scaledH];
            var queueX = new int[Math.Min(65536, scaledW * scaledH)];
            var queueY = new int[Math.Min(65536, scaledW * scaledH)];
            var boxes = new List<BoxQuad>();
            float invScaleX = (float)w / scaledW;
            float invScaleY = (float)h / scaledH;

            for (int sy = 0; sy < scaledH; sy++)
            {
                int probRow = sy * padW;
                int maskRow = sy * scaledW;
                for (int sx = 0; sx < scaledW; sx++)
                {
                    int mIdx = maskRow + sx;
                    if (visited[mIdx] || probMap[probRow + sx] <= thresh)
                        continue;

                    // 8-连通 BFS 收集连通文本区域像素（只保留轮廓/极值点以加速）
                    int qHead = 0, qTail = 0;
                    visited[mIdx] = true;
                    queueX[qTail] = sx;
                    queueY[qTail] = sy;
                    qTail++;

                    int minX = sx, maxX = sx, minY = sy, maxY = sy;
                    double probSum = 0;
                    int pixCount = 0;
                    var pts = new List<PointF>(64);

                    while (qHead < qTail)
                    {
                        int cx = queueX[qHead];
                        int cy = queueY[qHead];
                        qHead++;

                        pixCount++;
                        probSum += probMap[cy * padW + cx];
                        if (cx < minX) minX = cx;
                        if (cx > maxX) maxX = cx;
                        if (cy < minY) minY = cy;
                        if (cy > maxY) maxY = cy;

                        bool isBoundary = false;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < 0 || ny >= scaledH) { isBoundary = true; continue; }
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = cx + dx;
                                if (nx < 0 || nx >= scaledW) { isBoundary = true; continue; }
                                int nm = ny * scaledW + nx;
                                float np = probMap[ny * padW + nx];
                                if (np <= thresh)
                                {
                                    isBoundary = true;
                                }
                                else if (!visited[nm])
                                {
                                    visited[nm] = true;
                                    if (qTail >= queueX.Length)
                                    {
                                        Array.Resize(ref queueX, queueX.Length * 2);
                                        Array.Resize(ref queueY, queueY.Length * 2);
                                    }
                                    queueX[qTail] = nx;
                                    queueY[qTail] = ny;
                                    qTail++;
                                }
                            }
                        }

                        if (isBoundary)
                            pts.Add(new PointF(cx, cy));
                    }

                    int bw = maxX - minX + 1;
                    int bh = maxY - minY + 1;
                    if (pixCount < 8 || Math.Min(bw, bh) < 3)
                        continue;

                    float meanScore = (float)(probSum / pixCount);
                    if (meanScore < boxThresh)
                        continue;

                    BoxQuad quad = BuildUnclippedQuad(pts, minX, minY, maxX, maxY, unclipRatio, meanScore, invScaleX, invScaleY, w, h);
                    boxes.Add(quad);
                }
            }

            return boxes;
        }

        private static BoxQuad BuildUnclippedQuad(
            List<PointF> boundaryPts, int minX, int minY, int maxX, int maxY,
            float unclipRatio, float score, float scaleX, float scaleY, int origW, int origH)
        {
            PointF[] corners;
            if (boundaryPts.Count >= 4)
            {
                var hull = ComputeConvexHull(boundaryPts);
                corners = ComputeMinAreaRect(hull);
            }
            else
            {
                corners = new[]
                {
                    new PointF(minX, minY),
                    new PointF(maxX + 1, minY),
                    new PointF(maxX + 1, maxY + 1),
                    new PointF(minX, maxY + 1)
                };
            }

            // 沿两条正交轴向外 Unclip 扩张：dist = area * unclipRatio / perimeter
            var c = new PointF(
                (corners[0].X + corners[1].X + corners[2].X + corners[3].X) * 0.25f,
                (corners[0].Y + corners[1].Y + corners[2].Y + corners[3].Y) * 0.25f);

            float dx0 = corners[1].X - corners[0].X;
            float dy0 = corners[1].Y - corners[0].Y;
            float len0 = (float)Math.Sqrt(dx0 * dx0 + dy0 * dy0);

            float dx1 = corners[2].X - corners[1].X;
            float dy1 = corners[2].Y - corners[1].Y;
            float len1 = (float)Math.Sqrt(dx1 * dx1 + dy1 * dy1);

            if (len0 > 0.5f && len1 > 0.5f)
            {
                float area = len0 * len1;
                float perim = 2f * (len0 + len1);
                float expand = perim > 0 ? (area * unclipRatio / perim) : 0f;

                float ux = dx0 / len0, uy = dy0 / len0;
                float vx = dx1 / len1, vy = dy1 / len1;
                float half0 = len0 * 0.5f + expand;
                float half1 = len1 * 0.5f + expand;

                corners = new[]
                {
                    new PointF(c.X - ux * half0 - vx * half1, c.Y - uy * half0 - vy * half1),
                    new PointF(c.X + ux * half0 - vx * half1, c.Y + uy * half0 - vy * half1),
                    new PointF(c.X + ux * half0 + vx * half1, c.Y + uy * half0 + vy * half1),
                    new PointF(c.X - ux * half0 + vx * half1, c.Y - uy * half0 + vy * half1)
                };
            }

            // 按顺时针顺序整理 TL, TR, BR, BL 并映射回原图尺度
            corners = OrderQuadClockwise(corners);
            for (int i = 0; i < 4; i++)
            {
                float x = Math.Max(0f, Math.Min(origW, corners[i].X * scaleX));
                float y = Math.Max(0f, Math.Min(origH, corners[i].Y * scaleY));
                corners[i] = new PointF(x, y);
            }
            return new BoxQuad(corners[0], corners[1], corners[2], corners[3], score);
        }

        private static PointF[] ComputeConvexHull(List<PointF> pts)
        {
            var sorted = new List<PointF>(pts);
            sorted.Sort((a, b) =>
            {
                int cmp = a.X.CompareTo(b.X);
                return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
            });

            var hull = new List<PointF>(sorted.Count);
            foreach (var p in sorted)
            {
                while (hull.Count >= 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            int lowerCount = hull.Count;
            for (int i = sorted.Count - 2; i >= 0; i--)
            {
                var p = sorted[i];
                while (hull.Count > lowerCount && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
            return hull.ToArray();
        }

        private static float Cross(PointF o, PointF a, PointF b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        private static PointF[] ComputeMinAreaRect(PointF[] hull)
        {
            if (hull.Length < 3)
            {
                float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                foreach (var p in hull)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                return new[]
                {
                    new PointF(minX, minY), new PointF(maxX + 1, minY),
                    new PointF(maxX + 1, maxY + 1), new PointF(minX, maxY + 1)
                };
            }

            float bestArea = float.MaxValue;
            PointF[] bestRect = Array.Empty<PointF>();

            for (int i = 0; i < hull.Length; i++)
            {
                PointF a = hull[i];
                PointF b = hull[(i + 1) % hull.Length];
                float ex = b.X - a.X;
                float ey = b.Y - a.Y;
                float len = (float)Math.Sqrt(ex * ex + ey * ey);
                if (len < 1e-4f) continue;

                float ux = ex / len, uy = ey / len;
                float vx = -uy, vy = ux;

                float minU = float.MaxValue, maxU = float.MinValue;
                float minV = float.MaxValue, maxV = float.MinValue;
                for (int j = 0; j < hull.Length; j++)
                {
                    float pu = hull[j].X * ux + hull[j].Y * uy;
                    float pv = hull[j].X * vx + hull[j].Y * vy;
                    if (pu < minU) minU = pu;
                    if (pu > maxU) maxU = pu;
                    if (pv < minV) minV = pv;
                    if (pv > maxV) maxV = pv;
                }

                float w = (maxU - minU) + 1f;
                float h = (maxV - minV) + 1f;
                float area = w * h;
                if (area < bestArea)
                {
                    bestArea = area;
                    float u0 = minU - 0.5f, u1 = maxU + 0.5f;
                    float v0 = minV - 0.5f, v1 = maxV + 0.5f;
                    bestRect = new[]
                    {
                        new PointF(ux * u0 + vx * v0, uy * u0 + vy * v0),
                        new PointF(ux * u1 + vx * v0, uy * u1 + vy * v0),
                        new PointF(ux * u1 + vx * v1, uy * u1 + vy * v1),
                        new PointF(ux * u0 + vx * v1, uy * u0 + vy * v1)
                    };
                }
            }

            return bestRect.Length == 4 ? bestRect : hull;
        }

        private static PointF[] OrderQuadClockwise(PointF[] pts)
        {
            // 基于质心和极角保证顺时针、TL 位于第 0 位
            var byX = (PointF[])pts.Clone();
            Array.Sort(byX, (a, b) => a.X.CompareTo(b.X));

            PointF tl, bl;
            if (byX[0].Y < byX[1].Y) { tl = byX[0]; bl = byX[1]; }
            else { tl = byX[1]; bl = byX[0]; }

            PointF tr, br;
            if (byX[2].Y < byX[3].Y) { tr = byX[2]; br = byX[3]; }
            else { tr = byX[3]; br = byX[2]; }

            return new[] { tl, tr, br, bl };
        }

        private static (byte[] Bgra, int Width, int Height, bool IsVertical) CropRotatedQuad(
            byte[] srcBgra, int srcStride, int srcW, int srcH, BoxQuad q)
        {
            float topW = Distance(q.TL, q.TR);
            float botW = Distance(q.BL, q.BR);
            float leftH = Distance(q.TL, q.BL);
            float rightH = Distance(q.TR, q.BR);

            int cropW = Math.Max(1, (int)Math.Round(Math.Max(topW, botW)));
            int cropH = Math.Max(1, (int)Math.Round(Math.Max(leftH, rightH)));
            bool isVertical = cropH >= cropW * 1.5f;

            // 先按四点双线性双射采样出正常视角图像
            byte[] buf = new byte[cropW * cropH * 4];
            for (int y = 0; y < cropH; y++)
            {
                float v = cropH > 1 ? (float)y / (cropH - 1) : 0.5f;
                float lx = q.TL.X + (q.BL.X - q.TL.X) * v;
                float ly = q.TL.Y + (q.BL.Y - q.TL.Y) * v;
                float rx = q.TR.X + (q.BR.X - q.TR.X) * v;
                float ry = q.TR.Y + (q.BR.Y - q.TR.Y) * v;

                int rowOff = y * cropW * 4;
                for (int x = 0; x < cropW; x++)
                {
                    float u = cropW > 1 ? (float)x / (cropW - 1) : 0.5f;
                    float sx = lx + (rx - lx) * u;
                    float sy = ly + (ry - ly) * u;
                    SampleBgraBilinear(srcBgra, srcStride, srcW, srcH, sx, sy, out byte b, out byte g, out byte r);
                    int idx = rowOff + x * 4;
                    buf[idx] = b;
                    buf[idx + 1] = g;
                    buf[idx + 2] = r;
                    buf[idx + 3] = 255;
                }
            }

            if (!isVertical)
                return (buf, cropW, cropH, false);

            // 竖排文字逆时针旋转 90° 为横条以供 Rec 识别（从上到下阅读变为从左到右）
            int rotW = cropH;
            int rotH = cropW;
            byte[] rot = new byte[rotW * rotH * 4];
            for (int y = 0; y < cropH; y++)
            {
                for (int x = 0; x < cropW; x++)
                {
                    int srcIdx = (y * cropW + x) * 4;
                    int nx = y;
                    int ny = cropW - 1 - x;
                    int dstIdx = (ny * rotW + nx) * 4;
                    rot[dstIdx] = buf[srcIdx];
                    rot[dstIdx + 1] = buf[srcIdx + 1];
                    rot[dstIdx + 2] = buf[srcIdx + 2];
                    rot[dstIdx + 3] = 255;
                }
            }
            return (rot, rotW, rotH, true);
        }

        private static bool ShouldFlip180(InferenceSession clsSession, string inputName, byte[] bgra, int w, int h)
        {
            const int clsH = 48;
            const int clsW = 192;
            int resizedW = Math.Min(clsW, Math.Max(1, (int)Math.Ceiling(clsH * (float)w / Math.Max(1, h))));

            var data = new float[3 * clsH * clsW];
            int plane = clsH * clsW;
            for (int y = 0; y < clsH; y++)
            {
                float sy = (y + 0.5f) * h / clsH - 0.5f;
                int rowOff = y * clsW;
                for (int x = 0; x < resizedW; x++)
                {
                    float sx = (x + 0.5f) * w / resizedW - 0.5f;
                    SampleBgraBilinear(bgra, w * 4, w, h, sx, sy, out byte b, out byte g, out byte r);
                    int idx = rowOff + x;
                    data[idx] = (b / 255f - 0.5f) * 2f;
                    data[plane + idx] = (g / 255f - 0.5f) * 2f;
                    data[2 * plane + idx] = (r / 255f - 0.5f) * 2f;
                }
            }

            var tensor = new DenseTensor<float>(data, new[] { 1, 3, clsH, clsW });
            using var results = clsSession.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
            var probs = results[0].AsTensor<float>();
            float p0 = probs[0, 0];
            float p180 = probs[0, 1];
            return p180 > 0.90f && p180 > p0;
        }

        private static void RotateBgra180InPlace(byte[] bgra, int w, int h)
        {
            int total = w * h;
            for (int i = 0; i < total / 2; i++)
            {
                int a = i * 4;
                int b = (total - 1 - i) * 4;
                for (int c = 0; c < 4; c++)
                {
                    byte tmp = bgra[a + c];
                    bgra[a + c] = bgra[b + c];
                    bgra[b + c] = tmp;
                }
            }
        }

        private static (string Text, float Confidence, List<(char Ch, float CenterRel)> CharCenters) RecognizeTextLine(
            EngineBundle bundle, byte[] bgra, int w, int h)
        {
            var centers = new List<(char Ch, float CenterRel)>();
            const int recH = 48;
            int recW = Math.Max(16, Math.Min(2048, (int)Math.Ceiling(recH * (float)w / Math.Max(1, h))));

            var data = new float[3 * recH * recW];
            int plane = recH * recW;
            for (int y = 0; y < recH; y++)
            {
                float sy = (y + 0.5f) * h / recH - 0.5f;
                int rowOff = y * recW;
                for (int x = 0; x < recW; x++)
                {
                    float sx = (x + 0.5f) * w / recW - 0.5f;
                    SampleBgraBilinear(bgra, w * 4, w, h, sx, sy, out byte b, out byte g, out byte r);
                    int idx = rowOff + x;
                    data[idx] = (b / 255f - 0.5f) * 2f;
                    data[plane + idx] = (g / 255f - 0.5f) * 2f;
                    data[2 * plane + idx] = (r / 255f - 0.5f) * 2f;
                }
            }

            var tensor = new DenseTensor<float>(data, new[] { 1, 3, recH, recW });
            using var results = bundle.RecSession.Run(new[] { NamedOnnxValue.CreateFromTensor(bundle.RecInputName, tensor) });
            var outTensor = results[0].AsTensor<float>();
            var dims = outTensor.Dimensions; // [1, T, C]
            if (dims.Length != 3 || dims[1] <= 0 || dims[2] <= 0)
                return (string.Empty, 0f, centers);

            int timeSteps = dims[1];
            int numClasses = dims[2];
            int prevIdx = -1;
            var sb = new StringBuilder();
            double confSum = 0;
            int charCount = 0;

            int runStartT = 0;
            int runBestIdx = 0;
            float runBestConf = 0f;

            void FlushRun(int endT)
            {
                if (runBestIdx <= 0 || runBestIdx >= bundle.CharDict.Length) return;
                string tok = bundle.CharDict[runBestIdx];
                if (string.IsNullOrEmpty(tok)) return;
                float cRel = (runStartT + endT + 1f) * 0.5f / timeSteps;
                if (tok.Length == 1)
                {
                    centers.Add((tok[0], cRel));
                }
                else
                {
                    float step = 1f / Math.Max(1, timeSteps);
                    for (int k = 0; k < tok.Length; k++)
                        centers.Add((tok[k], Math.Min(1f, cRel + k * step * 0.25f)));
                }
                sb.Append(tok);
                confSum += runBestConf;
                charCount++;
            }

            for (int t = 0; t < timeSteps; t++)
            {
                int bestIdx = 0;
                float bestVal = outTensor[0, t, 0];
                for (int c = 1; c < numClasses; c++)
                {
                    float v = outTensor[0, t, c];
                    if (v > bestVal)
                    {
                        bestVal = v;
                        bestIdx = c;
                    }
                }

                if (bestIdx != prevIdx)
                {
                    if (prevIdx > 0)
                        FlushRun(t - 1);
                    runStartT = t;
                    runBestIdx = bestIdx;
                    runBestConf = bestVal;
                }
                else if (bestVal > runBestConf)
                {
                    runBestConf = bestVal;
                }
                prevIdx = bestIdx;
            }
            if (prevIdx > 0)
                FlushRun(timeSteps - 1);

            if (charCount == 0)
                return (string.Empty, 0f, centers);

            return (sb.ToString(), (float)(confSum / charCount), centers);
        }

        private static void SampleBgraBilinear(
            byte[] buf, int stride, int w, int h, float fx, float fy,
            out byte b, out byte g, out byte r)
        {
            if (fx < 0) fx = 0;
            else if (fx > w - 1) fx = w - 1;
            if (fy < 0) fy = 0;
            else if (fy > h - 1) fy = h - 1;

            int x0 = (int)Math.Floor(fx);
            int y0 = (int)Math.Floor(fy);
            int x1 = Math.Min(w - 1, x0 + 1);
            int y1 = Math.Min(h - 1, y0 + 1);

            float wx = fx - x0;
            float wy = fy - y0;
            float w00 = (1f - wx) * (1f - wy);
            float w10 = wx * (1f - wy);
            float w01 = (1f - wx) * wy;
            float w11 = wx * wy;

            int p00 = y0 * stride + x0 * 4;
            int p10 = y0 * stride + x1 * 4;
            int p01 = y1 * stride + x0 * 4;
            int p11 = y1 * stride + x1 * 4;

            b = (byte)Math.Round(buf[p00] * w00 + buf[p10] * w10 + buf[p01] * w01 + buf[p11] * w11);
            g = (byte)Math.Round(buf[p00 + 1] * w00 + buf[p10 + 1] * w10 + buf[p01 + 1] * w01 + buf[p11 + 1] * w11);
            r = (byte)Math.Round(buf[p00 + 2] * w00 + buf[p10 + 2] * w10 + buf[p01 + 2] * w01 + buf[p11 + 2] * w11);
        }

        private static float Distance(PointF a, PointF b)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
