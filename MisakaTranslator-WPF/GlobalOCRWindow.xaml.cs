#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OCRLibrary;
using TranslatorLibrary;
using TranslatorLibrary.LLM;

namespace MisakaTranslator_WPF
{
    /// <summary>
    /// 轻量化办公 / 快捷翻译浮窗：支持截图 OCR 翻译与划词/剪贴板翻译，
    /// 对接大模型流式输出（无历史上下文隔离），支持 Pin 常驻与失焦自动隐藏。
    /// </summary>
    public partial class GlobalOCRWindow : Window
    {
        private Bitmap? _img;
        private Rectangle? _sourcePhysBounds;
        private string? _initialText;
        private bool _isInitializing = true;
        private bool _isPinned;
        private bool _isClosing;
        private CancellationTokenSource? _cts;
        private Task? _visionTask;
        private List<OcrTextBlock>? _cachedOcrBlocks;
        private string? _cachedOcrEngine;
        private readonly Dictionary<BackfillMode, List<OcrTextBlock>> _cachedBackfillByMode
            = new Dictionary<BackfillMode, List<OcrTextBlock>>();

        public GlobalOCRWindow(Bitmap i, Rectangle? sourcePhysBounds = null)
        {
            InitializeComponent();
            _img = i;
            _sourcePhysBounds = sourcePhysBounds;
            InitControls();
        }

        public GlobalOCRWindow(string initialText)
        {
            InitializeComponent();
            _initialText = initialText;
            InitControls();
        }

        public static void ShowAtCursor(Bitmap img, Rectangle? sourcePhysBounds = null)
        {
            var win = new GlobalOCRWindow(img, sourcePhysBounds);
            PositionAtCursor(win);
            win.Show();
        }

        public static void ShowAtCursor(string text)
        {
            var win = new GlobalOCRWindow(text);
            PositionAtCursor(win);
            win.Show();
        }

        private static void PositionAtCursor(GlobalOCRWindow win)
        {
            Windows.Win32.PInvoke.GetCursorPos(out System.Drawing.Point cursor);
            double scale = Common.GetDpiScaleAtPhysicalPoint(cursor.X, cursor.Y);
            if (scale <= 0) scale = 1.0;

            var screen = System.Windows.Forms.Screen.FromPoint(cursor);
            var wa = screen.WorkingArea;
            double waLeft = wa.Left / scale;
            double waTop = wa.Top / scale;
            double waRight = wa.Right / scale;
            double waBottom = wa.Bottom / scale;

            double x = cursor.X / scale + 12;
            double y = cursor.Y / scale + 12;

            if (x + win.Width > waRight) x = Math.Max(waLeft + 8, waRight - win.Width - 8);
            if (y + 340 > waBottom) y = Math.Max(waTop + 8, waBottom - 360);

            win.Left = Math.Max(waLeft + 8, x);
            win.Top = Math.Max(waTop + 8, y);
        }

        private void InitControls()
        {
            _isInitializing = true;
            try
            {
                bool isVision = _img != null && Common.appSettings.UseVisionLlm;
                VisionToggle.Visibility = _img != null ? Visibility.Visible : Visibility.Collapsed;
                BackfillBar.Visibility = _img != null ? Visibility.Visible : Visibility.Collapsed;
                VisionToggle.IsChecked = Common.appSettings.UseVisionLlm;

                SelectComboByTag(SrcLangCombo, isVision ? "auto" : Common.appSettings.GlobalOCRLang, 0);
                SelectComboByTag(DstLangCombo, string.IsNullOrWhiteSpace(Common.UsingDstLang) ? "zh" : Common.UsingDstLang, 0);
                SelectComboByTag(BackfillModeCombo, Common.appSettings.DesktopBackfillMode, 0);

                var mgr = LlmProfileManager.Shared;
                var profiles = mgr.GetProfileNames();
                ProfileCombo.ItemsSource = profiles;

                string preferred = !string.IsNullOrWhiteSpace(Common.appSettings.OfficeLlmProfile) &&
                                   mgr.Profiles.ContainsKey(Common.appSettings.OfficeLlmProfile)
                    ? Common.appSettings.OfficeLlmProfile
                    : mgr.ActiveProfileName;
                ProfileCombo.SelectedItem = preferred;
            }
            finally
            {
                _isInitializing = false;
            }
        }

