#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OCRLibrary;
using TranslatorLibrary;
using TranslatorLibrary.LLM;

namespace MisakaTranslator_WPF
{
    public enum BackfillMode
    {
        Single,
        VlmMulti,
        RapidOcrMulti,
        WindowsOcrMulti,
        TesseractMulti
    }

    public sealed class BackfillResult
    {
        public bool Ok { get; set; }
        public Bitmap? RenderedBitmap { get; set; }
        public List<OcrTextBlock> Blocks { get; set; } = new List<OcrTextBlock>();
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// 通用图片译文回填引擎：同时支持「单区直接回填」与「多块定位 + 批量翻译回填」（VLM / RapidOCR / WindowsOCR / Tesseract）。
    /// </summary>
    public static class ImageBackfillService
    {
        public static BackfillMode ParseMode(string? mode) => (mode ?? "").Trim() switch
        {
            "Single" => BackfillMode.Single,
            "RapidOcrMulti" => BackfillMode.RapidOcrMulti,
            "WindowsOcrMulti" => BackfillMode.WindowsOcrMulti,
            "TesseractMulti" => BackfillMode.TesseractMulti,
            _ => BackfillMode.VlmMulti
        };

        /// <summary>
        /// 单区直接回填：把整张裁剪区域覆盖为译文
        /// </summary>
        public static Bitmap RenderSingleRegion(Bitmap source, string translatedText)
        {
            var pad = Math.Min(6, Math.Min(source.Width, source.Height) / 10);
            var block = new OcrTextBlock
            {
                Bounds = new Rectangle(pad, pad, Math.Max(8, source.Width - pad * 2), Math.Max(8, source.Height - pad * 2)),
                TranslatedText = translatedText ?? ""
            };
            return RenderBlocks(source, new[] { block }, expandPadding: pad);
        }

        /// <summary>
        /// 将上传给视觉大模型的图片副本等比压缩为 JPEG Base64（仅压缩请求副本，本地回填仍用原始高清大图）。
        /// </summary>
        public static (string Base64, string MimeType) EncodeForVisionApi(Bitmap source, int maxLongEdge = 1600, long jpegQuality = 85L)
        {
            int w = source.Width;
            int h = source.Height;
            int longEdge = Math.Max(w, h);
            int targetW = w;
            int targetH = h;
            if (maxLongEdge > 0 && longEdge > maxLongEdge)
            {
                double ratio = (double)maxLongEdge / longEdge;
                targetW = Math.Max(1, (int)Math.Round(w * ratio));
                targetH = Math.Max(1, (int)Math.Round(h * ratio));
            }

            // JPEG 不支持透明通道：统一铺白底转 24bpp，避免透明区变黑影响识图
            using var prepared = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(prepared))
            {
                g.Clear(System.Drawing.Color.White);
                g.InterpolationMode = targetW == w ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(source, new Rectangle(0, 0, targetW, targetH), 0, 0, w, h, GraphicsUnit.Pixel);
            }

            using var ms = new MemoryStream();
            var jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (jpegCodec != null)
            {
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, jpegQuality);
                prepared.Save(ms, jpegCodec, encParams);
                return (Convert.ToBase64String(ms.ToArray()), "image/jpeg");
            }

            prepared.Save(ms, ImageFormat.Png);
            return (Convert.ToBase64String(ms.ToArray()), "image/png");
        }

        /// <summary>
        /// 执行完整回填流程（自动按用户选择的模式检测、翻译并渲染）
        /// </summary>
        public static async Task<BackfillResult> ExecuteAsync(
            Bitmap source,
            BackfillMode mode,
            string srcLang,
            string dstLang,
            LlmConfig? llmConfig = null,
            string? singleTranslatedText = null,
            CancellationToken ct = default)
        {
            return await ExecuteWithCacheAsync(
                source, mode, srcLang, dstLang, llmConfig, singleTranslatedText,
                cachedOcrBlocks: null, cachedEngineSource: null, ct: ct);
        }

        /// <summary>
        /// 支持复用已识别区块或已有译文的极速回填入口
        /// </summary>
        public static async Task<BackfillResult> ExecuteWithCacheAsync(
            Bitmap source,
            BackfillMode mode,
            string srcLang,
            string dstLang,
            LlmConfig? llmConfig = null,
            string? singleTranslatedText = null,
            IReadOnlyList<OcrTextBlock>? cachedOcrBlocks = null,
            string? cachedEngineSource = null,
            CancellationToken ct = default)
        {
            if (source == null)
                return new BackfillResult { Ok = false, Message = "源图像为空" };

            if (mode == BackfillMode.Single)
            {
                string text = singleTranslatedText ?? "";
                if (string.IsNullOrWhiteSpace(text))
                    return new BackfillResult { Ok = false, Message = "当前没有可回填的译文" };

                var bmp = RenderSingleRegion(source, text);
                return new BackfillResult
                {
                    Ok = true,
                    RenderedBitmap = bmp,
                    Blocks = new List<OcrTextBlock>
                    {
                        new OcrTextBlock { Bounds = new Rectangle(0, 0, source.Width, source.Height), TranslatedText = text }
                    },
                    Message = "单区回填完成"
                };
            }

            llmConfig ??= ResolveDesktopLlmConfig();

            if (mode == BackfillMode.VlmMulti)
                return await ExecuteVlmMultiAsync(source, srcLang, dstLang, llmConfig, ct);

            string expectedEngine = mode switch
            {
                BackfillMode.RapidOcrMulti => "RapidOCR",
                BackfillMode.TesseractMulti => "TesseractOCR",
                _ => "WindowsOCR"
            };
            IReadOnlyList<OcrTextBlock>? reusable = string.Equals(cachedEngineSource, expectedEngine, StringComparison.OrdinalIgnoreCase)
                ? cachedOcrBlocks
                : null;

            return await ExecuteOcrMultiAsync(source, mode, srcLang, dstLang, llmConfig, reusable, singleTranslatedText, ct);
        }

        public static LlmConfig ResolveDesktopLlmConfig()
        {
            var mgr = LlmProfileManager.Shared;
            if (!string.IsNullOrWhiteSpace(Common.appSettings.OfficeLlmProfile) &&
                mgr.Profiles.TryGetValue(Common.appSettings.OfficeLlmProfile, out var officeCfg))
            {
                return officeCfg;
            }
            return mgr.ActiveProfile;
        }

        private static async Task<BackfillResult> ExecuteVlmMultiAsync(
            Bitmap source, string srcLang, string dstLang, LlmConfig cfg, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                return new BackfillResult { Ok = false, Message = "大模型 API Key 未配置，请先在「设置 → 大模型 API 配置」填写。" };

            if (Common.appSettings.HttpProxy != "")
                CommonFunction.SetHttpProxiedClient(Common.appSettings.HttpProxy);

            var (base64, mimeType) = EncodeForVisionApi(source);

            string dstName = FormatLangName(dstLang);
            string srcHint = string.IsNullOrWhiteSpace(srcLang) || srcLang == "auto"
                ? ""
                : $" Source language hint: {FormatLangName(srcLang)}.";

            string sysPrompt =
                "You are a precise image OCR localization engine. Detect every distinct text block or speech bubble in the image, " +
                $"transcribe it, and translate it naturally into {dstName} (do not preserve artificial OCR mid-sentence line breaks in \"dst\"). " +
                "Return ONLY a valid JSON array where each element has: " +
                "\"box\": [ymin, xmin, ymax, xmax] in normalized 0..1000 coordinates, \"src\": original text, \"dst\": translated text, " +
                "\"align\": \"left\" | \"center\" | \"right\", \"lines\": <integer visual line count of original block>. " +
                "For \"align\": use \"left\" for left-aligned headings, paragraphs, form labels, and list items; ONLY use \"center\" for visibly centered buttons/badges, speech bubbles, or centered page titles; use \"right\" for right-aligned text. " +
                "Do not wrap in explanations.";

            string userPrompt = $"Detect all text blocks in this image and translate them into {dstName}.{srcHint} Output JSON array only.";

            var service = LlmServiceFactory.Create(cfg);
            var res = await service.CompleteTextAsync(userPrompt, sysPrompt, new LlmCompletionOptions
            {
                MaxTokens = cfg.MaxTokens > 0 ? Math.Max(cfg.MaxTokens, 2048) : 4096,
                Temperature = 0.2,
                Model = cfg.Model,
                CancellationToken = ct,
                ImageBase64 = base64,
                ImageMimeType = mimeType
            });

            if (!res.IsUsable)
                return new BackfillResult { Ok = false, Message = $"VLM 多块检测失败：{res.Text}" };

            var blocks = ParseVlmBoxJson(res.Text, source.Width, source.Height);
            if (blocks.Count == 0)
                return new BackfillResult { Ok = false, Message = "未在图片中检测到可回填的文本块（可尝试切换单区回填）" };

            var rendered = RenderBlocks(source, blocks);
            return new BackfillResult
            {
                Ok = true,
                RenderedBitmap = rendered,
                Blocks = blocks,
                Message = $"VLM 识别并回填 {blocks.Count} 处文本（{res.ElapsedMs}ms）"
            };
        }

