using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using TranslatorLibrary;
using OCRLibrary;
using System.ComponentModel;
using Windows.Win32;

namespace MisakaTranslator_WPF.ComicTranslator
{
    /// <summary>
    /// ComicTransMainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class ComicTransMainWindow : Window
    {
        BindingList<ComicTransData> lstData = new BindingList<ComicTransData>();


        List<string> ComicImgList;//图片数组
        string DicPath;//文件夹路径
        int CurrentPos;//当前指针

        //———— A 档阅读体验改造（2026-09-11）————
        //预加载缓存：绝对路径 → 解码好的帧。固定容量，翻页时淘汰离当前页最远的
        private const int PreloadRadius = 2;
        private readonly Dictionary<string, BitmapSource> preloadCache = new Dictionary<string, BitmapSource>();

        //阅读位置记忆：文件夹路径 → (页码, 是否真实大小)。JSON 持久化到 settings 目录
        private class ReadingProgress {
            public int Pos { get; set; }
            public bool RealSize { get; set; }
        }
        private static readonly string ProgressFile =
            Environment.CurrentDirectory + "\\settings\\comic_reading_progress.json";

        private bool realSizeMode = true; //当前显示模式（与 RealsizeTBtn 同步）

        // 漫画回填缓存（当前页原图与译后图）
        private readonly Dictionary<int, Bitmap> _backfilledBitmaps = new Dictionary<int, Bitmap>();
        private readonly Dictionary<int, BitmapSource> _backfilledSources = new Dictionary<int, BitmapSource>();
        private bool _showingBackfill = true;

        private ITranslator _translator1; //第一翻译源
        private ITranslator _translator2; //第二翻译源

        private OCREngine ocr;//OCR对象

        string transRes1;
        string transRes2;

        public string DstLang;
        public string SrcLang;

        System.Windows.Point iniP;
        private ViewModel viewModel;
        System.Drawing.Rectangle selectRect;
        double scale;

        public ComicTransMainWindow()
        {
            InitializeComponent();

            TransResListView.ItemsSource = lstData;

            ComicImgList = new List<string>();
            CurrentPos = 0;

            if (Common.appSettings.HttpProxy != "")
            {
                CommonFunction.SetHttpProxiedClient(Common.appSettings.HttpProxy);
            }
            transRes1 = "";
            transRes2 = "";
            _translator1 = TranslateWindow.TranslatorAuto(Common.appSettings.FirstTranslator);
            _translator2 = TranslateWindow.TranslatorAuto(Common.appSettings.SecondTranslator);

            ocr = OCRCommon.OCRAuto(Common.appSettings.OCRsource);
            ocr.SetOCRSourceLang("jpn");
            if (Common.appSettings.OCRsource == "BaiduOCR")
            {
                if (ocr.OCR_Init(Common.appSettings.BDOCR_APIKEY, Common.appSettings.BDOCR_SecretKey) == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"百度智能云OCR {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }
            else if (Common.appSettings.OCRsource == "BaiduFanyiOCR")
            {
                if (ocr.OCR_Init(Common.appSettings.BDappID, Common.appSettings.BDsecretKey) == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"百度翻译OCR {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }
            else if (Common.appSettings.OCRsource == "TencentOCR")
            {
                if (ocr.OCR_Init(Common.appSettings.TXOSecretId, Common.appSettings.TXOSecretKey) == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"腾讯云图片翻译 {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }
            else if (Common.appSettings.OCRsource == "TesseractCli")
            {
                if (ocr.OCR_Init(Common.appSettings.TesseractCli_Path, Common.appSettings.TesseractCli_Args) == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"TesseractCli {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }
            else if (Common.appSettings.OCRsource == "TesseractOCR")
            {
                if (ocr.OCR_Init("", "") == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"TesseractOCR {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }
            else if (Common.appSettings.OCRsource == "WindowsOCR")
            {
                if (ocr.OCR_Init("", "") == false)
                {
                    HandyControl.Controls.Growl.ErrorGlobal($"Windows OCR {Application.Current.Resources["APITest_Error_Hint"]}\n{ocr.GetLastError()}");
                }
            }


            scale = Common.GetScale();
            DrawingAttributes drawingAttributes = new DrawingAttributes
            {
                Color = Colors.Red,
                Width = 2,
                Height = 2,
                StylusTip = StylusTip.Rectangle,
                //FitToCurve = true,
                IsHighlighter = false,
                IgnorePressure = true,
            };
            inkCanvasMeasure.DefaultDrawingAttributes = drawingAttributes;

            viewModel = new ViewModel
            {
                MeaInfo = "",
                InkStrokes = new StrokeCollection(),
            };

            DataContext = viewModel;
        }

        private async void InkCanvasMeasure_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                iniP = e.GetPosition(inkCanvasMeasure);
            }
            else if (e.ChangedButton == MouseButton.Right)
            {
                // 当从右下往左上选择时，宽高会为负，导致出现OutOfMemoryException。因为Width为负，X+Width实际上是减少X
                if(selectRect.Width < 0)
                {
                    selectRect.Location = new System.Drawing.Point(selectRect.X + selectRect.Width, selectRect.Y);
                    selectRect.Size = new System.Drawing.Size(-selectRect.Width, selectRect.Height);
                }
                if(selectRect.Height < 0)
                {
                    selectRect.Location = new System.Drawing.Point(selectRect.X, selectRect.Y + selectRect.Height);
                    selectRect.Size = new System.Drawing.Size(selectRect.Width, -selectRect.Height);
                }

                Bitmap bmpImage = new Bitmap(DicPath + "\\" + ComicImgList[CurrentPos]);
                Bitmap bmp = bmpImage.Clone(selectRect, bmpImage.PixelFormat);
                bmpImage.Dispose();

                ImageProcWindow ipw = new ImageProcWindow(bmp);
                ipw.ShowDialog();
                bmp.Dispose();

                if (File.Exists(Environment.CurrentDirectory + "\\comicTemp.png"))
                {
                    Bitmap bm = new Bitmap(Environment.CurrentDirectory + "\\comicTemp.png");
                    bm = ImageProcFunc.ColorToGrayscale(bm);
                    if (!(Common.appSettings.OCRsource == "BaiduFanyiOCR" || Common.appSettings.OCRsource == "TencentOCR"))
                        sourceTextBox.Text = (await ocr.OCRProcessAsync(bm))?.Replace("\f", "");
                    else
                        transTextBox.Text = await ocr.OCRProcessAsync(bm);
                    bm.Dispose();
                }
                else {
                    sourceTextBox.Text = "OCR error";
                }
                e.Handled = true;
            }
        }





        private void InkCanvasMeasure_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                // Draw square
                System.Windows.Point endP = e.GetPosition(inkCanvasMeasure);
                System.Windows.Point[] pointList = new System.Windows.Point[]
                    {
                        new System.Windows.Point(iniP.X, iniP.Y),
                        new System.Windows.Point(iniP.X, endP.Y),
                        new System.Windows.Point(endP.X, endP.Y),
                        new System.Windows.Point(endP.X, iniP.Y),
                        new System.Windows.Point(iniP.X, iniP.Y),
                    };
                StylusPointCollection point = new StylusPointCollection(pointList);
                Stroke stroke = new Stroke(point)
                {
                    DrawingAttributes = inkCanvasMeasure.DefaultDrawingAttributes.Clone()
                };

                viewModel.InkStrokes.Clear();
                viewModel.InkStrokes.Add(stroke);

                selectRect = new System.Drawing.Rectangle((int)iniP.X, (int)iniP.Y, (int)endP.X - (int)iniP.X, (int)endP.Y - (int)iniP.Y);
                //selectRect = new Rect(new System.Windows.Point(iniP.X * scale, iniP.Y * scale), new System.Windows.Point(endP.X * scale, endP.Y * scale));
            }
        }

        /// <summary>
        /// 翻页统一入口（2026-09-11 A档）：UI按钮 / 键盘 / 位置恢复 全走这里。
        /// delta: +1 下一页, -1 上一页。右开本（Rtl）模式下左右键语义互换，
        /// 但按钮与空格语义不变（按钮文字就是"上一页/下一页"）。
        /// </summary>
        private async void GoToPage(int delta) {
            if (ComicImgList == null || ComicImgList.Count == 0)
                return;

            int next = CurrentPos + delta;
            if (next < 0) {
                HandyControl.Controls.Growl.InfoGlobal(Application.Current.Resources["ComicTransMainWindow_Hint_FirstofAll"].ToString());
                return;
            }
            if (next > ComicImgList.Count - 1) {
                HandyControl.Controls.Growl.InfoGlobal(Application.Current.Resources["ComicTransMainWindow_Hint_LastofAll"].ToString());
                return;
            }

            CurrentPos = next;
            await ShowPictrueAsync(GetImgFullPath(CurrentPos));
            UpdatePageIndicator();
            SaveReadingProgress();
            PreloadAround(CurrentPos);
        }

        private string GetImgFullPath(int idx) {
            return DicPath + "\\" + ComicImgList[idx];
        }

        private void UpdatePageIndicator() {
            if (ComicImgList == null || ComicImgList.Count == 0) {
                PageIndicatorText.Text = "- / -";
                return;
            }
            PageIndicatorText.Text = (CurrentPos + 1) + " / " + ComicImgList.Count;
        }

        /// <summary>
        /// 键盘翻页：PreviewKeyDown 在隧道阶段处理，保证 TextBox 获得焦点时
        /// 依然能翻页（原左右选字场景由方向键承担，但漫画阅读时翻页优先级更高；
        /// 若 OCR 框内正在编辑且按下的不是翻页键，不拦截）。
        /// </summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) {
            if (ComicImgList == null || ComicImgList.Count == 0)
                return;

            bool rtl = RtlModeCheckBox.IsChecked == true;
            switch (e.Key) {
                case Key.Left:
                    //右开本：左键 = 下一页
                    GoToPage(rtl ? 1 : -1);
                    e.Handled = true;
                    break;
                case Key.Right:
                    //右开本：右键 = 上一页
                    GoToPage(rtl ? -1 : 1);
                    e.Handled = true;
                    break;
                case Key.PageDown:
                case Key.Space:
                    GoToPage(1);
                    e.Handled = true;
                    break;
                case Key.PageUp:
                case Key.Back:
                    GoToPage(-1);
                    e.Handled = true;
                    break;
                case Key.Home:
                    JumpToPage(0);
                    e.Handled = true;
                    break;
                case Key.End:
                    JumpToPage(ComicImgList.Count - 1);
                    e.Handled = true;
                    break;
            }
        }

        /// <summary>
        /// 跳转到指定页（键盘 Home/End 与位置恢复用）
        /// </summary>
        private async void JumpToPage(int idx) {
            if (idx < 0 || idx > ComicImgList.Count - 1)
                return;
            CurrentPos = idx;
            await ShowPictrueAsync(GetImgFullPath(CurrentPos));
            UpdatePageIndicator();
            SaveReadingProgress();
            PreloadAround(CurrentPos);
        }

        /// <summary>
        /// 预加载当前页 ±PreloadRadius 范围内的帧（UI 线程异步解码）。
        /// 超出窗口的旧缓存淘汰，防止长漫画内存无限增长。
        /// </summary>
        private void PreloadAround(int center) {
            int lo = Math.Max(0, center - PreloadRadius);
            int hi = Math.Min(ComicImgList.Count - 1, center + PreloadRadius);

            //淘汰窗口外的缓存
            var stale = new List<string>();
            foreach (var kv in preloadCache) {
                bool inWindow = false;
                for (int i = lo; i <= hi; i++) {
                    if (kv.Key == GetImgFullPath(i)) { inWindow = true; break; }
                }
                if (!inWindow)
                    stale.Add(kv.Key);
            }
            foreach (var key in stale)
                preloadCache.Remove(key);

            //补齐窗口内缺失的
            for (int i = lo; i <= hi; i++) {
                string path = GetImgFullPath(i);
                if (!preloadCache.ContainsKey(path)) {
                    preloadCache[path] = DecodeFrame(path);
                }
            }
        }

        /// <summary>
        /// 解码单张图为 BitmapSource（冻结以支持跨线程显示，DecodePixelWidth 限内存）。
        /// 失败返回 null，由调用方兜底报错。
        /// </summary>
        private BitmapSource DecodeFrame(string path) {
            try {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad; //立即读盘并释放文件句柄
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[ComicReader] 解码失败 " + path + " : " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 右开本模式切换（日漫：从右往左翻）
        /// </summary>
        private void RtlModeCheckBox_Click(object sender, RoutedEventArgs e) {
            bool on = RtlModeCheckBox.IsChecked == true;
            HandyControl.Controls.Growl.InfoGlobal(string.Format(
                Application.Current.Resources["ComicTransMainWindow_Hint_RtlMode"].ToString(), on ? "ON" : "OFF"));
        }

        /// <summary>
        /// Ctrl+滚轮缩放：滚动 ScrollViewer 内容尺寸。
        /// 简化实现：按 10% 步进调整 sourceComicImg 显示宽度（高度按比例），不破坏真实大小模式语义。
        /// </summary>
        private void ComicScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e) {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) {
                e.Handled = true;
                double factor = e.Delta > 0 ? 1.1 : 1 / 1.1;
                double newW = sourceComicImg.Width * factor;
                if (newW < 200) newW = 200;
                if (newW > 8000) newW = 8000;

                double ratio = newW / sourceComicImg.Width;
                sourceComicImg.Width = newW;
                sourceComicImg.Height *= ratio;
                realSizeMode = false; //手动缩放后脱离真实大小语义
                RealsizeTBtn.IsChecked = false;
                FitWinTBtn.IsChecked = false;
            }
        }

        /// <summary>
        /// 保存阅读位置（静默失败——这只是个体验优化，不能打扰退出流程）
        /// </summary>
        private void SaveReadingProgress() {
            try {
                Dictionary<string, ReadingProgress> map = LoadProgressMap();
                map[DicPath] = new ReadingProgress { Pos = CurrentPos, RealSize = RealsizeTBtn.IsChecked == true };
                string json = System.Text.Json.JsonSerializer.Serialize(map);
                File.WriteAllText(ProgressFile, json);
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[ComicReader] 保存阅读位置失败：" + ex.Message);
            }
        }

        private static Dictionary<string, ReadingProgress> LoadProgressMap() {
            try {
                if (File.Exists(ProgressFile)) {
                    string json = File.ReadAllText(ProgressFile);
                    return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ReadingProgress>>(json)
                           ?? new Dictionary<string, ReadingProgress>();
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[ComicReader] 读取阅读位置失败：" + ex.Message);
            }
            return new Dictionary<string, ReadingProgress>();
        }

        /// <summary>
        /// 显示图片（异步解码版本）：优先命中预加载缓存；
        /// 实际尺寸信息同步给 InkCanvas 量测层。
        /// </summary>
        private async Task ShowPictrueAsync(string path) {
            string resolved = "";
            try {
                resolved = System.IO.Path.GetFullPath(path);
            }
            catch {
                resolved = path;
            }

            BitmapSource frame = null;
            //缓存键统一用原始路径（与 PreloadAround 一致），显示用 resolved
            if (!preloadCache.TryGetValue(path, out frame) && !preloadCache.TryGetValue(resolved, out frame)) {
                frame = await Task.Run(() => DecodeFrame(resolved));
                if (frame != null)
                    preloadCache[path] = frame;
            }

            if (frame == null) {
                HandyControl.Controls.Growl.Warning("Failed to open " + path);
                return;
            }

            sourceComicImg.Source = (_showingBackfill && _backfilledSources.TryGetValue(CurrentPos, out var bfSrc))
                ? bfSrc
                : frame;
            UpdateBackfillButtonsState();

            //异常隔离：个别损坏图片宽高读取失败不应中断翻页
            try {
                if (RealsizeTBtn.IsChecked == true) {
                    sourceComicImg.Width = frame.PixelWidth;
                    sourceComicImg.Height = frame.PixelHeight;
                }
                else if (FitWinTBtn.IsChecked == true) {
                    sourceComicImg.Width = this.Width * 0.7;
                    sourceComicImg.Height = this.Height;
                }
                //手动 Ctrl+滚轮缩放态：不覆盖用户尺寸
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[ComicReader] 尺寸同步失败：" + ex.Message);
            }

            viewModel.InkStrokes.Clear();
        }

        /// <summary>
        /// 同步包装（保留给需要"加载即返回"的老调用点）
        /// </summary>
        private void ShowPictrue(string path) {
            var _ = ShowPictrueAsync(path);
        }

        private void PreBtn_Click(object sender, RoutedEventArgs e)
        {
            GoToPage(-1);
        }

        private void NextBtn_Click(object sender, RoutedEventArgs e)
        {
            GoToPage(1);
        }

        private void InputJpnBtn_Click(object sender, RoutedEventArgs e)
        {
            Process.Start(Environment.CurrentDirectory + "\\lib\\BaiduJpnInput.exe");
            sourceTextBox.Focus();
        }

        private async void transBtn_Click(object sender, RoutedEventArgs e)
        {
            string sourceText = sourceTextBox.Text;

            if (_translator1 != null)
            {
                transRes1 = await _translator1.TranslateAsync(sourceText, DstLang, SrcLang);
            }
            else
            {
                transRes1 = "None";
            }

            if (_translator2 != null)
            {
                transRes2 = await _translator2.TranslateAsync(sourceText, DstLang, SrcLang);
            }
            else
            {
                transRes2 = "None";
            }

            transTextBox.Text = "翻译一：" + transRes1 + "\n翻译二：" + transRes2;

        }

        private void AddOcrRectBtn_Click(object sender, RoutedEventArgs e)
        {
            if (selectRect != null && sourceTextBox.Text != "" && transTextBox.Text != "") {
                lstData.Add(new ComicTransData()
                {
                    Pos = CurrentPos + "," + selectRect.Left + "," + selectRect.Top + "," + selectRect.Width + "," + selectRect.Height,
                    SourceText = sourceTextBox.Text,
                    TransText = transTextBox.Text
                });
            }
        }

        private void UpdateBackfillButtonsState()
        {
            bool hasBackfill = _backfilledSources.ContainsKey(CurrentPos);
            ComicToggleViewBtn.IsEnabled = hasBackfill;
            ComicExportImgBtn.IsEnabled = hasBackfill;
            if (hasBackfill)
                ComicToggleViewBtn.Content = _showingBackfill ? "看原图" : "看译图";
            else
                ComicToggleViewBtn.Content = "原图 / 译图";
        }

        private void ApplyBackfillResultForCurrentPage(Bitmap renderedBmp)
        {
            if (_backfilledBitmaps.TryGetValue(CurrentPos, out var old))
                old.Dispose();
            _backfilledBitmaps[CurrentPos] = renderedBmp;
            var src = PinWindow.ConvertToBitmapSource(renderedBmp);
            _backfilledSources[CurrentPos] = src;
            _showingBackfill = true;
            sourceComicImg.Source = src;
            UpdateBackfillButtonsState();
        }

        private void BackfillSingleBoxBtn_Click(object sender, RoutedEventArgs e)
        {
            if (ComicImgList == null || ComicImgList.Count == 0) return;
            string trans = transTextBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(trans))
            {
                HandyControl.Controls.Growl.Warning("请先翻译出右侧译文后再回填");
                return;
            }

            var normRect = NormalizeSelectRect();
            if (normRect.Width < 8 || normRect.Height < 8)
            {
                HandyControl.Controls.Growl.Warning("请先在左侧漫画图上框选气泡区域");
                return;
            }

            using var baseBmp = _backfilledBitmaps.TryGetValue(CurrentPos, out var existing)
                ? new Bitmap(existing)
                : new Bitmap(GetImgFullPath(CurrentPos));

            double sx = sourceComicImg.ActualWidth > 0 ? baseBmp.Width / sourceComicImg.ActualWidth : 1.0;
            double sy = sourceComicImg.ActualHeight > 0 ? baseBmp.Height / sourceComicImg.ActualHeight : 1.0;
            var pxRect = new System.Drawing.Rectangle(
                Math.Max(0, (int)Math.Round(normRect.X * sx)),
                Math.Max(0, (int)Math.Round(normRect.Y * sy)),
                Math.Max(8, (int)Math.Round(normRect.Width * sx)),
                Math.Max(8, (int)Math.Round(normRect.Height * sy)));
            pxRect.Intersect(new System.Drawing.Rectangle(0, 0, baseBmp.Width, baseBmp.Height));

            // 若框内是“翻译一：...\n翻译二：...”格式，优先取第一行译文
            string cleanTrans = trans;
            if (cleanTrans.StartsWith("翻译一："))
            {
                int nl = cleanTrans.IndexOf('\n');
                cleanTrans = (nl > 0 ? cleanTrans.Substring(4, nl - 4) : cleanTrans.Substring(4)).Trim();
            }

            var block = new OcrTextBlock { Bounds = pxRect, Text = sourceTextBox.Text, TranslatedText = cleanTrans };
            var rendered = ImageBackfillService.RenderBlocks(baseBmp, new[] { block });
            ApplyBackfillResultForCurrentPage(rendered);
            AddOcrRectBtn_Click(sender, e);
        }

        private System.Drawing.Rectangle NormalizeSelectRect()
        {
            int x = selectRect.Width < 0 ? selectRect.X + selectRect.Width : selectRect.X;
            int y = selectRect.Height < 0 ? selectRect.Y + selectRect.Height : selectRect.Y;
            int w = Math.Abs(selectRect.Width);
            int h = Math.Abs(selectRect.Height);
            return new System.Drawing.Rectangle(x, y, w, h);
        }

        private async void ComicFullBackfillBtn_Click(object sender, RoutedEventArgs e)
        {
            if (ComicImgList == null || ComicImgList.Count == 0) return;
            string modeTag = (ComicBackfillModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "VlmMulti";
            var mode = ImageBackfillService.ParseMode(modeTag);

            ComicFullBackfillBtn.IsEnabled = false;
            ComicFullBackfillBtn.Content = "回填中…";

            try
            {
                using var pageBmp = new Bitmap(GetImgFullPath(CurrentPos));
                var res = await ImageBackfillService.ExecuteAsync(
                    pageBmp,
                    mode,
                    string.IsNullOrWhiteSpace(SrcLang) ? "jp" : SrcLang,
                    string.IsNullOrWhiteSpace(DstLang) ? "zh" : DstLang);

                if (res.Ok && res.RenderedBitmap != null)
                {
                    ApplyBackfillResultForCurrentPage(res.RenderedBitmap);
                    foreach (var b in res.Blocks)
                    {
                        lstData.Add(new ComicTransData
                        {
                            Pos = $"{CurrentPos},{b.Bounds.Left},{b.Bounds.Top},{b.Bounds.Width},{b.Bounds.Height}",
                            SourceText = b.Text,
                            TransText = b.TranslatedText
                        });
                    }
                    HandyControl.Controls.Growl.Success(res.Message);
                }
                else
                {
                    HandyControl.Controls.Growl.Warning(res.Message);
                }
            }
            finally
            {
                ComicFullBackfillBtn.IsEnabled = true;
                ComicFullBackfillBtn.Content = "整页回填";
            }
        }

        private void ComicToggleViewBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!_backfilledSources.TryGetValue(CurrentPos, out var bfSrc)) return;
            _showingBackfill = !_showingBackfill;
            if (_showingBackfill)
            {
                sourceComicImg.Source = bfSrc;
            }
            else
            {
                string path = GetImgFullPath(CurrentPos);
                if (preloadCache.TryGetValue(path, out var orig))
                    sourceComicImg.Source = orig;
                else
                    sourceComicImg.Source = DecodeFrame(path);
            }
            UpdateBackfillButtonsState();
        }

        private void ComicExportImgBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!_backfilledBitmaps.TryGetValue(CurrentPos, out var bmp)) return;
            if (PinWindow.SaveBitmapWithDialog(bmp, $"ComicPage_{CurrentPos + 1}"))
                HandyControl.Controls.Growl.Success("译后漫画页已保存");
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            System.Windows.Forms.FolderBrowserDialog dialog = new System.Windows.Forms.FolderBrowserDialog();
            dialog.Description = Application.Current.Resources["ComicTransMainWindow_ChoosePathHint"].ToString();
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                if (string.IsNullOrEmpty(dialog.SelectedPath))
                {
                    HandyControl.Controls.Growl.ErrorGlobal(Application.Current.Resources["FilePath_Null_Hint"].ToString());
                    this.Close();
                }
                else
                {
                    //选择语言，该页面所用语言独立于Common
                    HandyControl.Controls.Dialog.Show(new UserControls.SelectTransLangDialog(this));

                    DicPath = dialog.SelectedPath;
                    DirectoryInfo TheFolder = new DirectoryInfo(DicPath);
                    foreach (FileInfo NextFile in TheFolder.GetFiles())
                        ComicImgList.Add(NextFile.Name);

                    ComicImgList.Sort(new FileNameSort());

                    //A档-3：恢复上次的阅读位置与显示模式（超出当前图片数则回 0）
                    var progressMap = LoadProgressMap();
                    if (progressMap.TryGetValue(DicPath, out ReadingProgress saved)) {
                        if (saved.Pos >= 0 && saved.Pos < ComicImgList.Count) {
                            CurrentPos = saved.Pos;
                            if (saved.RealSize) {
                                RealsizeTBtn.IsChecked = true;
                            }
                            else {
                                FitWinTBtn.IsChecked = true;
                            }
                        }
                    }

                    await ShowPictrueAsync(GetImgFullPath(CurrentPos));
                    UpdatePageIndicator();
                    PreloadAround(CurrentPos);
                }
            }
            else {
                this.Close();
            }
        }

        private void RealsizeTBtn_Click(object sender, RoutedEventArgs e)
        {
            //A档：从预加载缓存拿像素尺寸，不再重复读盘
            BitmapSource frame = sourceComicImg.Source as BitmapSource;
            if (frame == null) {
                frame = DecodeFrame(GetImgFullPath(CurrentPos));
            }
            if (frame == null) return;

            sourceComicImg.Width = frame.PixelWidth;
            sourceComicImg.Height = frame.PixelHeight;

            viewModel.InkStrokes.Clear();
            SaveReadingProgress();
        }

        private void FitWinTBtn_Click(object sender, RoutedEventArgs e)
        {
            sourceComicImg.Width = this.Width * 0.7;
            sourceComicImg.Height = this.Height;

            viewModel.InkStrokes.Clear();
            SaveReadingProgress();
        }

        private void RemoveBlankBtn_Click(object sender, RoutedEventArgs e)
        {
            sourceTextBox.Text = sourceTextBox.Text.Replace(" ","").Replace("\r", "").Replace("\n", "");
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            SaveReadingProgress(); //关闭前兜底保存阅读位置
            foreach (var bmp in _backfilledBitmaps.Values)
                bmp.Dispose();
            _backfilledBitmaps.Clear();
            _backfilledSources.Clear();
            if (lstData.Count != 0) {
                if (MessageBox.Show(Application.Current.Resources["ComicTransMainWindow_IsSaveRes"].ToString(), Application.Current.Resources["MessageBox_Ask"].ToString(), MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    System.Windows.Forms.SaveFileDialog saveImageDialog = new System.Windows.Forms.SaveFileDialog();
                    saveImageDialog.Filter = "Txt Files(*.txt)|*.txt";

                    if (saveImageDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        SaveResult(saveImageDialog.FileName);
                    }
                    else
                    {
                        MessageBox.Show("Save Error");
                        e.Cancel = true;
                    }
                }
            }
        }

        private void SaveResult(string filePath) {
            for (int i = 0;i < lstData.Count;i++) {

            }

            FileStream fs = new FileStream(filePath, FileMode.Create);
            StreamWriter sw = new StreamWriter(fs);

            for (int i = 0; i < lstData.Count; i++)
            {
                sw.WriteLine(lstData[i].Pos);
                sw.WriteLine(lstData[i].SourceText);
                sw.WriteLine(lstData[i].TransText);
                sw.WriteLine("====================");
            }
            sw.Flush();
            sw.Close();
            fs.Close();
        }
    }

    public class FileNameSort : IComparer<string>
    {
        //前后文件名进行比较。
        public int Compare(string name1, string name2)
        {
            if (null == name1 && null == name2)
            {
                return 0;
            }
            if (null == name1)
            {
                return -1;
            }
            if (null == name2)
            {
                return 1;
            }
            return PInvoke.StrCmpLogical(name1, name2);
        }
    }

    public class ComicTransData {
        /// <summary>
        /// 文字位置
        /// </summary>
        public string Pos { set; get; }

        /// <summary>
        /// 原文
        /// </summary>
        public string SourceText { set; get; }

        /// <summary>
        /// 译文
        /// </summary>
        public string TransText { set; get; }

    }
}
