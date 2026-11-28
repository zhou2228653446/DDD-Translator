using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.System;

namespace OCRLibrary
{
    public class WindowsOCR : OCREngine
    {
        public string srcLangCode = "ja";
        private OcrEngine rtOcr;

        public override async Task<string> OCRProcessAsync(Bitmap img)
        {
            if (img == null)
            {
                errorInfo = "输入图片为空";
                return null;
            }
            if (rtOcr == null && !OCR_Init("", ""))
            {
                return null;
            }
            try
            {
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                img.Save(stream.AsStream(), ImageFormat.Bmp);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var bitmap = await decoder.GetSoftwareBitmapAsync();
                var res = await rtOcr.RecognizeAsync(bitmap);
                errorInfo = null;
                return res.Text;
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
                return null;
            }

        }

        public async Task<List<OcrTextBlock>> RecognizeWithBoundsAsync(Bitmap img)
        {
            var blocks = new List<OcrTextBlock>();
            if (img == null)
            {
                errorInfo = "输入图片为空";
                return blocks;
            }
            if (rtOcr == null && !OCR_Init("", ""))
                return blocks;

            try
            {
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                img.Save(stream.AsStream(), ImageFormat.Bmp);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var bitmap = await decoder.GetSoftwareBitmapAsync();
                var res = await rtOcr.RecognizeAsync(bitmap);
                errorInfo = null;

                foreach (var line in res.Lines)
                {
                    if (line.Words.Count == 0) continue;

                    double minX = double.MaxValue, minY = double.MaxValue;
                    double maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var w in line.Words)
                    {
                        var r = w.BoundingRect;
                        if (r.X < minX) minX = r.X;
                        if (r.Y < minY) minY = r.Y;
                        if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                        if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;
                    }

                    int x = Math.Max(0, (int)Math.Floor(minX));
                    int y = Math.Max(0, (int)Math.Floor(minY));
                    int wPx = Math.Max(1, (int)Math.Ceiling(maxX - x));
                    int hPx = Math.Max(1, (int)Math.Ceiling(maxY - y));
                    string lineTxt = line.Text?.Trim() ?? string.Empty;

                    blocks.Add(new OcrTextBlock
                    {
                        Bounds = new Rectangle(x, y, wPx, hPx),
                        Text = lineTxt,
                        LineCount = 1,
                        SourceLineHeight = hPx,
                        IsVertical = hPx > wPx * 2.2 && lineTxt.Length >= 2
                    });
                }
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
            }
            return blocks;
        }

        public override bool OCR_Init(string param1 = "", string param2 = "")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(srcLangCode))
                    srcLangCode = "ja";

                Language lang = new(srcLangCode);
                rtOcr = OcrEngine.TryCreateFromLanguage(lang);
                if (rtOcr == null)
                {
                    // 前缀回退匹配（例如系统装了 en-GB / zh-Hans-CN / ja-JP）
                    string prefix = srcLangCode.Split('-')[0];
                    foreach (var avail in OcrEngine.AvailableRecognizerLanguages)
                    {
                        if (avail.LanguageTag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            rtOcr = OcrEngine.TryCreateFromLanguage(avail);
                            if (rtOcr != null) break;
                        }
                    }
                }
                if (rtOcr == null)
                {
                    errorInfo = $"系统未安装「{srcLangCode}」的 Windows OCR 语言包，请在 Windows 设置 → 语言 中安装，或切换其他 OCR 引擎。";
                    if (MessageBox.Show($"请在Windows语言设置中添加目标语言({srcLangCode})并等待OCR组件安装完成。{Environment.NewLine}Please add the target language in Windows Settings and wait for OCR component to be installed.", "Error", MessageBoxButton.OKCancel, MessageBoxImage.Error) == MessageBoxResult.OK)
                    {
                        _ = Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage-adddisplaylanguage"));
                    }
                    return false;
                }
                errorInfo = null;
                return true;
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
                return false;
            }
        }

        public override void SetOCRSourceLang(string lang)
        {
            srcLangCode = (lang ?? "").Trim().ToLowerInvariant() switch
            {
                "jpn" or "jp" or "ja" => "ja",
                "eng" or "en" => "en-US",
                "chi_sim" or "zh" or "zh-cn" => "zh-Hans-CN",
                "chi_tra" or "zh-tw" => "zh-Hant-TW",
                "kor" or "kr" or "ko" => "ko",
                _ => string.IsNullOrWhiteSpace(lang) ? "ja" : lang
            };
        }

        public IReadOnlyList<Language> GetSupportLang()
        {
            return OcrEngine.AvailableRecognizerLanguages;
        }

        public static IReadOnlyList<string> GetAvailableLanguageTags()
        {
            try
            {
                var list = new List<string>();
                foreach (var lang in OcrEngine.AvailableRecognizerLanguages)
                    list.Add(lang.LanguageTag);
                return list;
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public static void OpenLanguageSettings()
        {
            try
            {
                _ = Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage-adddisplaylanguage"));
            }
            catch { }
        }
    }
}