        private static async Task<BackfillResult> ExecuteOcrMultiAsync(
            Bitmap source,
            BackfillMode mode,
            string srcLang,
            string dstLang,
            LlmConfig cfg,
            IReadOnlyList<OcrTextBlock>? cachedOcrBlocks,
            string? existingTranslatedText,
            CancellationToken ct)
        {
            string engineLabel = mode switch
            {
                BackfillMode.RapidOcrMulti => "RapidOCR",
                BackfillMode.TesseractMulti => "Tesseract",
                _ => "WindowsOCR"
            };

            List<OcrTextBlock> blocks;
            if (cachedOcrBlocks != null && cachedOcrBlocks.Count > 0)
            {
                blocks = cachedOcrBlocks.Select(b => b.Clone()).ToList();
            }
            else
            {
                string ocrLang = NormalizeOcrLang(srcLang);
                List<OcrTextBlock> rawLines;

                if (mode == BackfillMode.RapidOcrMulti)
                {
                    var rocr = new RapidOnnxOCR();
                    rocr.SetOCRSourceLang(ocrLang);
                    if (!rocr.OCR_Init("", ""))
                        return new BackfillResult { Ok = false, Message = rocr.GetLastError() ?? "RapidOCR 初始化失败" };

                    rawLines = await rocr.RecognizeWithBoundsAsync(source);
                    if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(rocr.GetLastError()))
                        return new BackfillResult { Ok = false, Message = $"RapidOCR 识别失败：{rocr.GetLastError()}" };
                }
                else if (mode == BackfillMode.TesseractMulti)
                {
                    var tocr = new TesseractOCR();
                    tocr.SetOCRSourceLang(ocrLang);
                    if (!tocr.OCR_Init("", ""))
                        return new BackfillResult { Ok = false, Message = $"TesseractOCR 初始化失败：{tocr.GetLastError()}（请确认 tessdata 目录含 {ocrLang}.traineddata）" };

                    rawLines = await tocr.RecognizeWithBoundsAsync(source);
                    if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(tocr.GetLastError()))
                        return new BackfillResult { Ok = false, Message = $"TesseractOCR 识别失败：{tocr.GetLastError()}" };
                }
                else
                {
                    var wocr = new WindowsOCR();
                    wocr.SetOCRSourceLang(ocrLang);
                    if (!wocr.OCR_Init("", ""))
                        return new BackfillResult { Ok = false, Message = $"WindowsOCR 初始化失败：{wocr.GetLastError()}" };

                    rawLines = await wocr.RecognizeWithBoundsAsync(source);
                    if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(wocr.GetLastError()))
                        return new BackfillResult { Ok = false, Message = $"WindowsOCR 识别失败：{wocr.GetLastError()}" };
                }

                blocks = PrepareOcrBlocks(source, rawLines, mergeLines: mode != BackfillMode.TesseractMulti);
                if (blocks.Count == 0)
                    return new BackfillResult { Ok = false, Message = "未检测到文字区域" };
            }

            // 单块且外部已有译文时，0 网络请求直接复用渲染
            if (blocks.Count == 1 && !string.IsNullOrWhiteSpace(existingTranslatedText))
            {
                blocks[0].TranslatedText = existingTranslatedText!.Trim();
            }
            else if (blocks.Any(b => string.IsNullOrWhiteSpace(b.TranslatedText)))
            {
                string err = await BatchTranslateBlocksAsync(blocks, srcLang, dstLang, cfg, ct);
                if (!string.IsNullOrEmpty(err))
                    return new BackfillResult { Ok = false, Message = err };
            }

            var rendered = RenderBlocks(source, blocks);
            return new BackfillResult
            {
                Ok = true,
                RenderedBitmap = rendered,
                Blocks = blocks,
                Message = $"{engineLabel} 定位并回填 {blocks.Count} 处文本"
            };
        }

        private static async Task<string> BatchTranslateBlocksAsync(
            List<OcrTextBlock> blocks, string srcLang, string dstLang, LlmConfig cfg, CancellationToken ct)
        {
            if (Common.appSettings.HttpProxy != "")
                CommonFunction.SetHttpProxiedClient(Common.appSettings.HttpProxy);

            string transSrc = NormalizeTranslatorLang(srcLang);
            string transDst = string.IsNullOrWhiteSpace(dstLang) ? "zh" : dstLang;

            // 若配置了大模型 Key，一次请求批量翻完所有块
            if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
            {
                var service = LlmServiceFactory.Create(cfg);
                if (blocks.Count == 1)
                {
                    string sys = $"Translate from {FormatLangName(transSrc)} to {FormatLangName(transDst)}. Output ONLY fluent translated text without artificial OCR line breaks.";
                    var r = await service.CompleteTextAsync(blocks[0].Text, sys, new LlmCompletionOptions
                    {
                        MaxTokens = 1024,
                        Temperature = cfg.Temperature,
                        Model = cfg.Model,
                        CancellationToken = ct
                    });
                    if (!r.IsUsable) return $"翻译失败：{r.Text}";
                    blocks[0].TranslatedText = r.Text;
                    return "";
                }

                var inputArr = blocks.Select(b => b.Text).ToArray();
                string payload = JsonSerializer.Serialize(inputArr);
                string batchSys =
                    $"You are a professional translator. Translate every string in the input JSON array into fluent {FormatLangName(transDst)} " +
                    "(merge artificial mid-sentence OCR line breaks inside each string when natural). " +
                    $"Return ONLY a JSON string array with the EXACT same length ({blocks.Count} items), preserving order.";

                var batchRes = await service.CompleteTextAsync(payload, batchSys, new LlmCompletionOptions
                {
                    MaxTokens = cfg.MaxTokens > 0 ? Math.Max(cfg.MaxTokens, 2048) : 4096,
                    Temperature = 0.2,
                    Model = cfg.Model,
                    CancellationToken = ct
                });

                if (batchRes.IsUsable && TryParseStringArray(batchRes.Text, out var translatedList) && translatedList.Count == blocks.Count)
                {
                    for (int i = 0; i < blocks.Count; i++)
                        blocks[i].TranslatedText = translatedList[i];
                    return "";
                }

                // 兜底：若模型没严格按数组返回，有限并发逐块翻译（避免串行阻塞）
                using var gate = new SemaphoreSlim(4, 4);
                string sysSingle = $"Translate into {FormatLangName(transDst)}. Output ONLY the translation.";
                string? firstErr = null;

                var tasks = blocks.Select(async b =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var single = await service.CompleteTextAsync(
                            b.Text,
                            sysSingle,
                            new LlmCompletionOptions { MaxTokens = 1024, Temperature = cfg.Temperature, Model = cfg.Model, CancellationToken = ct });
                        if (!single.IsUsable)
                            Interlocked.CompareExchange(ref firstErr, $"翻译失败：{single.Text}", null);
                        else
                            b.TranslatedText = single.Text;
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
                return firstErr ?? "";
            }

            // 未配置大模型 Key 时，回退到第一传统翻译源
            ITranslator? fallback = TranslateWindow.TranslatorAuto(Common.appSettings.FirstTranslator);
            if (fallback == null)
                return "未配置大模型 API Key 且未设置可用的传统第一翻译源";

            foreach (var b in blocks)
            {
                ct.ThrowIfCancellationRequested();
                string? r = await fallback.TranslateAsync(b.Text, transDst, transSrc);
                if (r == null) return $"翻译失败：{fallback.GetLastError()}";
                b.TranslatedText = r;
            }
            return "";
        }

        private const string BackfillFontFamily = "Microsoft YaHei UI";
        private const float MinBackfillFontPx = 7.5f;

        private sealed class FastPixelBuffer
        {
            public readonly int Width;
            public readonly int Height;
            private readonly byte[] _bgra;

            public FastPixelBuffer(Bitmap bmp)
            {
                Width = bmp.Width;
                Height = bmp.Height;
                _bgra = new byte[Width * Height * 4];

                var lockRect = new Rectangle(0, 0, Width, Height);
                BitmapData data = bmp.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = Width * 4;
                    int stride = data.Stride;
                    if (stride == rowBytes)
                    {
                        Marshal.Copy(data.Scan0, _bgra, 0, _bgra.Length);
                    }
                    else
                    {
                        for (int y = 0; y < Height; y++)
                        {
                            IntPtr rowPtr = IntPtr.Add(data.Scan0, y * stride);
                            Marshal.Copy(rowPtr, _bgra, y * rowBytes, rowBytes);
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            public System.Drawing.Color GetColor(int x, int y)
            {
                if (x < 0) x = 0;
                else if (x >= Width) x = Width - 1;
                if (y < 0) y = 0;
                else if (y >= Height) y = Height - 1;
                int idx = (y * Width + x) * 4;
                return System.Drawing.Color.FromArgb(_bgra[idx + 2], _bgra[idx + 1], _bgra[idx]);
            }

            public bool MatchesBg(int x, int y, System.Drawing.Color bg, int maxManhattanDiff)
            {
                int idx = (y * Width + x) * 4;
                int diff = Math.Abs(_bgra[idx + 2] - bg.R)
                         + Math.Abs(_bgra[idx + 1] - bg.G)
                         + Math.Abs(_bgra[idx] - bg.B);
                return diff <= maxManhattanDiff;
            }
        }

        private struct InkProfile
        {
            public bool HasInk;
            public int InkLeft;
            public int InkRight;
            public float MedianInkBandHeight;
            public int DetectedLineCount;
            public bool IsBold;
            public int LeftMargin;
            public int RightMargin;
            public int DominantFgArgb;
        }

        /// <summary>
        /// 在合并多行前先利用原图像素标注每行粗细/前景色，并过滤卡通图形或插画上的孤立单字符误检
        /// </summary>
        public static List<OcrTextBlock> PrepareOcrBlocks(Bitmap source, IReadOnlyList<OcrTextBlock> rawLines, bool mergeLines)
        {
            var filtered = new List<OcrTextBlock>();
            if (rawLines == null || rawLines.Count == 0) return filtered;

            var pixelBuf = new FastPixelBuffer(source);
            var imgRect = new Rectangle(0, 0, source.Width, source.Height);

            for (int i = 0; i < rawLines.Count; i++)
            {
                var line = rawLines[i];
                if (string.IsNullOrWhiteSpace(line.Text) || line.Bounds.Width <= 0 || line.Bounds.Height <= 0)
                    continue;

                var rect = line.Bounds;
                rect.Intersect(imgRect);
                if (rect.Width < 2 || rect.Height < 2) continue;

                string trimmed = line.Text.Trim();
                // 过滤插画/图标上的孤立单字符误检（例如吉祥物眼睛识别出的 '0' / 'o'）
                if (IsLikelyGraphicNoiseSymbol(pixelBuf, trimmed, rect, rawLines, i))
                    continue;

                var cover = rect;
                cover.Inflate(2, 2);
                cover.Intersect(imgRect);
                var bg = SampleBorderColor(pixelBuf, cover);
                var ink = MeasureInkProfile(pixelBuf, rect, bg, line.SourceLineHeight, line.LineCount, line.IsVertical);

                var clone = line.Clone();
                clone.Bounds = rect;
                clone.Text = trimmed;
                if (ink.IsBold) clone.IsBoldHint = true;
                if (ink.DominantFgArgb != 0) clone.ForegroundArgb = ink.DominantFgArgb;
                if (clone.SourceLineHeight <= 0 && ink.HasInk && ink.MedianInkBandHeight >= 5f)
                    clone.SourceLineHeight = ink.MedianInkBandHeight;

                filtered.Add(clone);
            }

            return mergeLines ? OcrTextBlock.MergeNearbyLines(filtered) : filtered;
        }

        private static bool IsLikelyGraphicNoiseSymbol(
            FastPixelBuffer buf,
            string trimmed,
            Rectangle rect,
            IReadOnlyList<OcrTextBlock> allLines,
            int index)
        {
            if (trimmed.Length != 1) return false;
            char ch = trimmed[0];
            if (ch != '0' && ch != 'o' && ch != 'O' && ch != 'l' && ch != 'I' && ch != '|' && ch != '.' && ch != ',' && ch != '-' && ch != '_' && ch != '・')
                return false;

            // 若同一水平行紧邻处存在正常文本，则不误杀（如表格中的真实单个数字 "0"）
            int cy = rect.Top + rect.Height / 2;
            for (int j = 0; j < allLines.Count; j++)
            {
                if (j == index) continue;
                var o = allLines[j].Bounds;
                if (allLines[j].Text.Trim().Length >= 2 && Math.Abs((o.Top + o.Height / 2) - cy) <= Math.Max(8, rect.Height))
                {
                    int hGap = Math.Max(0, Math.Max(o.Left - rect.Right, rect.Left - o.Right));
                    if (hGap <= Math.Max(40, rect.Height * 3))
                        return false;
                }
            }

            // 检查边框背景色差离散度：纯 UI 背景离散度极低，卡通图形眼睛/图标周边色彩渐变剧烈
            int left = Math.Max(0, rect.Left - 3);
            int right = Math.Min(buf.Width - 1, rect.Right + 2);
            int top = Math.Max(0, rect.Top - 3);
            int bottom = Math.Min(buf.Height - 1, rect.Bottom + 2);

            int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
            for (int x = left; x <= right; x += 2)
            {
                foreach (int y in new[] { top, bottom })
                {
                    var c = buf.GetColor(x, y);
                    if (c.R < minR) minR = c.R; if (c.R > maxR) maxR = c.R;
                    if (c.G < minG) minG = c.G; if (c.G > maxG) maxG = c.G;
                    if (c.B < minB) minB = c.B; if (c.B > maxB) maxB = c.B;
                }
            }
            int spread = (maxR - minR) + (maxG - minG) + (maxB - minB);
            return spread > 65;
        }

        private sealed class RenderBlockPlan
        {
            public OcrTextBlock Source = null!;
            public string Text = string.Empty;
            public Rectangle CoverRect;
            public Rectangle BaseTextRect;
            public Rectangle ExpandedTextRect;
            public Rectangle ActiveDrawRect;
            public System.Drawing.Color BgColor;
            public System.Drawing.Color FgColor;
            public OcrTextAlignment ResolvedAlign;
            public bool TopAlign;
            public int EffectiveLines;
            public float TargetEmSize;
            public bool IsBold;
            public InkProfile Ink;
            public float MaxFitFontSize;
            public float AssignedFontSize;
        }

        public static Bitmap RenderBlocks(Bitmap source, IReadOnlyList<OcrTextBlock> blocks, int expandPadding = 3)
        {
            var canvas = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            if (source.HorizontalResolution > 0 && source.VerticalResolution > 0)
                canvas.SetResolution(source.HorizontalResolution, source.VerticalResolution);

            var pixelBuf = new FastPixelBuffer(source);
            var plans = BuildRenderPlans(pixelBuf, blocks, expandPadding);

            using (var g = Graphics.FromImage(canvas))
            {
                // 先以纯像素 1:1 无损拷贝底图，避免跨 DPI 分辨率下 GDI+ 自动插值柔化原图
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);

                // 再切回混合模式，先统一完成字号聚类决策，再分两遍绘制（先背景遮罩、后全部文字，防止邻块互相裁剪）
                g.CompositingMode = CompositingMode.SourceOver;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                if (plans.Count > 0)
                {
                    AssignUnifiedFontSizes(g, plans);

                    foreach (var p in plans)
                    {
                        using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(255, p.BgColor.R, p.BgColor.G, p.BgColor.B));
                        using var path = CreateRoundedRect(p.CoverRect, 4);
                        g.FillPath(bgBrush, path);
                    }

                    foreach (var p in plans)
                    {
                        DrawPlannedText(g, p);
                    }
                }
            }
            return canvas;
        }

        private static List<RenderBlockPlan> BuildRenderPlans(
            FastPixelBuffer buf,
            IReadOnlyList<OcrTextBlock> blocks,
            int expandPadding)
        {
            var plans = new List<RenderBlockPlan>();
            var imageRect = new Rectangle(0, 0, buf.Width, buf.Height);

            foreach (var b in blocks)
            {
                if (string.IsNullOrWhiteSpace(b.TranslatedText)) continue;

                var clampedSource = b.Bounds;
                clampedSource.Intersect(imageRect);
                if (clampedSource.Width < 4 || clampedSource.Height < 4) continue;

                var coverRect = clampedSource;
                coverRect.Inflate(expandPadding, expandPadding);
                coverRect.Intersect(imageRect);
                if (coverRect.Width < 8 || coverRect.Height < 8) continue;

                System.Drawing.Color bg = SampleBorderColor(buf, coverRect);
                double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
                System.Drawing.Color fg = luma > 140
                    ? System.Drawing.Color.FromArgb(17, 24, 39)
                    : System.Drawing.Color.FromArgb(248, 250, 252);

                int innerPad = Math.Min(4, Math.Min(coverRect.Width, coverRect.Height) / 7);
                var baseTextRect = coverRect;
                baseTextRect.Inflate(-innerPad, -innerPad);
                if (baseTextRect.Width < 4 || baseTextRect.Height < 4)
                    baseTextRect = coverRect;

                bool isVertical = b.IsVertical || (clampedSource.Height > clampedSource.Width * 2.2 && (b.Text?.Trim().Length ?? 0) >= 2 && b.LineCount <= 1);
                InkProfile ink = MeasureInkProfile(buf, clampedSource, bg, b.SourceLineHeight, b.LineCount, isVertical);

                int effLines = ResolveEffectiveLineCount(b, ink, clampedSource, isVertical);
                float targetEm = EstimateTargetFontSize(b, ink, clampedSource, effLines, isVertical);

                plans.Add(new RenderBlockPlan
                {
                    Source = b,
                    Text = b.TranslatedText.Trim(),
                    CoverRect = coverRect,
                    BaseTextRect = baseTextRect,
                    ExpandedTextRect = baseTextRect,
                    ActiveDrawRect = baseTextRect,
                    BgColor = bg,
                    FgColor = fg,
                    ResolvedAlign = b.Alignment,
                    EffectiveLines = effLines,
                    TargetEmSize = targetEm,
                    IsBold = b.IsBoldHint || ink.IsBold,
                    Ink = ink
                });
            }

            ResolveContextualAlignments(plans, buf.Width, buf);
            foreach (var p in plans)
            {
                p.ExpandedTextRect = ComputeSafeExpandedRect(buf, p, plans);
            }
            return plans;
        }

        private static int ResolveEffectiveLineCount(OcrTextBlock b, InkProfile ink, Rectangle clampedSource, bool isVertical)
        {
            if (isVertical)
                return Math.Max(1, ink.DetectedLineCount);

            int explicitLines = b.LineCount > 1 ? b.LineCount : CountExplicitLines(b.Text);
            if (explicitLines > 1)
            {
                if (ink.HasInk && ink.DetectedLineCount > explicitLines && ink.MedianInkBandHeight >= 5f)
                {
                    // VLM 有时少报行数；若像素扫描检出明显一致的更多行且单行高合理，采用视觉行数
                    float approxPerBand = (float)clampedSource.Height / ink.DetectedLineCount;
                    if (approxPerBand >= ink.MedianInkBandHeight * 0.9f)
                        return ink.DetectedLineCount;
                }
                return explicitLines;
            }

            // 单行/未标注多行时：若像素扫描明确分成 >=2 条完整文字带，按真实视觉行数计
            if (ink.HasInk && ink.DetectedLineCount >= 2 && ink.MedianInkBandHeight >= 5f)
                return ink.DetectedLineCount;

            return 1;
        }

        private static int CountExplicitLines(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 1;
            int cnt = 0;
            foreach (var part in text!.Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(part))
                    cnt++;
            }
            return Math.Max(1, cnt);
        }

        private static float EstimateTargetFontSize(
            OcrTextBlock b,
            InkProfile ink,
            Rectangle clampedSource,
            int effLines,
            bool isVertical)
        {
            float pxFromOcr = 0f;
            if (b.SourceLineHeight > 0 && effLines == Math.Max(1, b.LineCount))
                pxFromOcr = b.SourceLineHeight * 0.84f;
            else
                pxFromOcr = ((float)clampedSource.Height / Math.Max(1, effLines)) * 0.78f;

            if (isVertical)
            {
                float colEst = ink.HasInk && ink.MedianInkBandHeight >= 5f
                    ? ink.MedianInkBandHeight / 0.80f
                    : Math.Min(clampedSource.Width, clampedSource.Height) * 0.75f;
                return Clamp(colEst, 9f, 64f);
            }

            float chosen = pxFromOcr;
            if (ink.HasInk && ink.MedianInkBandHeight >= 5f)
            {
                // Microsoft YaHei UI 在 GraphicsUnit.Pixel 下可视字形高度约为 em 的 0.78 倍
                float pxFromInk = ink.MedianInkBandHeight / 0.78f;
                if (pxFromOcr <= 0 || (pxFromInk >= pxFromOcr * 0.55f && pxFromInk <= pxFromOcr * 1.85f))
                {
                    chosen = pxFromInk * 0.78f + pxFromOcr * 0.22f;
                }
            }

            float softMax = Math.Min(68f, Math.Max(14f, (clampedSource.Height / (float)Math.Max(1, effLines)) * 1.45f));
            return Clamp(chosen, 9f, softMax);
        }

        private static InkProfile MeasureInkProfile(
            FastPixelBuffer buf,
            Rectangle rect,
            System.Drawing.Color bg,
            float hintLineH,
            int hintLines,
            bool isVertical)
        {
            var profile = new InkProfile();
            if (rect.Width < 4 || rect.Height < 4) return profile;

            int insetX = rect.Width >= 24 ? 1 : 0;
            int insetY = rect.Height >= 24 ? 1 : 0;
            int x0 = rect.Left + insetX;
            int x1 = rect.Right - 1 - insetX;
            int y0 = rect.Top + insetY;
            int y1 = rect.Bottom - 1 - insetY;
            int w = x1 - x0 + 1;
            int h = y1 - y0 + 1;
            if (w <= 1 || h <= 1) return profile;

            int threshold = 54;
            int totalInk = CountInkPixels(buf, x0, y0, x1, y1, bg, threshold);
            if (totalInk < Math.Max(6, (int)(w * h * 0.008)))
            {
                threshold = 32;
                totalInk = CountInkPixels(buf, x0, y0, x1, y1, bg, threshold);
            }
            if (totalInk < 4) return profile;

            profile.HasInk = true;
            int inkMinX = int.MaxValue, inkMaxX = int.MinValue;

            if (isVertical)
            {
                // 竖排文本按列投影测每列字宽
                bool[] colActive = new bool[w];
                for (int x = x0; x <= x1; x++)
                {
                    int colCount = 0;
                    for (int y = y0; y <= y1; y++)
                    {
                        if (!buf.MatchesBg(x, y, bg, threshold))
                            colCount++;
                    }
                    // 忽略整条框线
                    if (colCount >= 1 && colCount < h * 0.90)
                        colActive[x - x0] = true;
                }
                var bands = ExtractBands(colActive, gapBridge: w >= 18 ? 1 : 0);
                profile.DetectedLineCount = Math.Max(1, bands.Count);
                profile.MedianInkBandHeight = bands.Count > 0 ? MedianBandSize(bands) : w * 0.72f;
                profile.InkLeft = x0;
                profile.InkRight = x1;
                profile.LeftMargin = 0;
                profile.RightMargin = 0;
                return profile;
            }

            bool[] rowActive = new bool[h];
            int[] rowInkCounts = new int[h];
            int[] rowMinXs = new int[h];
            int[] rowMaxXs = new int[h];

            for (int y = y0; y <= y1; y++)
            {
                int ry = y - y0;
                int cnt = 0;
                int runs = 0;
                bool inRun = false;
                int rMinX = int.MaxValue, rMaxX = int.MinValue;

                for (int x = x0; x <= x1; x++)
                {
                    bool isInk = !buf.MatchesBg(x, y, bg, threshold);
                    if (isInk)
                    {
                        cnt++;
                        if (!inRun) { runs++; inRun = true; }
                        if (x < rMinX) rMinX = x;
                        if (x > rMaxX) rMaxX = x;
                    }
                    else
                    {
                        inRun = false;
                    }
                }

                // 排除框线/分隔线（单段实线横贯 90% 以上宽度）
                bool looksLikeBorderLine = cnt > w * 0.90 && runs <= 2;
                if (cnt >= 1 && !looksLikeBorderLine)
                {
                    rowActive[ry] = true;
                    rowInkCounts[ry] = cnt;
                    rowMinXs[ry] = rMinX;
                    rowMaxXs[ry] = rMaxX;
                    if (rMinX < inkMinX) inkMinX = rMinX;
                    if (rMaxX > inkMaxX) inkMaxX = rMaxX;
                }
            }

            if (inkMinX > inkMaxX)
            {
                profile.HasInk = false;
                return profile;
            }

            int approxBandBridge = (hintLineH >= 20f || (hintLines <= 1 && h >= 20)) ? 1 : 0;
            var rawBands = ExtractBands(rowActive, gapBridge: approxBandBridge);
            if (rawBands.Count == 0)
            {
                profile.HasInk = false;
                return profile;
            }

            int maxBandH = 0;
            foreach (var b in rawBands)
            {
                int bh = b.End - b.Start + 1;
                if (bh > maxBandH) maxBandH = bh;
            }

            // 过滤 1-2px 零星噪点带或细下划线
            var validBands = new List<(int Start, int End)>();
            int minKeep = maxBandH >= 6 ? Math.Max(3, (int)Math.Floor(maxBandH * 0.35)) : 1;
            foreach (var b in rawBands)
            {
                if (b.End - b.Start + 1 >= minKeep)
                    validBands.Add(b);
            }
            if (validBands.Count == 0) validBands = rawBands;

            float medBandH = MedianBandSize(validBands);
            profile.DetectedLineCount = validBands.Count;
            profile.MedianInkBandHeight = medBandH;
            profile.InkLeft = inkMinX;
            profile.InkRight = inkMaxX;
            profile.LeftMargin = Math.Max(0, inkMinX - rect.Left);
            profile.RightMargin = Math.Max(0, rect.Right - 1 - inkMaxX);

            // 粗体判别与代表前景色采样：用高对比核心笔画阈值过滤抗锯齿边缘，防止常规小号字体因 AA 边缘偏宽被误判为 Bold
            int coreThreshold = Math.Max(threshold + 45, 120);
            double strokeSum = 0;
            int strokeCount = 0;
            long bandAreaSum = 0;
            long bandInkSum = 0;
            long fgRSum = 0, fgGSum = 0, fgBSum = 0, fgSamples = 0;
            int maxValidStrokeRun = Math.Max(2, (int)Math.Ceiling(medBandH * 0.45f));

            foreach (var band in validBands)
            {
                int bMinX = int.MaxValue, bMaxX = int.MinValue;
                long bInk = 0;
                for (int ry = band.Start; ry <= band.End; ry++)
                {
                    if (!rowActive[ry]) continue;
                    if (rowMinXs[ry] < bMinX) bMinX = rowMinXs[ry];
                    if (rowMaxXs[ry] > bMaxX) bMaxX = rowMaxXs[ry];

                    int y = y0 + ry;
                    int runLen = 0;
                    for (int x = rowMinXs[ry]; x <= rowMaxXs[ry]; x++)
                    {
                        if (!buf.MatchesBg(x, y, bg, coreThreshold))
                        {
                            runLen++;
                            bInk++;
                            var fc = buf.GetColor(x, y);
                            fgRSum += fc.R; fgGSum += fc.G; fgBSum += fc.B; fgSamples++;
                        }
                        else
                        {
                            if (!buf.MatchesBg(x, y, bg, threshold) && fgSamples < 256)
                            {
                                var fc = buf.GetColor(x, y);
                                fgRSum += fc.R; fgGSum += fc.G; fgBSum += fc.B; fgSamples++;
                            }
                            if (runLen > 0)
                            {
                                if (runLen <= maxValidStrokeRun) { strokeSum += runLen; strokeCount++; }
                                runLen = 0;
                            }
                        }
                    }
                    if (runLen > 0 && runLen <= maxValidStrokeRun)
                    {
                        strokeSum += runLen;
                        strokeCount++;
                    }
                }

                if (bMaxX >= bMinX)
                {
                    bandAreaSum += (long)(bMaxX - bMinX + 1) * (band.End - band.Start + 1);
                    bandInkSum += bInk;
                }
            }

            if (fgSamples > 0)
            {
                profile.DominantFgArgb = System.Drawing.Color.FromArgb(
                    255,
                    (int)(fgRSum / fgSamples),
                    (int)(fgGSum / fgSamples),
                    (int)(fgBSum / fgSamples)).ToArgb();
            }

            if (medBandH >= 13.5f && bandAreaSum > 0 && strokeCount >= 6)
            {
                float approxEm = medBandH / 0.80f;
                double avgStroke = strokeSum / strokeCount;
                double strokeRatio = avgStroke / approxEm;
                double fillRatio = (double)bandInkSum / bandAreaSum;
                profile.IsBold = strokeRatio >= 0.145 && fillRatio >= 0.28 && fillRatio <= 0.68;
            }

            return profile;
        }

        private static int CountInkPixels(FastPixelBuffer buf, int x0, int y0, int x1, int y1, System.Drawing.Color bg, int threshold)
        {
            int count = 0;
            int stepX = (x1 - x0) > 200 ? 2 : 1;
            int stepY = (y1 - y0) > 200 ? 2 : 1;
            for (int y = y0; y <= y1; y += stepY)
            {
                for (int x = x0; x <= x1; x += stepX)
                {
                    if (!buf.MatchesBg(x, y, bg, threshold))
                        count++;
                }
            }
            return count * stepX * stepY;
        }

        private static List<(int Start, int End)> ExtractBands(bool[] active, int gapBridge)
        {
            var bands = new List<(int Start, int End)>();
            int i = 0;
            while (i < active.Length)
            {
                if (!active[i]) { i++; continue; }
                int start = i;
                int end = i;
                while (end + 1 < active.Length)
                {
                    if (active[end + 1])
                    {
                        end++;
                    }
                    else if (gapBridge > 0 && end + 1 + gapBridge < active.Length)
                    {
                        bool bridged = false;
                        for (int k = 1; k <= gapBridge; k++)
                        {
                            if (active[end + 1 + k])
                            {
                                end = end + 1 + k;
                                bridged = true;
                                break;
                            }
                        }
                        if (!bridged) break;
                    }
                    else
                    {
                        break;
                    }
                }
                bands.Add((start, end));
                i = end + 1;
            }
            return bands;
        }

        private static float MedianBandSize(List<(int Start, int End)> bands)
        {
            var sizes = new List<int>(bands.Count);
            foreach (var b in bands) sizes.Add(b.End - b.Start + 1);
            sizes.Sort();
            return sizes[sizes.Count / 2];
        }

        private static void ResolveContextualAlignments(List<RenderBlockPlan> plans, int imgW, FastPixelBuffer buf)
        {
            if (plans.Count == 0) return;

            float avgEm = plans.Select(p => p.TargetEmSize).DefaultIfEmpty(16f).Average();
            int edgeTol = Math.Max(12, (int)Math.Round(avgEm * 0.85f));
            int widthDiffMin = Math.Max(16, (int)Math.Round(avgEm * 0.9f));

            // 1. 先利用墨迹框内的显著非对称留白修正 Auto
            foreach (var p in plans)
            {
                if (p.ResolvedAlign != OcrTextAlignment.Auto || !p.Ink.HasInk) continue;
                int tight = Math.Max(6, (int)Math.Ceiling(p.TargetEmSize * 0.45f));
                int wide = Math.Max(14, (int)Math.Ceiling(p.TargetEmSize * 1.15f));
                if (p.Ink.LeftMargin <= tight && p.Ink.RightMargin >= wide && p.Ink.RightMargin > p.Ink.LeftMargin * 2.4)
                    p.ResolvedAlign = OcrTextAlignment.Left;
                else if (p.Ink.RightMargin <= tight && p.Ink.LeftMargin >= wide && p.Ink.LeftMargin > p.Ink.RightMargin * 2.4)
                    p.ResolvedAlign = OcrTextAlignment.Right;
            }

            // 2. 整图同列/上下对齐传播与纠偏：
            //    若某非按钮块与同容器内上下较宽块的左/右边缘齐平（且中心不齐平），
            //    即便 VLM 误标成 Center，也纠正为与同列一致的 Left / Right。
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    bool isButtonOrPill = LooksLikePillButton(buf, p);
                    if (isButtonOrPill)
                    {
                        if (p.ResolvedAlign == OcrTextAlignment.Auto)
                            p.ResolvedAlign = OcrTextAlignment.Center;
                        continue;
                    }

                    // 第一轮仅修正 Auto；第二轮当同列宽块明确为 Left/Right 时，连带纠正误标的 Center 短标题
                    bool allowOverrideCenter = pass == 1 && p.ResolvedAlign == OcrTextAlignment.Center && p.EffectiveLines <= 2;
                    if (p.ResolvedAlign != OcrTextAlignment.Auto && !allowOverrideCenter)
                        continue;

                    int leftPeers = 0;
                    int rightPeers = 0;
                    int explicitLeftVotes = 0;
                    int explicitRightVotes = 0;

                    for (int j = 0; j < plans.Count; j++)
                    {
                        if (i == j) continue;
                        var o = plans[j];

                        // 同一卡片/容器通常共享相近背景色；跨背景色（如白底文字 vs 黑底按钮）不互相传播
                        if (ColorManhattan(p.BgColor, o.BgColor) > 45) continue;

                        int vOverlap = Math.Min(p.Source.Bounds.Bottom, o.Source.Bounds.Bottom) - Math.Max(p.Source.Bounds.Top, o.Source.Bounds.Top);
                        if (vOverlap > Math.Min(p.Source.Bounds.Height, o.Source.Bounds.Height) * 0.4) continue;

                        int vDist = p.Source.Bounds.Top >= o.Source.Bounds.Bottom
                            ? p.Source.Bounds.Top - o.Source.Bounds.Bottom
                            : o.Source.Bounds.Top - p.Source.Bounds.Bottom;
                        if (vDist > Math.Max(140, (int)(avgEm * 8.5f))) continue;

                        int dLeft = Math.Abs(p.Source.Bounds.Left - o.Source.Bounds.Left);
                        int dRight = Math.Abs(p.Source.Bounds.Right - o.Source.Bounds.Right);
                        int dCenter = Math.Abs((p.Source.Bounds.Left + p.Source.Bounds.Right) / 2 - (o.Source.Bounds.Left + o.Source.Bounds.Right) / 2);
                        int dWidth = Math.Abs(p.Source.Bounds.Width - o.Source.Bounds.Width);

                        if (dLeft <= edgeTol && dWidth >= widthDiffMin && dLeft * 1.4 < dCenter)
                        {
                            leftPeers++;
                            bool peerIsLeftOrWide = o.ResolvedAlign == OcrTextAlignment.Left
                                || (o.Source.Bounds.Width >= p.Source.Bounds.Width * 1.35 && o.Source.Bounds.Width >= avgEm * 10f);
                            if (peerIsLeftOrWide) explicitLeftVotes++;
                        }
                        else if (dRight <= edgeTol && dWidth >= widthDiffMin && dRight * 1.4 < dCenter)
                        {
                            rightPeers++;
                            bool peerIsRightOrWide = o.ResolvedAlign == OcrTextAlignment.Right
                                || (o.Source.Bounds.Width >= p.Source.Bounds.Width * 1.35 && o.Source.Bounds.Width >= avgEm * 10f);
                            if (peerIsRightOrWide) explicitRightVotes++;
                        }
                    }

                    if (allowOverrideCenter)
                    {
                        if (explicitLeftVotes >= 1 && explicitRightVotes == 0)
                            p.ResolvedAlign = OcrTextAlignment.Left;
                        else if (explicitRightVotes >= 1 && explicitLeftVotes == 0)
                            p.ResolvedAlign = OcrTextAlignment.Right;
                    }
                    else
                    {
                        if (explicitLeftVotes >= 1 || (leftPeers >= 1 && leftPeers > rightPeers))
                            p.ResolvedAlign = OcrTextAlignment.Left;
                        else if (explicitRightVotes >= 1 || (rightPeers >= 1 && rightPeers > leftPeers))
                            p.ResolvedAlign = OcrTextAlignment.Right;
                    }
                }
            }

            // 3. 对仍为 Auto 的孤立块：长段/宽行正文倾向 Left，紧凑气泡/按钮/居中标题保留 Center
            foreach (var p in plans)
            {
                if (p.ResolvedAlign == OcrTextAlignment.Auto)
                {
                    bool marginsSymmetric = p.Ink.HasInk && Math.Abs(p.Ink.LeftMargin - p.Ink.RightMargin) <= Math.Max(4, (int)Math.Ceiling(p.TargetEmSize * 0.28f));
                    bool wideMultiline = p.EffectiveLines >= 2
                        && p.Source.Bounds.Width >= p.TargetEmSize * 15f
                        && !(marginsSymmetric && p.Source.Bounds.Width < p.TargetEmSize * 18f);
                    double centerX = (p.Source.Bounds.Left + p.Source.Bounds.Right) * 0.5;
                    bool offCenterWideLine = p.EffectiveLines == 1
                        && p.Source.Bounds.Width >= p.TargetEmSize * 11f
                        && Math.Abs(centerX - imgW * 0.5) > imgW * 0.08;

                    p.ResolvedAlign = (wideMultiline || offCenterWideLine)
                        ? OcrTextAlignment.Left
                        : OcrTextAlignment.Center;
                }

                p.TopAlign = p.ResolvedAlign != OcrTextAlignment.Center
                    && (p.EffectiveLines >= 2 || p.BaseTextRect.Height >= p.TargetEmSize * 2.0f);
            }
        }

        private static bool LooksLikePillButton(FastPixelBuffer buf, RenderBlockPlan plan)
        {
            if (plan.EffectiveLines > 1 || plan.Source.Bounds.Width > plan.TargetEmSize * 18f)
                return false;

            // 检查文本框左右两侧较近距离是否存在相同按钮纯色底且在更外侧突变到外部页面色
            int midY = Math.Max(0, Math.Min(buf.Height - 1, plan.CoverRect.Top + plan.CoverRect.Height / 2));
            int padDist = Math.Max(14, (int)Math.Ceiling(plan.TargetEmSize * 1.1f));
            int farDist = Math.Max(36, (int)Math.Ceiling(plan.TargetEmSize * 2.8f));

            var leftFar = buf.GetColor(plan.CoverRect.Left - farDist, midY);
            var rightFar = buf.GetColor(plan.CoverRect.Right + farDist, midY);
            bool outsideDifferent = ColorManhattan(plan.BgColor, leftFar) > 55 && ColorManhattan(plan.BgColor, rightFar) > 55;
            if (outsideDifferent) return true;

            var topFar = buf.GetColor(plan.CoverRect.Left + plan.CoverRect.Width / 2, plan.CoverRect.Top - padDist * 2);
            var botFar = buf.GetColor(plan.CoverRect.Left + plan.CoverRect.Width / 2, plan.CoverRect.Bottom + padDist * 2);
            return ColorManhattan(plan.BgColor, topFar) > 55 && ColorManhattan(plan.BgColor, botFar) > 55;
        }

        private static int ColorManhattan(System.Drawing.Color a, System.Drawing.Color b)
            => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

        private static Rectangle ComputeSafeExpandedRect(FastPixelBuffer buf, RenderBlockPlan plan, IReadOnlyList<RenderBlockPlan> allPlans)
        {
            var r = plan.BaseTextRect;
            int maxExtraW = Math.Max(24, (int)Math.Round(r.Width * 0.52));
            int yTop = Math.Max(0, r.Top + 1);
            int yBot = Math.Min(buf.Height - 1, r.Bottom - 1);
            if (yBot < yTop)
            {
                yTop = Math.Max(0, plan.CoverRect.Top + 2);
                yBot = Math.Min(buf.Height - 1, plan.CoverRect.Bottom - 2);
            }
            if (yBot < yTop) return r;

            // 注意：plan.CoverRect 内部会在绘制时整体被纯 BgColor 覆盖擦除，
            // 因此像素检查只需针对 CoverRect 之外的周围区域，避免扫到原本待擦除的文字边缘而提前中断扩展。
            int ScanRightLimit()
            {
                int limit = Math.Min(buf.Width - 4, r.Right + maxExtraW);
                foreach (var other in allPlans)
                {
                    if (ReferenceEquals(other, plan)) continue;
                    int vOverlap = Math.Min(plan.CoverRect.Bottom, other.CoverRect.Bottom) - Math.Max(plan.CoverRect.Top, other.CoverRect.Top);
                    if (vOverlap > 0 && other.CoverRect.Left > r.Right)
                        limit = Math.Min(limit, other.CoverRect.Left - 5);
                }
                int scanStart = Math.Max(r.Right, plan.CoverRect.Right);
                int right = Math.Min(limit, scanStart);
                for (int x = scanStart; x < limit; x++)
                {
                    if (!ColumnIsUniformBg(buf, x, yTop, yBot, plan.BgColor))
                        break;
                    right = x + 1;
                }
                return Math.Max(r.Right, right);
            }

            int ScanLeftLimit()
            {
                int limit = Math.Max(4, r.Left - maxExtraW);
                foreach (var other in allPlans)
                {
                    if (ReferenceEquals(other, plan)) continue;
                    int vOverlap = Math.Min(plan.CoverRect.Bottom, other.CoverRect.Bottom) - Math.Max(plan.CoverRect.Top, other.CoverRect.Top);
                    if (vOverlap > 0 && other.CoverRect.Right < r.Left)
                        limit = Math.Max(limit, other.CoverRect.Right + 5);
                }
                int scanStart = Math.Min(r.Left - 1, plan.CoverRect.Left - 1);
                int left = Math.Max(limit, scanStart + 1);
                for (int x = scanStart; x >= limit; x--)
                {
                    if (!ColumnIsUniformBg(buf, x, yTop, yBot, plan.BgColor))
                        break;
                    left = x;
                }
                return Math.Min(r.Left, left);
            }

            int newLeft = r.Left;
            int newRight = r.Right;

            if (plan.ResolvedAlign == OcrTextAlignment.Left)
            {
                newRight = Math.Max(r.Right, ScanRightLimit());
            }
            else if (plan.ResolvedAlign == OcrTextAlignment.Right)
            {
                newLeft = Math.Min(r.Left, ScanLeftLimit());
            }
            else
            {
                int leftReach = Math.Max(0, r.Left - ScanLeftLimit());
                int rightReach = Math.Max(0, ScanRightLimit() - r.Right);
                int sym = Math.Min(leftReach, rightReach);
                newLeft = r.Left - sym;
                newRight = r.Right + sym;
            }

            int newTop = r.Top;
            int newBottom = r.Bottom;
            if (plan.TopAlign)
            {
                int maxDown = Math.Min(buf.Height - 4, r.Bottom + Math.Max(14, (int)Math.Round(plan.TargetEmSize * 1.45f)));
                foreach (var other in allPlans)
                {
                    if (ReferenceEquals(other, plan)) continue;
                    int hOverlap = Math.Min(newRight, other.CoverRect.Right) - Math.Max(newLeft, other.CoverRect.Left);
                    if (hOverlap > 0 && other.CoverRect.Top > r.Bottom)
                        maxDown = Math.Min(maxDown, other.CoverRect.Top - 4);
                }
                int xL = Math.Max(0, newLeft);
                int xR = Math.Min(buf.Width - 1, newRight - 1);
                int scanStartY = Math.Max(r.Bottom, plan.CoverRect.Bottom);
                newBottom = Math.Max(r.Bottom, Math.Min(maxDown, scanStartY));
                for (int y = scanStartY; y < maxDown; y++)
                {
                    if (!RowIsUniformBg(buf, xL, xR, y, plan.BgColor))
                        break;
                    newBottom = y + 1;
                }
            }
            else
            {
                // 单行/垂直居中块：对称向纯色背景上下微扩行距空间（抵消 GDI+ Font.GetHeight 的 ~1.32x 额外留白，防止标题/按钮被硬缩字）
                int vMarginCap = Math.Max(6, (int)Math.Ceiling(plan.TargetEmSize * 0.45f));
                int minUp = Math.Max(2, r.Top - vMarginCap);
                int maxDown = Math.Min(buf.Height - 2, r.Bottom + vMarginCap);
                foreach (var other in allPlans)
                {
                    if (ReferenceEquals(other, plan)) continue;
                    int hOverlap = Math.Min(newRight, other.CoverRect.Right) - Math.Max(newLeft, other.CoverRect.Left);
                    if (hOverlap <= 0) continue;
                    if (other.CoverRect.Bottom <= r.Top)
                        minUp = Math.Max(minUp, other.CoverRect.Bottom + 3);
                    if (other.CoverRect.Top >= r.Bottom)
                        maxDown = Math.Min(maxDown, other.CoverRect.Top - 3);
                }

                int xL = Math.Max(0, r.Left);
                int xR = Math.Min(buf.Width - 1, r.Right - 1);
                int upScanStart = Math.Min(r.Top - 1, plan.CoverRect.Top - 1);
                int upReach = Math.Max(0, r.Top - Math.Max(minUp, upScanStart + 1));
                for (int y = upScanStart; y >= minUp; y--)
                {
                    if (!RowIsUniformBg(buf, xL, xR, y, plan.BgColor)) break;
                    upReach = r.Top - y;
                }

                int downScanStart = Math.Max(r.Bottom, plan.CoverRect.Bottom);
                int downReach = Math.Max(0, Math.Min(maxDown, downScanStart) - r.Bottom);
                for (int y = downScanStart; y < maxDown; y++)
                {
                    if (!RowIsUniformBg(buf, xL, xR, y, plan.BgColor)) break;
                    downReach = y + 1 - r.Bottom;
                }

                int symV = Math.Min(upReach, downReach);
                newTop = r.Top - symV;
                newBottom = r.Bottom + symV;
            }

            return new Rectangle(newLeft, newTop, Math.Max(r.Width, newRight - newLeft), Math.Max(r.Height, newBottom - newTop));
        }

        private static bool ColumnIsUniformBg(FastPixelBuffer buf, int x, int yTop, int yBot, System.Drawing.Color bg)
        {
            int step = Math.Max(1, (yBot - yTop) / 14);
            int total = 0, bad = 0;
            for (int y = yTop; y <= yBot; y += step)
            {
                total++;
                if (!buf.MatchesBg(x, y, bg, 28)) bad++;
            }
            return total > 0 && bad * 8 <= total;
        }

        private static bool RowIsUniformBg(FastPixelBuffer buf, int xLeft, int xRight, int y, System.Drawing.Color bg)
        {
            int step = Math.Max(1, (xRight - xLeft) / 20);
            int total = 0, bad = 0;
            for (int x = xLeft; x <= xRight; x += step)
            {
                total++;
                if (!buf.MatchesBg(x, y, bg, 28)) bad++;
            }
            return total > 0 && bad * 8 <= total;
        }

        private static void AssignUnifiedFontSizes(Graphics g, List<RenderBlockPlan> plans)
        {
            // 按粗细分离后做 1.18x 容差字号聚类，避免同级菜单/段落因长短不一出现大小乱跳
            foreach (var weightGroup in plans.GroupBy(p => p.IsBold))
            {
                var ordered = weightGroup.OrderBy(p => p.TargetEmSize).ToList();
                var clusters = new List<List<RenderBlockPlan>>();

                foreach (var p in ordered)
                {
                    if (clusters.Count == 0 || p.TargetEmSize > clusters[clusters.Count - 1][0].TargetEmSize * 1.18f)
                        clusters.Add(new List<RenderBlockPlan> { p });
                    else
                        clusters[clusters.Count - 1].Add(p);
                }

                foreach (var cluster in clusters)
                {
                    float tierTarget = MedianFloat(cluster.Select(c => c.TargetEmSize).ToList());
                    float tierUpper = Math.Min(68f, tierTarget * 1.04f);

                    foreach (var p in cluster)
                    {
                        using var sf = CreateTypographicFormat(p.ResolvedAlign, p.TopAlign);
                        float fitBase = FindMaxFittingFontSize(g, p.Text, tierUpper, MinBackfillFontPx, p.BaseTextRect, p.IsBold, sf);
                        if (fitBase >= tierTarget * 0.96f || p.ExpandedTextRect == p.BaseTextRect)
                        {
                            p.ActiveDrawRect = p.BaseTextRect;
                            p.MaxFitFontSize = fitBase;
                        }
                        else
                        {
                            float fitExpanded = FindMaxFittingFontSize(g, p.Text, tierUpper, MinBackfillFontPx, p.ExpandedTextRect, p.IsBold, sf);
                            if (fitExpanded > fitBase + 0.35f)
                            {
                                p.ActiveDrawRect = p.ExpandedTextRect;
                                p.MaxFitFontSize = fitExpanded;
                            }
                            else
                            {
                                p.ActiveDrawRect = p.BaseTextRect;
                                p.MaxFitFontSize = fitBase;
                            }
                        }
                    }

                    if (cluster.Count == 1)
                    {
                        cluster[0].AssignedFontSize = Math.Min(tierTarget, cluster[0].MaxFitFontSize);
                        continue;
                    }

                    float minFit = cluster.Min(c => c.MaxFitFontSize);
                    if (minFit >= tierTarget * 0.84f)
                    {
                        float unified = Math.Min(tierTarget, minFit);
                        foreach (var p in cluster)
                            p.AssignedFontSize = unified;
                        continue;
                    }

                    var viable = cluster
                        .Where(c => c.MaxFitFontSize >= tierTarget * 0.80f)
                        .Select(c => c.MaxFitFontSize)
                        .ToList();

                    float groupUnified = viable.Count > 0
                        ? Math.Min(tierTarget, viable.Min())
                        : Math.Min(tierTarget, MedianFloat(cluster.Select(c => c.MaxFitFontSize).ToList()));

                    foreach (var p in cluster)
                    {
                        p.AssignedFontSize = p.MaxFitFontSize >= groupUnified
                            ? groupUnified
                            : p.MaxFitFontSize;
                    }
                }
            }
        }

        private static float FindMaxFittingFontSize(
            Graphics g,
            string text,
            float maxFont,
            float minFont,
            Rectangle rect,
            bool isBold,
            StringFormat sf)
        {
            if (maxFont <= minFont) return minFont;
            FontStyle style = isBold ? FontStyle.Bold : FontStyle.Regular;

            if (FitsInRect(g, text, maxFont, style, rect, sf))
                return maxFont;
            if (!FitsInRect(g, text, minFont, style, rect, sf))
                return minFont;

            float lo = minFont;
            float hi = maxFont;
            for (int iter = 0; iter < 14; iter++)
            {
                float mid = (lo + hi) * 0.5f;
                if (FitsInRect(g, text, mid, style, rect, sf))
                    lo = mid;
                else
                    hi = mid;
            }
            return lo;
        }

        private static bool FitsInRect(Graphics g, string text, float fontSize, FontStyle style, Rectangle rect, StringFormat sf)
        {
            using var font = new Font(BackfillFontFamily, fontSize, style, GraphicsUnit.Pixel);
            SizeF measured = g.MeasureString(text, font, new SizeF(rect.Width, 10000f), sf);
            return measured.Width <= rect.Width + 0.6f && measured.Height <= rect.Height + 0.6f;
        }

        private static StringFormat CreateTypographicFormat(OcrTextAlignment align, bool topAlign)
        {
            var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
            sf.Alignment = align switch
            {
                OcrTextAlignment.Left => StringAlignment.Near,
                OcrTextAlignment.Right => StringAlignment.Far,
                _ => StringAlignment.Center
            };
            sf.LineAlignment = topAlign ? StringAlignment.Near : StringAlignment.Center;
            sf.Trimming = StringTrimming.Word;
            // GenericTypographic 默认带 LineLimit，会导致单行框内字距/行距稍大时整行被吞掉；
            // 移除 LineLimit 可确保单行字符稳定绘制不丢失。
            sf.FormatFlags &= ~(StringFormatFlags.NoClip | StringFormatFlags.LineLimit);
            return sf;
        }

        private static void DrawPlannedText(Graphics g, RenderBlockPlan p)
        {
            float size = Math.Max(MinBackfillFontPx, p.AssignedFontSize);
            FontStyle style = p.IsBold ? FontStyle.Bold : FontStyle.Regular;
            using var sf = CreateTypographicFormat(p.ResolvedAlign, p.TopAlign);
            using var finalFont = new Font(BackfillFontFamily, size, style, GraphicsUnit.Pixel);
            using var fgBrush = new SolidBrush(p.FgColor);
            var r = p.ActiveDrawRect;
            g.DrawString(p.Text, finalFont, fgBrush, new RectangleF(r.X, r.Y, r.Width, r.Height), sf);
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);

        private static float MedianFloat(List<float> values)
        {
            if (values.Count == 0) return 14f;
            values.Sort();
            int mid = values.Count / 2;
            return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) * 0.5f;
        }

        private static System.Drawing.Color SampleBorderColor(FastPixelBuffer buf, Rectangle rect)
        {
            var rList = new List<int>();
            var gList = new List<int>();
            var bList = new List<int>();

            int left = Math.Max(0, rect.Left - 2);
            int right = Math.Min(buf.Width - 1, rect.Right + 1);
            int top = Math.Max(0, rect.Top - 2);
            int bottom = Math.Min(buf.Height - 1, rect.Bottom + 1);

            int stepX = Math.Max(1, (right - left) / 16);
            int stepY = Math.Max(1, (bottom - top) / 12);

            for (int x = left; x <= right; x += stepX)
            {
                AddPixel(buf, x, top, rList, gList, bList);
                AddPixel(buf, x, bottom, rList, gList, bList);
            }
            for (int y = top; y <= bottom; y += stepY)
            {
                AddPixel(buf, left, y, rList, gList, bList);
                AddPixel(buf, right, y, rList, gList, bList);
            }

            if (rList.Count == 0) return System.Drawing.Color.White;
            rList.Sort();
            gList.Sort();
            bList.Sort();
            int mid = rList.Count / 2;
            return System.Drawing.Color.FromArgb(rList[mid], gList[mid], bList[mid]);
        }

        private static void AddPixel(FastPixelBuffer buf, int x, int y, List<int> r, List<int> g, List<int> b)
        {
            var c = buf.GetColor(x, y);
            r.Add(c.R);
            g.Add(c.G);
            b.Add(c.B);
        }

        private static GraphicsPath CreateRoundedRect(Rectangle r, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var path = new GraphicsPath();
            if (d <= 1)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static List<OcrTextBlock> ParseVlmBoxJson(string raw, int imgW, int imgH)
        {
            var list = new List<OcrTextBlock>();
            string json = ExtractJsonArray(raw);
            if (string.IsNullOrWhiteSpace(json)) return list;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    if (!el.TryGetProperty("box", out var boxEl) || boxEl.ValueKind != JsonValueKind.Array || boxEl.GetArrayLength() < 4)
                        continue;

                    double ymin = boxEl[0].GetDouble();
                    double xmin = boxEl[1].GetDouble();
                    double ymax = boxEl[2].GetDouble();
                    double xmax = boxEl[3].GetDouble();

                    if (ymin > ymax) (ymin, ymax) = (ymax, ymin);
                    if (xmin > xmax) (xmin, xmax) = (xmax, xmin);

                    // 兼容 0..1000 归一化坐标与 0..1 小数坐标
                    bool unitScale = xmax <= 1.0 && ymax <= 1.0 && xmax > 0 && ymax > 0;
                    double fx = unitScale ? imgW : imgW / 1000.0;
                    double fy = unitScale ? imgH : imgH / 1000.0;

                    int x = Math.Max(0, (int)Math.Floor(xmin * fx));
                    int y = Math.Max(0, (int)Math.Floor(ymin * fy));
                    int w = Math.Max(8, (int)Math.Ceiling((xmax - xmin) * fx));
                    int h = Math.Max(8, (int)Math.Ceiling((ymax - ymin) * fy));

                    var rect = new Rectangle(x, y, Math.Min(w, imgW - x), Math.Min(h, imgH - y));
                    if (rect.Width < 4 || rect.Height < 4) continue;

                    string src = el.TryGetProperty("src", out var sEl) && sEl.ValueKind == JsonValueKind.String ? (sEl.GetString() ?? "") : "";
                    string dst = el.TryGetProperty("dst", out var dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(dst)) continue;

                    var align = OcrTextAlignment.Auto;
                    if (el.TryGetProperty("align", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                    {
                        string aStr = (aEl.GetString() ?? "").Trim().ToLowerInvariant();
                        align = aStr switch
                        {
                            "left" or "l" or "start" => OcrTextAlignment.Left,
                            "center" or "c" or "middle" => OcrTextAlignment.Center,
                            "right" or "r" or "end" => OcrTextAlignment.Right,
                            _ => OcrTextAlignment.Auto
                        };
                    }

                    int lines = 0;
                    if (el.TryGetProperty("lines", out var lEl) && lEl.ValueKind == JsonValueKind.Number && lEl.TryGetInt32(out int parsedLines) && parsedLines >= 1)
                        lines = parsedLines;
                    if (lines < 1)
                        lines = Math.Max(1, CountExplicitLines(src));

                    bool isBoldHint = el.TryGetProperty("bold", out var bEl) && bEl.ValueKind == JsonValueKind.True;
                    string cleanSrc = src.Trim();
                    bool isVertical = (el.TryGetProperty("vertical", out var vEl) && vEl.ValueKind == JsonValueKind.True)
                                      || (lines == 1 && rect.Height > rect.Width * 2.2 && cleanSrc.Length >= 2);

                    list.Add(new OcrTextBlock
                    {
                        Bounds = rect,
                        Text = cleanSrc,
                        TranslatedText = dst.Trim(),
                        Alignment = align,
                        LineCount = lines,
                        SourceLineHeight = isVertical ? 0f : (float)rect.Height / lines,
                        IsBoldHint = isBoldHint,
                        IsVertical = isVertical
                    });
                }
            }
            catch
            {
                // Ignore malformed JSON
            }
            return list;
        }

        private static bool TryParseStringArray(string raw, out List<string> items)
        {
            items = new List<string>();
            string json = ExtractJsonArray(raw);
            if (string.IsNullOrWhiteSpace(json)) return false;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    items.Add(el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString());
                }
                return items.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractJsonArray(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            int start = raw.IndexOf('[');
            int end = raw.LastIndexOf(']');
            if (start >= 0 && end > start)
                return raw.Substring(start, end - start + 1);
            return "";
        }

        private static string NormalizeOcrLang(string? lang) => (lang ?? "").Trim().ToLowerInvariant() switch
        {
            "auto" or "" => string.IsNullOrWhiteSpace(Common.appSettings.GlobalOCRLang) ? "jpn" : Common.appSettings.GlobalOCRLang,
            "jp" or "ja" or "jpn" => "jpn",
            "en" or "eng" => "eng",
            "zh" or "zh-cn" or "chi_sim" => "chi_sim",
            "kr" or "ko" or "kor" => "kor",
            _ => lang!
        };

        private static string NormalizeTranslatorLang(string? lang) => (lang ?? "").Trim().ToLowerInvariant() switch
        {
            "jpn" or "ja" or "jp" => "jp",
            "eng" or "en" => "en",
            "chi_sim" or "chi_tra" or "zh" => "zh",
            "kor" or "kr" => "kr",
            "auto" or "" => "auto",
            _ => lang!
        };

        private static string FormatLangName(string code) => (code ?? "").Trim().ToLowerInvariant() switch
        {
            "jp" or "ja" or "jpn" => "Japanese",
            "zh" or "zh-cn" or "chi_sim" => "Simplified Chinese",
            "en" or "eng" => "English",
            "kr" or "ko" or "kor" => "Korean",
            _ => "auto"
        };
    }
}