        private static void SelectComboByTag(ComboBox combo, string? tag, int fallbackIndex)
        {
            if (!string.IsNullOrWhiteSpace(tag))
            {
                foreach (ComboBoxItem item in combo.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        return;
                    }
                }
            }
            if (combo.Items.Count > fallbackIndex)
                combo.SelectedIndex = fallbackIndex;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            ClampToWorkArea();

            if (_img != null)
                await RunOcrAndTranslateAsync();
            else if (!string.IsNullOrWhiteSpace(_initialText))
            {
                sourceText.Text = _initialText;
                await RunTranslateAsync(_initialText!);
            }
        }

        private void ClampToWorkArea()
        {
            Windows.Win32.PInvoke.GetCursorPos(out System.Drawing.Point cursor);
            double scale = Common.GetDpiScaleAtPhysicalPoint(cursor.X, cursor.Y);
            if (scale <= 0) scale = 1.0;

            var wa = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
            double waLeft = wa.Left / scale;
            double waTop = wa.Top / scale;
            double waRight = wa.Right / scale;
            double waBottom = wa.Bottom / scale;

            if (Left + Width > waRight) Left = Math.Max(waLeft + 8, waRight - Width - 8);
            if (Top + 260 > waBottom) Top = Math.Max(waTop + 8, waBottom - 320);
            if (Left < waLeft) Left = waLeft + 8;
            if (Top < waTop) Top = waTop + 8;
        }

