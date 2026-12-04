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

        /// <summary>
        /// 静默本地识别（不弹系统设置弹窗），按优先级匹配系统已安装的 OCR 语言包并附带小图放大提升识别率
        /// </summary>
        public static async Task<(List<OcrTextBlock> Blocks, string UsedLangTag, string Error)> RecognizeSilentWithBoundsAsync(
            Bitmap img, string preferredLang)
        {
            var blocks = new List<OcrTextBlock>();
            if (img == null)
                return (blocks, "", "输入图片为空");

            try
            {
                var avail = OcrEngine.AvailableRecognizerLanguages;
                if (avail == null || avail.Count == 0)
                    return (blocks, "", "当前系统未安装任何 Windows OCR 语言包");

                var helper = new WindowsOCR();
                helper.SetOCRSourceLang(preferredLang);
                string prefTag = helper.srcLangCode;

                var candidates = new List<Language>();
                void TryAddPrefix(string prefix)
                {
                    if (string.IsNullOrWhiteSpace(prefix)) return;
                    foreach (var l in avail)
                    {
                        if ((string.Equals(l.LanguageTag, prefix, StringComparison.OrdinalIgnoreCase) ||
                             l.LanguageTag.StartsWith(prefix.Split('-')[0], StringComparison.OrdinalIgnoreCase)) &&
                            !candidates.Contains(l))
                        {
                            candidates.Add(l);
                        }
                    }
                }

                TryAddPrefix(prefTag);
                TryAddPrefix("zh-Hans");
                TryAddPrefix("en");
                TryAddPrefix("ja");
                foreach (var l in avail)
                {
                    if (!candidates.Contains(l))
                        candidates.Add(l);
                }

                float scale = (Math.Min(img.Width, img.Height) < 80 && Math.Max(img.Width, img.Height) < 600) ? 2f : 1f;
                Bitmap workBmp = img;
                if (scale > 1f)
                {
                    workBmp = new Bitmap((int)Math.Round(img.Width * scale), (int)Math.Round(img.Height * scale));
                    using var g = Graphics.FromImage(workBmp);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, 0, 0, workBmp.Width, workBmp.Height);
                }

                try
                {
                    using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    workBmp.Save(stream.AsStream(), ImageFormat.Bmp);
                    stream.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    using var softBmp = await decoder.GetSoftwareBitmapAsync();

                    // 先试首选语言；若无结果则尝试其余已装语言，取文本最多者
                    List<OcrTextBlock> bestBlocks = blocks;
                    string bestTag = "";
                    int bestChars = 0;

                    int maxTry = Math.Min(3, candidates.Count);
                    for (int i = 0; i < maxTry; i++)
                    {
                        var lang = candidates[i];
                        var eng = OcrEngine.TryCreateFromLanguage(lang);
                        if (eng == null) continue;
                        var res = await eng.RecognizeAsync(softBmp);
                        var curBlocks = new List<OcrTextBlock>();
                        int chars = 0;
                        foreach (var line in res.Lines)
                        {
                            if (line.Words.Count == 0) continue;
                            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                            foreach (var w in line.Words)
                            {
                                var r = w.BoundingRect;
                                if (r.X < minX) minX = r.X;
                                if (r.Y < minY) minY = r.Y;
                                if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                                if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;
                            }
                            string txt = line.Text?.Trim() ?? "";
                            if (txt.Length == 0) continue;
                            int x = Math.Max(0, (int)Math.Floor(minX / scale));
                            int y = Math.Max(0, (int)Math.Floor(minY / scale));
                            int wPx = Math.Max(2, (int)Math.Ceiling((maxX - minX) / scale));
                            int hPx = Math.Max(2, (int)Math.Ceiling((maxY - minY) / scale));

                            // 基于 OcrWord 精确边界构造字符水平分布
                            var wordSpans = new List<OcrCharSpan>(txt.Length);
                            double spanW = Math.Max(1.0, maxX - minX);
                            int cursor = 0;
                            float prevRightRel = 0f;
                            foreach (var word in line.Words)
                            {
                                string wTxt = word.Text ?? "";
                                if (wTxt.Length == 0) continue;
                                int idx = txt.IndexOf(wTxt, cursor, StringComparison.Ordinal);
                                if (idx < 0) continue;

                                float wLeft = (float)Math.Max(0.0, (word.BoundingRect.X - minX) / spanW);
                                float wRight = (float)Math.Min(1.0, (word.BoundingRect.X + word.BoundingRect.Width - minX) / spanW);
                                if (idx > cursor)
                                    wordSpans.AddRange(OcrTextBlock.BuildWeightedCharSpans(txt.Substring(cursor, idx - cursor), prevRightRel, wLeft));
                                wordSpans.AddRange(OcrTextBlock.BuildWeightedCharSpans(wTxt, wLeft, wRight));
                                prevRightRel = wRight;
                                cursor = idx + wTxt.Length;
                            }
                            if (cursor < txt.Length)
                                wordSpans.AddRange(OcrTextBlock.BuildWeightedCharSpans(txt.Substring(cursor), prevRightRel, 1f));

                            chars += txt.Length;
                            curBlocks.Add(new OcrTextBlock
                            {
                                Bounds = new Rectangle(x, y, wPx, hPx),
                                Text = txt,
                                LineCount = 1,
                                SourceLineHeight = hPx,
                                IsVertical = hPx > wPx * 2.2 && txt.Length >= 2,
                                CharSpans = wordSpans.Count == txt.Length ? wordSpans : null
                            });
                        }

                        if (chars > bestChars)
                        {
                            bestChars = chars;
                            bestBlocks = curBlocks;
                            bestTag = lang.LanguageTag;
                        }
                        if (i == 0 && chars >= 4)
                            break;
                    }

                    return (bestBlocks, bestTag, "");
                }
                finally
                {
                    if (!ReferenceEquals(workBmp, img))
                        workBmp.Dispose();
                }
            }
            catch (Exception ex)
            {
                return (blocks, "", ex.Message);
            }
        }
    }
}