        private async Task RunOcrAndTranslateAsync()
        {
            if (_img == null) return;

            _cachedBackfillByMode.Clear();
            _cachedOcrBlocks = null;
            _cachedOcrEngine = null;

            if (VisionToggle.IsChecked == true)
            {
                var task = RunVisionLlmCoreAsync();
                _visionTask = task;
                await task;
                return;
            }

            string ocrLang = (SrcLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? Common.appSettings.GlobalOCRLang;
            if (ocrLang == "auto")
                ocrLang = string.IsNullOrWhiteSpace(Common.appSettings.GlobalOCRLang) ? "jpn" : Common.appSettings.GlobalOCRLang;

            StatusText.Text = $"正在识别 ({Common.appSettings.OCRsource})…";
            FirstTransText.Text = "正在识别原文…";

            var sw = Stopwatch.StartNew();
            var (recognized, isDirectTranslated, errMsg, ocrBlocks, engineSrc) = await ExecuteOcrAsync(_img, ocrLang);
            _cachedOcrBlocks = ocrBlocks;
            _cachedOcrEngine = engineSrc;

            if (recognized == null)
            {
                FirstTransText.Text = string.IsNullOrWhiteSpace(errMsg) ? "OCR 识别失败" : $"OCR 错误：{errMsg}";
                StatusText.Text = "识别失败";
                return;
            }

            if (isDirectTranslated)
            {
                sourceText.Text = "（图片直译接口未返回原文）";
                FirstTransText.Text = recognized;
                StatusText.Text = $"图片直译完成 ({sw.ElapsedMilliseconds}ms)";
                return;
            }

            string cleaned = CleanOcrText(recognized, ocrLang);
            sourceText.Text = cleaned;

            if (string.IsNullOrWhiteSpace(cleaned))
            {
                FirstTransText.Text = "未识别到有效文字";
                StatusText.Text = $"识别为空 ({sw.ElapsedMilliseconds}ms)";
                return;
            }

            await RunTranslateAsync(cleaned, sw.ElapsedMilliseconds);
        }

        private async Task RunVisionLlmCoreAsync()
        {
            if (_img == null) return;

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            if (Common.appSettings.HttpProxy != "")
                CommonFunction.SetHttpProxiedClient(Common.appSettings.HttpProxy);

            var mgr = LlmProfileManager.Shared;
            string selectedProfile = ProfileCombo.SelectedItem as string ?? mgr.ActiveProfileName;
            LlmConfig cfg = mgr.Profiles.TryGetValue(selectedProfile, out var p) ? p : mgr.ActiveProfile;

            FirstTransLabel.Text = $"看图直译 · {selectedProfile} ({cfg.Model})";
            SecondTransBorder.Visibility = Visibility.Collapsed;

            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            {
                FirstTransText.Text = "大模型 API Key 未配置，请先在「设置 → 大模型 API 配置」填写 Key，或关闭顶部「看图直译」改用传统 OCR。";
                StatusText.Text = "未配置 API Key";
                return;
            }

            string srcTag = (SrcLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
            string dstTag = (DstLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "zh";
            string dstName = FormatLlmLang(dstTag);
            string srcHint = srcTag == "auto" ? "" : $" (source language is likely {FormatLlmLang(MapToTranslatorLang(srcTag))})";

            sourceText.Text = "";
            FirstTransText.Text = "正在识图并翻译…";
            StatusText.Text = $"正在请求视觉模型 ({cfg.Model})…";

            int imgW = _img.Width;
            int imgH = _img.Height;
            var (base64, mimeType) = ImageBackfillService.EncodeForVisionApi(_img);

            string sysPrompt =
                $"You are an accurate OCR and translation assistant. Extract all visible text from the image and translate it naturally into {dstName}. " +
                "Output STRICTLY in these three sections in order without extra commentary:\n" +
                "[原文]\n<extracted original text>\n" +
                "[译文]\n<translated text>\n" +
                "[区块]\n<JSON array of distinct text blocks for image localization: " +
                "[{\"box\":[ymin,xmin,ymax,xmax],\"src\":\"...\",\"dst\":\"...\",\"align\":\"left\"|\"center\"|\"right\",\"lines\":1}] " +
                "using 0..1000 normalized coordinates; keep \"dst\" free of artificial line breaks; use \"align\":\"left\" for left-aligned headings/paragraphs/labels and ONLY \"center\" for visibly centered buttons/badges/bubbles/titles>";
            string userPrompt = $"Transcribe the text in this image{srcHint}, translate it into {dstName}, and append [区块] localization JSON.";

            var service = LlmServiceFactory.Create(cfg);
            var options = new LlmCompletionOptions
            {
                MaxTokens = cfg.MaxTokens > 0 ? Math.Max(cfg.MaxTokens, 2048) : 4096,
                Temperature = cfg.Temperature,
                Model = cfg.Model,
                CancellationToken = ct,
                ImageBase64 = base64,
                ImageMimeType = mimeType,
                OnStreamText = partial =>
                {
                    if (ct.IsCancellationRequested) return;
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (!ct.IsCancellationRequested)
                            ApplyVisionOutput(partial, isStreaming: true, imgW, imgH);
                    }));
                }
            };

            var result = await service.CompleteTextAsync(userPrompt, sysPrompt, options, history: null);
            if (ct.IsCancellationRequested) return;

            if (result.IsUsable)
            {
                ApplyVisionOutput(result.Text, isStreaming: false, imgW, imgH);
                string tokenPart = result.OutputTokens > 0 ? $" | {result.InputTokens}+{result.OutputTokens} tokens" : "";
                string blockPart = _cachedBackfillByMode.TryGetValue(BackfillMode.VlmMulti, out var bList) && bList.Count > 0
                    ? $" | 已预定位 {bList.Count} 处"
                    : "";
                StatusText.Text = $"看图直译完成 {result.ElapsedMs}ms{tokenPart}{blockPart}";
            }
            else if (!result.IsCanceled)
            {
                FirstTransText.Text = $"看图直译失败：{result.Text}";
                StatusText.Text = "请求失败";
            }
        }

        private void ApplyVisionOutput(string raw, bool isStreaming, int imgW, int imgH)
        {
            var (src, dst, blocksRaw) = ParseVisionSections(raw);
            if (dst != null)
            {
                if (!string.IsNullOrEmpty(src))
                    sourceText.Text = src;
                FirstTransText.Text = dst;
            }
            else if (src != null)
            {
                sourceText.Text = src;
                if (isStreaming)
                    FirstTransText.Text = "正在翻译…";
                else
                    FirstTransText.Text = raw;
            }
            else if (!isStreaming)
            {
                FirstTransText.Text = raw;
            }

            if (!isStreaming && !string.IsNullOrWhiteSpace(blocksRaw))
            {
                var parsed = ImageBackfillService.ParseVlmBoxJson(blocksRaw!, imgW, imgH);
                if (parsed.Count > 0)
                    _cachedBackfillByMode[BackfillMode.VlmMulti] = parsed;
            }
        }

        private static (string? Src, string? Dst, string? BlocksRaw) ParseVisionSections(string text)
        {
            string cleaned = text
                .Replace("**[原文]**", "[原文]")
                .Replace("**[译文]**", "[译文]")
                .Replace("**[区块]**", "[区块]");
            int idxSrc = cleaned.IndexOf("[原文]", StringComparison.Ordinal);
            int idxDst = cleaned.IndexOf("[译文]", StringComparison.Ordinal);
            int idxBlk = cleaned.IndexOf("[区块]", StringComparison.Ordinal);

            string? blocksRaw = idxBlk >= 0 ? cleaned.Substring(idxBlk + 4).Trim().TrimStart(':', '：').Trim() : null;
            int dstEnd = idxBlk >= 0 ? idxBlk : cleaned.Length;

            if (idxSrc >= 0 && idxDst > idxSrc)
            {
                string src = cleaned.Substring(idxSrc + 4, idxDst - (idxSrc + 4)).Trim().TrimStart(':', '：').Trim();
                string dst = dstEnd > idxDst + 4
                    ? cleaned.Substring(idxDst + 4, dstEnd - (idxDst + 4)).Trim().TrimStart(':', '：').Trim()
                    : "";
                return (src, dst, blocksRaw);
            }
            if (idxDst >= 0)
            {
                string dst = dstEnd > idxDst + 4
                    ? cleaned.Substring(idxDst + 4, dstEnd - (idxDst + 4)).Trim().TrimStart(':', '：').Trim()
                    : "";
                return (null, dst, blocksRaw);
            }
            if (idxSrc >= 0)
            {
                int srcEnd = idxBlk >= 0 ? idxBlk : cleaned.Length;
                string src = srcEnd > idxSrc + 4
                    ? cleaned.Substring(idxSrc + 4, srcEnd - (idxSrc + 4)).Trim().TrimStart(':', '：').Trim()
                    : "";
                return (src, null, blocksRaw);
            }
            return (null, null, blocksRaw);
        }

        private static async Task<(string? Text, bool IsDirectTranslated, string Error, List<OcrTextBlock>? Blocks, string? EngineSource)> ExecuteOcrAsync(Bitmap img, string ocrLang)
        {
            string source = Common.appSettings.OCRsource;
            if (source == "BaiduOCR" && (string.IsNullOrWhiteSpace(Common.appSettings.BDOCR_APIKEY) || string.IsNullOrWhiteSpace(Common.appSettings.BDOCR_SecretKey)))
                return (null, false, "当前 OCR 引擎为 BaiduOCR，但尚未配置 API Key / SecretKey。请到「设置 → OCR设置 → 百度智能云OCR」填写，或在「快捷键与 OCR 通用」切换为免 Key 的 WindowsOCR。", null, null);
            if (source == "BaiduFanyiOCR" && (string.IsNullOrWhiteSpace(Common.appSettings.BDappID) || string.IsNullOrWhiteSpace(Common.appSettings.BDsecretKey)))
                return (null, false, "当前 OCR 引擎为 BaiduFanyiOCR，但尚未配置 AppID / 密钥。请到设置页填写，或改用免 Key 的 WindowsOCR。", null, null);
            if (source == "TencentOCR" && (string.IsNullOrWhiteSpace(Common.appSettings.TXOSecretId) || string.IsNullOrWhiteSpace(Common.appSettings.TXOSecretKey)))
                return (null, false, "当前 OCR 引擎为 TencentOCR，但尚未配置 SecretId / SecretKey。请到设置页填写，或改用免 Key 的 WindowsOCR。", null, null);

            if (source == "RapidOCR")
            {
                var rocr = new RapidOnnxOCR();
                rocr.SetOCRSourceLang(ocrLang);
                if (!rocr.OCR_Init("", ""))
                    return (null, false, rocr.GetLastError(), null, null);

                var rawLines = await rocr.RecognizeWithBoundsAsync(img);
                if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(rocr.GetLastError()))
                    return (null, false, rocr.GetLastError(), null, null);

                var merged = ImageBackfillService.PrepareOcrBlocks(img, rawLines, mergeLines: true);
                string text = QuickOcrService.FormatBlocksAsText(rawLines);
                return (text, false, rocr.GetLastError() ?? "", merged, "RapidOCR");
            }

            if (source == "WindowsOCR")
            {
                var wocr = new WindowsOCR();
                wocr.SetOCRSourceLang(ocrLang);
                if (!wocr.OCR_Init("", ""))
                    return (null, false, wocr.GetLastError(), null, null);

                var rawLines = await wocr.RecognizeWithBoundsAsync(img);
                if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(wocr.GetLastError()))
                    return (null, false, wocr.GetLastError(), null, null);

                var merged = ImageBackfillService.PrepareOcrBlocks(img, rawLines, mergeLines: true);
                string text = string.Join("\n", rawLines.Select(l => l.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                return (text, false, wocr.GetLastError() ?? "", merged, "WindowsOCR");
            }

            if (source == "TesseractOCR")
            {
                var tocr = new TesseractOCR();
                tocr.SetOCRSourceLang(ocrLang);
                if (!tocr.OCR_Init("", ""))
                    return (null, false, tocr.GetLastError(), null, null);

                var rawLines = await tocr.RecognizeWithBoundsAsync(img);
                if (rawLines.Count == 0 && !string.IsNullOrWhiteSpace(tocr.GetLastError()))
                    return (null, false, tocr.GetLastError(), null, null);

                string text = string.Join("\n", rawLines.Select(l => l.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                return (text, false, tocr.GetLastError() ?? "", rawLines, "TesseractOCR");
            }

            OCREngine? ocr = OCRCommon.OCRAuto(source);
            if (ocr == null)
                return (null, false, $"不支持的 OCR 源: {source}", null, null);

            ocr.SetOCRSourceLang(ocrLang);

            bool initOk = source switch
            {
                "TesseractCli" => ocr.OCR_Init(Common.appSettings.TesseractCli_Path, Common.appSettings.TesseractCli_Args),
                "BaiduOCR" => ocr.OCR_Init(Common.appSettings.BDOCR_APIKEY, Common.appSettings.BDOCR_SecretKey),
                "BaiduFanyiOCR" => ocr.OCR_Init(Common.appSettings.BDappID, Common.appSettings.BDsecretKey),
                "TencentOCR" => ocr.OCR_Init(Common.appSettings.TXOSecretId, Common.appSettings.TXOSecretKey),
                _ => false
            };

            if (!initOk)
                return (null, false, ocr.GetLastError(), null, null);

            string? res = source == "TencentOCR"
                ? await ocr.OCRProcessAsync(new Bitmap(img))
                : await ocr.OCRProcessAsync(img);

            bool directTrans = source == "BaiduFanyiOCR" || source == "TencentOCR";
            return (res, directTrans, ocr.GetLastError(), null, null);
        }

        private static string CleanOcrText(string text, string ocrLang)
        {
            if (Common.appSettings.EachRowTrans) return text.Trim();

            return ocrLang == "eng"
                ? text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Trim()
                : text.Replace("\r", "").Replace("\n", "").Trim();
        }

        private async Task RunTranslateAsync(string text, long ocrMs = 0)
        {
            _cachedBackfillByMode.Clear();
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            if (Common.appSettings.HttpProxy != "")
                CommonFunction.SetHttpProxiedClient(Common.appSettings.HttpProxy);

            string srcLang = MapToTranslatorLang((SrcLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString());
            string dstLang = (DstLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "zh";

            string firstTransName = Common.appSettings.FirstTranslator;
            string secondTransName = Common.appSettings.SecondTranslator;

            // 办公轻量浮窗：若第一翻译源是大模型，或者没有第一翻译源，优先使用大模型流式输出
            bool useLlmFirst = firstTransName == nameof(LlmTranslator) || string.IsNullOrWhiteSpace(firstTransName) || firstTransName == "NoTranslator";
            bool hasSecond = !string.IsNullOrWhiteSpace(secondTransName) && secondTransName != "NoTranslator";
            SecondTransBorder.Visibility = hasSecond ? Visibility.Visible : Visibility.Collapsed;

            StatusText.Text = ocrMs > 0 ? $"识别 {ocrMs}ms | 正在翻译…" : "正在翻译…";

            Task firstTask = useLlmFirst
                ? RunStreamingLlmAsync(text, srcLang, dstLang, ocrMs, ct)
                : RunClassicTranslatorAsync(firstTransName, text, dstLang, srcLang, FirstTransLabel, FirstTransText, ocrMs, ct);

            Task secondTask = hasSecond
                ? RunSecondTranslatorAsync(secondTransName, text, dstLang, srcLang, ct)
                : Task.CompletedTask;

            await Task.WhenAll(firstTask, secondTask);
        }

        private async Task RunStreamingLlmAsync(string text, string srcLang, string dstLang, long ocrMs, CancellationToken ct)
        {
            var mgr = LlmProfileManager.Shared;
            string selectedProfile = ProfileCombo.SelectedItem as string ?? mgr.ActiveProfileName;
            LlmConfig cfg = mgr.Profiles.TryGetValue(selectedProfile, out var p) ? p : mgr.ActiveProfile;

            FirstTransLabel.Text = $"译文 · {selectedProfile} ({cfg.Model})";

            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            {
                FirstTransText.Text = "大模型 API Key 未配置，请先在「设置 → 大模型翻译(通用)」中填写。";
                StatusText.Text = "未配置 API Key";
                return;
            }

            FirstTransText.Text = "";
            var service = LlmServiceFactory.Create(cfg);
            string sysTemplate = string.IsNullOrWhiteSpace(cfg.SystemPrompt)
                ? LlmConfig.DefaultTranslationSystemPrompt
                : cfg.SystemPrompt;
            string sysPrompt = sysTemplate
                .Replace("{srcLang}", FormatLlmLang(srcLang))
                .Replace("{dstLang}", FormatLlmLang(dstLang));

            var options = new LlmCompletionOptions
            {
                MaxTokens = cfg.MaxTokens > 0 ? cfg.MaxTokens : 2048,
                Temperature = cfg.Temperature,
                Model = cfg.Model,
                CancellationToken = ct,
                OnStreamText = partial =>
                {
                    if (ct.IsCancellationRequested) return;
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (!ct.IsCancellationRequested)
                            FirstTransText.Text = partial;
                    }));
                }
            };

            // 办公轻量浮窗明确传 history: null，与游戏模式的上下文记忆彻底隔离
            var result = await service.CompleteTextAsync(text, sysPrompt, options, history: null);
            if (ct.IsCancellationRequested) return;

            if (result.IsUsable)
            {
                FirstTransText.Text = result.Text;
                string ocrPart = ocrMs > 0 ? $"识别 {ocrMs}ms | " : "";
                string tokenPart = result.OutputTokens > 0 ? $" | {result.InputTokens}+{result.OutputTokens} tokens" : "";
                StatusText.Text = $"{ocrPart}翻译 {result.ElapsedMs}ms{tokenPart}";
            }
            else if (!result.IsCanceled)
            {
                FirstTransText.Text = $"翻译失败：{result.Text}";
                StatusText.Text = "翻译失败";
            }
        }

        private async Task RunClassicTranslatorAsync(
            string transName, string text, string dstLang, string srcLang,
            TextBlock label, TextBox output, long ocrMs, CancellationToken ct)
        {
            label.Text = $"译文 · {transName}";
            output.Text = "正在翻译…";

            var sw = Stopwatch.StartNew();
            ITranslator? translator = TranslateWindow.TranslatorAuto(transName);
            if (translator == null)
            {
                output.Text = $"未配置翻译源：{transName}";
                StatusText.Text = "翻译源未配置";
                return;
            }

            string? res = await translator.TranslateAsync(text, dstLang, srcLang);
            if (ct.IsCancellationRequested) return;

            if (res != null)
            {
                output.Text = res;
                string ocrPart = ocrMs > 0 ? $"识别 {ocrMs}ms | " : "";
                StatusText.Text = $"{ocrPart}翻译 {sw.ElapsedMilliseconds}ms";
            }
            else
            {
                output.Text = $"翻译失败：{translator.GetLastError()}";
                StatusText.Text = "翻译失败";
            }
        }

        private async Task RunSecondTranslatorAsync(string transName, string text, string dstLang, string srcLang, CancellationToken ct)
        {
            SecondTransLabel.Text = $"第二翻译源 · {transName}";
            SecondTransText.Text = "正在翻译…";

            if (transName == nameof(LlmTranslator))
            {
                var trans = new LlmTranslator();
                trans.TranslatorInit();
                string? res = await trans.TranslateAsync(text, dstLang, srcLang);
                if (!ct.IsCancellationRequested)
                    SecondTransText.Text = res ?? $"失败：{trans.GetLastError()}";
                return;
            }

            ITranslator? translator = TranslateWindow.TranslatorAuto(transName);
            if (translator == null)
            {
                SecondTransText.Text = "未配置";
                return;
            }
            string? r = await translator.TranslateAsync(text, dstLang, srcLang);
            if (!ct.IsCancellationRequested)
                SecondTransText.Text = r ?? $"失败：{translator.GetLastError()}";
        }

        private static string MapToTranslatorLang(string? ocrLang) => (ocrLang ?? "").ToLowerInvariant() switch
        {
            "eng" => "en",
            "jpn" => "jp",
            "chi_sim" or "chi_tra" => "zh",
            "kor" => "kr",
            _ => string.IsNullOrWhiteSpace(ocrLang) ? "jp" : ocrLang!
        };

        private static string FormatLlmLang(string code) => code.ToLowerInvariant() switch
        {
            "jp" or "ja" or "jpn" => "Japanese",
            "zh" or "zh-cn" => "Simplified Chinese",
            "en" or "eng" => "English",
            "kr" or "ko" => "Korean",
            _ => code
        };

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                try { DragMove(); } catch { }
            }
        }

        private void BackfillModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (BackfillModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                Common.appSettings.DesktopBackfillMode = tag;
        }

        private async void BackfillPinBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_img == null) return;

            string modeTag = (BackfillModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? Common.appSettings.DesktopBackfillMode;
            var mode = ImageBackfillService.ParseMode(modeTag);

            BackfillPinBtn.IsEnabled = false;
            StatusText.Text = mode == BackfillMode.Single ? "正在渲染单区回填图…" : "正在准备极速回填…";

            try
            {
                // 若正在看图直译流式输出末尾 [区块]，等待其收尾即可复用坐标，无需重复发起图像 API 请求
                if (mode == BackfillMode.VlmMulti && _visionTask != null && !_visionTask.IsCompleted)
                {
                    StatusText.Text = "正在同步完成区块定位…";
                    try { await _visionTask; } catch { }
                    if (_img == null || _isClosing) return;
                }

                var originalClone = new Bitmap(_img);
                BackfillResult res;

                if (mode != BackfillMode.Single &&
                    _cachedBackfillByMode.TryGetValue(mode, out var cachedBlocks) &&
                    cachedBlocks.Count > 0)
                {
                    var rendered = ImageBackfillService.RenderBlocks(originalClone, cachedBlocks);
                    res = new BackfillResult
                    {
                        Ok = true,
                        RenderedBitmap = rendered,
                        Blocks = cachedBlocks,
                        Message = $"复用缓存秒级回填 {cachedBlocks.Count} 处文本"
                    };
                }
                else
                {
                    var mgr = LlmProfileManager.Shared;
                    string selectedProfile = ProfileCombo.SelectedItem as string ?? mgr.ActiveProfileName;
                    LlmConfig cfg = mgr.Profiles.TryGetValue(selectedProfile, out var p) ? p : mgr.ActiveProfile;

                    string srcTag = (SrcLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
                    string dstTag = (DstLangCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "zh";

                    res = await ImageBackfillService.ExecuteWithCacheAsync(
                        originalClone,
                        mode,
                        srcTag,
                        dstTag,
                        cfg,
                        FirstTransText.Text,
                        _cachedOcrBlocks,
                        _cachedOcrEngine);

                    if (res.Ok && res.Blocks.Count > 0 && mode != BackfillMode.Single)
                        _cachedBackfillByMode[mode] = res.Blocks;
                }

                if (res.Ok && res.RenderedBitmap != null)
                {
                    int leftPx, topPx;
                    if (_sourcePhysBounds.HasValue)
                    {
                        leftPx = _sourcePhysBounds.Value.Left;
                        topPx = _sourcePhysBounds.Value.Top;
                    }
                    else
                    {
                        Windows.Win32.PInvoke.GetCursorPos(out System.Drawing.Point cur);
                        leftPx = cur.X + 16;
                        topPx = cur.Y + 16;
                    }

                    var pin = PinWindow.FromBackfillResult(
                        originalClone,
                        res.RenderedBitmap,
                        leftPx,
                        topPx,
                        originalClone.Width,
                        originalClone.Height);
                    pin.Show();
                    StatusText.Text = res.Message;
                }
                else
                {
                    originalClone.Dispose();
                    StatusText.Text = res.Message;
                    HandyControl.Controls.Growl.WarningGlobal(res.Message);
                }
            }
            finally
            {
                BackfillPinBtn.IsEnabled = true;
            }
        }

        private async void VisionToggle_Click(object sender, RoutedEventArgs e)
        {
            Common.appSettings.UseVisionLlm = VisionToggle.IsChecked == true;
            MainWindow.Instance?.RefreshWorkbenchStatus();
            if (_img != null)
                await RunOcrAndTranslateAsync();
        }

        private async void LangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (sender == SrcLangCombo && SrcLangCombo.SelectedItem is ComboBoxItem srcItem && srcItem.Tag is string srcTag)
            {
                if (srcTag != "auto")
                    Common.appSettings.GlobalOCRLang = srcTag;
                if (_img != null)
                {
                    await RunOcrAndTranslateAsync();
                    return;
                }
            }
            else if (_img != null && VisionToggle.IsChecked == true)
            {
                await RunOcrAndTranslateAsync();
                return;
            }

            if (!string.IsNullOrWhiteSpace(sourceText.Text))
                await RunTranslateAsync(sourceText.Text.Trim());
        }

        private async void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (ProfileCombo.SelectedItem is string name)
            {
                Common.appSettings.OfficeLlmProfile = name;
                MainWindow.Instance?.RefreshWorkbenchStatus();
                if (_img != null && VisionToggle.IsChecked == true)
                {
                    await RunOcrAndTranslateAsync();
                    return;
                }
                if (!string.IsNullOrWhiteSpace(sourceText.Text))
                    await RunTranslateAsync(sourceText.Text.Trim());
            }
        }

        private async void RetranslateBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(sourceText.Text))
                await RunTranslateAsync(sourceText.Text.Trim());
        }

        private void CopyTransBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(FirstTransText.Text))
                {
                    Clipboard.SetText(FirstTransText.Text);
                    StatusText.Text = "已复制译文";
                }
            }
            catch { }
        }

        private void CopySrcBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(sourceText.Text))
                {
                    Clipboard.SetText(sourceText.Text);
                    StatusText.Text = "已复制原文";
                }
            }
            catch { }
        }

        private void ToggleSrcBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sourceText.Visibility == Visibility.Visible)
            {
                sourceText.Visibility = Visibility.Collapsed;
                ToggleSrcBtn.Content = "展开";
            }
            else
            {
                sourceText.Visibility = Visibility.Visible;
                ToggleSrcBtn.Content = "收起";
            }
        }

        private void PinToggle_Click(object sender, RoutedEventArgs e)
        {
            _isPinned = PinToggle.IsChecked == true;
            PinToggle.Content = _isPinned ? "已钉住" : "钉住";
        }

        private void SafeClose()
        {
            if (_isClosing) return;
            _isClosing = true;
            Close();
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e) => SafeClose();

        private void Window_Deactivated(object sender, EventArgs e)
        {
            if (!_isClosing && !_isPinned && !SrcLangCombo.IsDropDownOpen && !DstLangCombo.IsDropDownOpen && !ProfileCombo.IsDropDownOpen)
                SafeClose();
        }

        private async void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SafeClose();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                if (!string.IsNullOrWhiteSpace(sourceText.Text))
                    await RunTranslateAsync(sourceText.Text.Trim());
                e.Handled = true;
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _isClosing = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _img?.Dispose();
            _img = null;
        }
    }
}
