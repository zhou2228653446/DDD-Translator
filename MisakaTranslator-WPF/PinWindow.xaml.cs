#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace MisakaTranslator_WPF
{
    public partial class PinWindow : Window
    {
        private const double BorderMarginTotal = 12.0; // 左右/上下各 6px Margin（容纳阴影）

        private Bitmap? _bitmap;
        private BitmapSource? _bitmapSource;
        private Bitmap? _translatedBitmap;
        private BitmapSource? _translatedSource;
        private bool _showingTranslated;
        private string? _pinnedText;
        private double _baseWidthDip;
        private double _baseHeightDip;
        private double _zoom = 1.0;
        private double _cornerRadiusDip;
        private DateTime _lastLeftClickTime = DateTime.MinValue;
        private DispatcherTimer? _toastTimer;

        // 缩略图折叠状态
        private bool _isThumbnailMode;
        private double _preThumbZoom = 1.0;

        // 协同多选移动与背景模式
        private bool _isGroupSelected;
        private bool _ignoreLocationDelta;
        private double _lastTrackedLeft;
        private double _lastTrackedTop;
        private string _bgMode = "White";

        // 贴图内部裁剪状态
        private bool _isCropping;
        private bool _cropDragging;
        private Point _cropStart;
        private Rect _cropRect;

        private bool _usePhysicalPos;
        private int _physLeft;
        private int _physTop;
        private int _physWidth;
        private int _physHeight;
        private readonly Dictionary<BackfillMode, List<OCRLibrary.OcrTextBlock>> _cachedBlocksByMode
            = new Dictionary<BackfillMode, List<OCRLibrary.OcrTextBlock>>();

        public static PinWindow FromPhysicalBounds(Bitmap bitmap, int physLeft, int physTop, int physWidth, int physHeight, double cornerRadiusDip = 0)
        {
            double scale = Common.GetDpiScaleAtPhysicalPoint(physLeft + physWidth / 2, physTop + physHeight / 2);
            if (scale <= 0) scale = 1.0;
            var win = new PinWindow(bitmap, physLeft / scale, physTop / scale, physWidth / scale, physHeight / scale, cornerRadiusDip)
            {
                _usePhysicalPos = true,
                _physLeft = physLeft,
                _physTop = physTop,
                _physWidth = physWidth,
                _physHeight = physHeight
            };
            return win;
        }

        public static PinWindow FromBackfillResult(Bitmap original, Bitmap translated, int physLeft, int physTop, int physWidth, int physHeight)
        {
            var win = FromPhysicalBounds(original, physLeft, physTop, physWidth, physHeight);
            win.SetTranslatedOverlay(translated);
            return win;
        }

        public void SetTranslatedOverlay(Bitmap translated)
        {
            _translatedBitmap?.Dispose();
            _translatedBitmap = translated;
            _translatedSource = ConvertToBitmapSource(translated);
            _showingTranslated = true;

            PinImage.Source = _translatedSource;
            ToggleOriginalMenuItem.Visibility = Visibility.Visible;
            HoverToggleBtn.Visibility = Visibility.Visible;
            HoverToggleBtn.Content = "看原图";
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (!_usePhysicalPos) return;

            var hwnd = new WindowInteropHelper(this).Handle;
            double scale = Common.GetDpiScaleAtPhysicalPoint(_physLeft + _physWidth / 2, _physTop + _physHeight / 2);
            if (scale <= 0) scale = 1.0;
            int marginPx = (int)Math.Round(6 * scale);

            PInvoke.SetWindowPos(
                (HWND)hwnd,
                (HWND)(IntPtr)(-1),
                _physLeft - marginPx,
                _physTop - marginPx,
                _physWidth + marginPx * 2,
                _physHeight + marginPx * 2,
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);

            double actualScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (actualScale <= 0) actualScale = scale;
            _baseWidthDip = Math.Max(24, _physWidth / actualScale);
            _baseHeightDip = Math.Max(24, _physHeight / actualScale);
            Width = _baseWidthDip + BorderMarginTotal;
            Height = _baseHeightDip + BorderMarginTotal;
            ApplyCornerRadiusVisuals();
        }

        public PinWindow(Bitmap bitmap, double leftDip, double topDip, double widthDip, double heightDip, double cornerRadiusDip = 0)
        {
            InitializeComponent();

            _bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
            _bitmapSource = ConvertToBitmapSource(_bitmap);
            _cornerRadiusDip = Math.Max(0, cornerRadiusDip);

            PinImage.Source = _bitmapSource;
            PinImage.Visibility = Visibility.Visible;

            _baseWidthDip = Math.Max(24, widthDip);
            _baseHeightDip = Math.Max(24, heightDip);

            Left = leftDip - 6;
            Top = topDip - 6;
            Width = _baseWidthDip + BorderMarginTotal;
            Height = _baseHeightDip + BorderMarginTotal;
            _lastTrackedLeft = Left;
            _lastTrackedTop = Top;
            ApplyCornerRadiusVisuals();
            PinGroupManager.Register(this);
        }

        public PinWindow(string text, double leftDip, double topDip)
        {
            InitializeComponent();

            _pinnedText = text ?? "";
            PinTextBlock.Text = _pinnedText;
            TextScroll.Visibility = Visibility.Visible;

            SaveMenuItem.Visibility = Visibility.Collapsed;
            CopyFileMenuItem.Visibility = Visibility.Collapsed;
            OcrMenuItem.Visibility = Visibility.Collapsed;
            QrMenuItem.Visibility = Visibility.Collapsed;
            BackfillSubMenu.Visibility = Visibility.Collapsed;
            CropMenuItem.Visibility = Visibility.Collapsed;
            BgModeSubMenu.Visibility = Visibility.Collapsed;
            HoverOcrBtn.Visibility = Visibility.Collapsed;
            HoverCropBtn.Visibility = Visibility.Collapsed;
            HoverQrBtn.Visibility = Visibility.Collapsed;
            ResetSizeMenuItem.Visibility = Visibility.Collapsed;

            SizeToContent = SizeToContent.WidthAndHeight;
            Left = leftDip;
            Top = topDip;
            _lastTrackedLeft = Left;
            _lastTrackedTop = Top;
            PinGroupManager.Register(this);
        }

        internal void SetGroupSelectedState(bool selected)
        {
            _isGroupSelected = selected;
            if (selected)
            {
                FrameBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
                FrameBorder.BorderThickness = new Thickness(2);
            }
            else
            {
                FrameBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(136, 91, 110, 245));
                FrameBorder.BorderThickness = new Thickness(1);
            }
        }

        internal void ApplySyncedPositionDelta(double dx, double dy)
        {
            _ignoreLocationDelta = true;
            try
            {
                Left += dx;
                Top += dy;
                _lastTrackedLeft = Left;
                _lastTrackedTop = Top;
            }
            finally
            {
                _ignoreLocationDelta = false;
            }
        }

        private void Window_LocationChanged(object sender, EventArgs e)
        {
            if (_ignoreLocationDelta) return;
            double dx = Left - _lastTrackedLeft;
            double dy = Top - _lastTrackedTop;
            _lastTrackedLeft = Left;
            _lastTrackedTop = Top;
            if (_isGroupSelected)
                PinGroupManager.SyncMoveDelta(this, dx, dy);
        }

        private static System.Windows.Media.Brush CreateCheckerBrush()
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 255, 255)),
                null,
                new RectangleGeometry(new Rect(0, 0, 16, 16))));
            var darkCell = new GeometryGroup();
            darkCell.Children.Add(new RectangleGeometry(new Rect(0, 0, 8, 8)));
            darkCell.Children.Add(new RectangleGeometry(new Rect(8, 8, 8, 8)));
            group.Children.Add(new GeometryDrawing(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240)),
                null,
                darkCell));

            return new DrawingBrush(group)
            {
                Viewport = new Rect(0, 0, 16, 16),
                ViewportUnits = BrushMappingMode.Absolute,
                TileMode = TileMode.Tile
            };
        }

        private void ApplyCornerRadiusVisuals()
        {
            if (_bitmap == null) return;

            double r = _isThumbnailMode ? 12.0 : _cornerRadiusDip;
            System.Windows.Media.Brush contentBg = _bgMode switch
            {
                "Transparent" => Brushes.Transparent,
                "Checker" => CreateCheckerBrush(),
                "Dark" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                _ => r > 0.5 ? Brushes.Transparent : new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 255, 255))
            };

            OuterBorder.Background = contentBg;
            ShadowBackplate.Background = (_bgMode == "Transparent" || r > 0.5)
                ? Brushes.Transparent
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 255, 255));

            if (r > 0.5)
            {
                ShadowBackplate.CornerRadius = new CornerRadius(r);
                FrameBorder.CornerRadius = new CornerRadius(r);

                double curW = Math.Max(24, (Width > BorderMarginTotal ? Width - BorderMarginTotal : _baseWidthDip));
                double curH = Math.Max(24, (Height > BorderMarginTotal ? Height - BorderMarginTotal : _baseHeightDip));
                double clampedR = Math.Min(r, Math.Min(curW, curH) * 0.5);
                OuterBorder.Clip = new RectangleGeometry(new Rect(0, 0, curW, curH), clampedR, clampedR);
            }
            else
            {
                ShadowBackplate.CornerRadius = new CornerRadius(3);
                FrameBorder.CornerRadius = new CornerRadius(2);
                OuterBorder.Clip = null;
            }
        }

        internal static BitmapSource ConvertToBitmapSource(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                int bufferSize = stride * bmp.Height;
                double dpiX = bmp.HorizontalResolution > 0 ? bmp.HorizontalResolution : 96.0;
                double dpiY = bmp.VerticalResolution > 0 ? bmp.VerticalResolution : 96.0;
                var src = BitmapSource.Create(
                    bmp.Width,
                    bmp.Height,
                    dpiX,
                    dpiY,
                    PixelFormats.Bgra32,
                    null,
                    data.Scan0,
                    bufferSize,
                    stride);
                src.Freeze();
                return src;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        internal static bool SaveBitmapWithDialog(Bitmap bmp, string filePrefix)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 图片 (*.bmp)|*.bmp",
                FileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            };
            if (dlg.ShowDialog() != true) return false;

            var fmt = dlg.FilterIndex switch
            {
                2 => ImageFormat.Jpeg,
                3 => ImageFormat.Bmp,
                _ => ImageFormat.Png
            };
            bmp.Save(dlg.FileName, fmt);
            return true;
        }

        private void Window_MouseEnter(object sender, MouseEventArgs e)
        {
            if (!_isCropping && !_isThumbnailMode)
                HoverBar.Visibility = Visibility.Visible;
        }

        private void Window_MouseLeave(object sender, MouseEventArgs e)
        {
            HoverBar.Visibility = Visibility.Collapsed;
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;

            if (_isCropping)
            {
                if (IsInsideCropBar(e.OriginalSource as DependencyObject))
                    return;

                Point pos = e.GetPosition(CropOverlay);
                var nowCrop = DateTime.UtcNow;
                if (_cropRect.Width >= 8 && _cropRect.Height >= 8 && _cropRect.Contains(pos) &&
                    (nowCrop - _lastLeftClickTime).TotalMilliseconds <= 300)
                {
                    _lastLeftClickTime = DateTime.MinValue;
                    CommitCrop();
                    e.Handled = true;
                    return;
                }
                _lastLeftClickTime = nowCrop;

                _cropDragging = true;
                _cropStart = pos;
                _cropRect = new Rect(pos, new System.Windows.Size(0, 0));
                CropConfirmBar.Visibility = Visibility.Collapsed;
                UpdateCropOverlayVisuals();
                CropOverlay.CaptureMouse();
                e.Handled = true;
                return;
            }

            bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            PinGroupManager.HandlePinInteraction(this, ctrlHeld);
            if (ctrlHeld)
            {
                ShowToast($"已选中 {PinGroupManager.SelectedCount} 个贴图");
                e.Handled = true;
                return;
            }

            var now = DateTime.UtcNow;
            if ((now - _lastLeftClickTime).TotalMilliseconds <= 300)
            {
                _lastLeftClickTime = DateTime.MinValue;
                if (_isThumbnailMode)
                    ToggleThumbnailMode();
                else
                    CopyToClipboard();
                return;
            }
            _lastLeftClickTime = now;

            try
            {
                DragMove();
            }
            catch
            {
                // Ignore if mouse released before DragMove completes
            }
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isCropping || !_cropDragging) return;
            Point pos = e.GetPosition(CropOverlay);
            double maxW = CropOverlay.ActualWidth > 0 ? CropOverlay.ActualWidth : OuterBorder.ActualWidth;
            double maxH = CropOverlay.ActualHeight > 0 ? CropOverlay.ActualHeight : OuterBorder.ActualHeight;
            double x = Math.Max(0, Math.Min(_cropStart.X, pos.X));
            double y = Math.Max(0, Math.Min(_cropStart.Y, pos.Y));
            double x2 = Math.Min(maxW, Math.Max(_cropStart.X, pos.X));
            double y2 = Math.Min(maxH, Math.Max(_cropStart.Y, pos.Y));
            _cropRect = new Rect(x, y, Math.Max(0, x2 - x), Math.Max(0, y2 - y));
            UpdateCropOverlayVisuals();
        }

        private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isCropping || !_cropDragging) return;
            _cropDragging = false;
            CropOverlay.ReleaseMouseCapture();

            if (_cropRect.Width >= 8 && _cropRect.Height >= 8)
            {
                CropConfirmBar.Visibility = Visibility.Visible;
                CropConfirmBar.UpdateLayout();
                double bw = CropConfirmBar.ActualWidth > 0 ? CropConfirmBar.ActualWidth : 150;
                double bh = CropConfirmBar.ActualHeight > 0 ? CropConfirmBar.ActualHeight : 30;
                double maxW = CropOverlay.ActualWidth;
                double maxH = CropOverlay.ActualHeight;
                double left = Math.Max(4, Math.Min(maxW - bw - 4, _cropRect.Right - bw));
                double top = (_cropRect.Bottom + 6 + bh <= maxH)
                    ? _cropRect.Bottom + 6
                    : Math.Max(4, _cropRect.Top - bh - 6);
                Canvas.SetLeft(CropConfirmBar, left);
                Canvas.SetTop(CropConfirmBar, top);
            }
            else
            {
                _cropRect = Rect.Empty;
                CropConfirmBar.Visibility = Visibility.Collapsed;
                UpdateCropOverlayVisuals();
            }
        }

        private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isCropping)
            {
                CancelCropMode();
                e.Handled = true;
            }
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                Close();
            }
        }

        private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_isCropping) return;

            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                double step = e.Delta > 0 ? 0.08 : -0.08;
                Opacity = Math.Max(0.15, Math.Min(1.0, Opacity + step));
                ShowToast($"透明度 {(int)Math.Round(Opacity * 100)}%");
                e.Handled = true;
                return;
            }

            if (_bitmap == null || _isThumbnailMode) return;

            double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
            double newZoom = Math.Max(0.15, Math.Min(5.0, _zoom * factor));

            double newW = _baseWidthDip * newZoom;
            double newH = _baseHeightDip * newZoom;
            if (newW < 36 || newH < 36) return;

            _zoom = newZoom;
            Width = newW + BorderMarginTotal;
            Height = newH + BorderMarginTotal;
            ApplyCornerRadiusVisuals();
            ShowToast($"{(int)Math.Round(_zoom * 100)}%");
            e.Handled = true;
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (_isCropping)
            {
                if (e.Key == Key.Escape)
                {
                    CancelCropMode();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Enter)
                {
                    CommitCrop();
                    e.Handled = true;
                    return;
                }
            }

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.C && ctrl && alt && _bitmap != null)
            {
                CopyImageAsFile();
                e.Handled = true;
            }
            else if (e.Key == Key.C && ctrl)
            {
                CopyToClipboard();
                e.Handled = true;
            }
            else if (e.Key == Key.V && _translatedSource != null)
            {
                ToggleOriginalView();
                e.Handled = true;
            }
            else if (e.Key == Key.S && ctrl && _bitmap != null)
            {
                SaveImage();
                e.Handled = true;
            }
            else if (e.Key == Key.A && ctrl)
            {
                int cnt = PinGroupManager.SelectAllVisible();
                ShowToast($"已全选 {cnt} 个贴图");
                e.Handled = true;
            }
            else if (e.Key == Key.H)
            {
                ToggleSoloModeAction();
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && PinGroupManager.SelectedCount > 1)
            {
                PinGroupManager.BatchClose(this);
                e.Handled = true;
            }
            else if (e.Key == Key.M)
            {
                ToggleThumbnailMode();
                e.Handled = true;
            }
            else if (e.Key == Key.X && _bitmap != null && !_isThumbnailMode)
            {
                BeginCropMode();
                e.Handled = true;
            }
            else if (e.Key == Key.Q && _bitmap != null)
            {
                DecodeQrFromPin();
                e.Handled = true;
            }
        }

        private void ToggleThumbnailMode()
        {
            _isThumbnailMode = !_isThumbnailMode;
            if (_isThumbnailMode)
            {
                CancelCropMode();
                HoverBar.Visibility = Visibility.Collapsed;
                if (_bitmap != null)
                {
                    _preThumbZoom = _zoom;
                    PinImage.Stretch = Stretch.UniformToFill;
                    Width = 68 + BorderMarginTotal;
                    Height = 68 + BorderMarginTotal;
                    ApplyCornerRadiusVisuals();
                }
                else
                {
                    SizeToContent = SizeToContent.Manual;
                    Width = 96 + BorderMarginTotal;
                    Height = 42 + BorderMarginTotal;
                    TextScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                }
                ShowToast("已折叠 · 双击/M还原");
            }
            else
            {
                if (_bitmap != null)
                {
                    _zoom = _preThumbZoom > 0 ? _preThumbZoom : 1.0;
                    PinImage.Stretch = Stretch.Fill;
                    Width = _baseWidthDip * _zoom + BorderMarginTotal;
                    Height = _baseHeightDip * _zoom + BorderMarginTotal;
                    ApplyCornerRadiusVisuals();
                }
                else
                {
                    TextScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    SizeToContent = SizeToContent.WidthAndHeight;
                }
                ShowToast("已还原");
            }
        }

        private void BeginCropMode()
        {
            if (_bitmap == null || _isThumbnailMode) return;
            _isCropping = true;
            _cropDragging = false;
            _cropRect = Rect.Empty;
            HoverBar.Visibility = Visibility.Collapsed;
            CropConfirmBar.Visibility = Visibility.Collapsed;
            CropOverlay.Visibility = Visibility.Visible;
            UpdateCropOverlayVisuals();
            ShowToast("拖拽框选裁剪区 · Esc取消");
        }

        private void CancelCropMode()
        {
            if (!_isCropping) return;
            _isCropping = false;
            _cropDragging = false;
            _cropRect = Rect.Empty;
            CropOverlay.Visibility = Visibility.Collapsed;
            CropSelectRect.Visibility = Visibility.Collapsed;
            CropConfirmBar.Visibility = Visibility.Collapsed;
        }

        private void UpdateCropOverlayVisuals()
        {
            double w = CropOverlay.ActualWidth > 0 ? CropOverlay.ActualWidth : Math.Max(1, OuterBorder.ActualWidth);
            double h = CropOverlay.ActualHeight > 0 ? CropOverlay.ActualHeight : Math.Max(1, OuterBorder.ActualHeight);
            var outer = new RectangleGeometry(new Rect(0, 0, w, h));

            if (!_cropRect.IsEmpty && _cropRect.Width > 0 && _cropRect.Height > 0)
            {
                CropMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, new RectangleGeometry(_cropRect));
                CropSelectRect.Visibility = Visibility.Visible;
                Canvas.SetLeft(CropSelectRect, _cropRect.X);
                Canvas.SetTop(CropSelectRect, _cropRect.Y);
                CropSelectRect.Width = _cropRect.Width;
                CropSelectRect.Height = _cropRect.Height;
            }
            else
            {
                CropMaskPath.Data = outer;
                CropSelectRect.Visibility = Visibility.Collapsed;
            }
        }

        private void CommitCrop()
        {
            if (!_isCropping || _bitmap == null || _cropRect.IsEmpty || _cropRect.Width < 8 || _cropRect.Height < 8)
            {
                CancelCropMode();
                return;
            }

            double viewW = OuterBorder.ActualWidth > 0 ? OuterBorder.ActualWidth : _baseWidthDip * _zoom;
            double viewH = OuterBorder.ActualHeight > 0 ? OuterBorder.ActualHeight : _baseHeightDip * _zoom;
            double sx = _bitmap.Width / viewW;
            double sy = _bitmap.Height / viewH;

            int px = Math.Max(0, (int)Math.Round(_cropRect.X * sx));
            int py = Math.Max(0, (int)Math.Round(_cropRect.Y * sy));
            int pw = Math.Max(4, Math.Min(_bitmap.Width - px, (int)Math.Round(_cropRect.Width * sx)));
            int ph = Math.Max(4, Math.Min(_bitmap.Height - py, (int)Math.Round(_cropRect.Height * sy)));
            var pxRect = new Rectangle(px, py, pw, ph);

            var oldBmp = _bitmap;
            var newBmp = oldBmp.Clone(pxRect, oldBmp.PixelFormat);
            _bitmap = newBmp;
            _bitmapSource = ConvertToBitmapSource(newBmp);
            oldBmp.Dispose();

            if (_translatedBitmap != null)
            {
                var trRect = new Rectangle(
                    Math.Min(px, _translatedBitmap.Width - 1),
                    Math.Min(py, _translatedBitmap.Height - 1),
                    Math.Min(pw, _translatedBitmap.Width - Math.Min(px, _translatedBitmap.Width - 1)),
                    Math.Min(ph, _translatedBitmap.Height - Math.Min(py, _translatedBitmap.Height - 1)));
                var oldTr = _translatedBitmap;
                _translatedBitmap = oldTr.Clone(trRect, oldTr.PixelFormat);
                _translatedSource = ConvertToBitmapSource(_translatedBitmap);
                oldTr.Dispose();
            }

            _cachedBlocksByMode.Clear();
            double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpiScale <= 0) dpiScale = 1.0;

            Left += _cropRect.X;
            Top += _cropRect.Y;
            _baseWidthDip = Math.Max(24, pw / dpiScale);
            _baseHeightDip = Math.Max(24, ph / dpiScale);
            Width = _baseWidthDip * _zoom + BorderMarginTotal;
            Height = _baseHeightDip * _zoom + BorderMarginTotal;

            PinImage.Source = _showingTranslated && _translatedSource != null ? _translatedSource : _bitmapSource;
            CancelCropMode();
            ApplyCornerRadiusVisuals();
            ShowToast($"已裁剪 {pw}×{ph}");
        }

        private bool IsInsideCropBar(DependencyObject? dep)
        {
            while (dep != null)
            {
                if (dep == CropConfirmBar) return true;
                dep = VisualTreeHelper.GetParent(dep);
            }
            return false;
        }

        private void DecodeQrFromPin()
        {
            var activeBmp = _showingTranslated && _translatedBitmap != null ? _translatedBitmap : _bitmap;
            if (activeBmp == null) return;

            var codes = SnipCaptureHelper.DecodeBarcodes(activeBmp);
            if (codes.Count == 0)
            {
                ShowToast("未识别到二维码 / 条形码");
                return;
            }

            string joined = codes.Count == 1
                ? codes[0].Text
                : string.Join(Environment.NewLine, codes.ConvertAll(c => $"[{c.Format}] {c.Text}"));

            try { System.Windows.Clipboard.SetText(codes[0].Text); } catch { }

            var textPin = new PinWindow(joined, Left + 12, Top + Height + 6);
            textPin.Show();
            textPin.ShowToast($"扫码成功 · 已复制 ({codes[0].Format})");
        }

        private void ToggleOriginal_Click(object sender, RoutedEventArgs e) => ToggleOriginalView();

        private void ToggleOriginalView()
        {
            if (_translatedSource == null || _bitmapSource == null) return;
            _showingTranslated = !_showingTranslated;
            PinImage.Source = _showingTranslated ? _translatedSource : _bitmapSource;
            HoverToggleBtn.Content = _showingTranslated ? "看原图" : "看译图";
            ShowToast(_showingTranslated ? "译后回填图" : "原始截图");
        }

        private async void PinBackfill_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null) return;
            if (sender is not MenuItem mi) return;
            var mode = ImageBackfillService.ParseMode(mi.Tag?.ToString());

            if (_cachedBlocksByMode.TryGetValue(mode, out var cached) && cached.Count > 0)
            {
                var rendered = ImageBackfillService.RenderBlocks(_bitmap, cached);
                SetTranslatedOverlay(rendered);
                ShowToast($"复用缓存回填 {cached.Count} 处文本");
                return;
            }

            ShowToast("正在回填…");
            var res = await ImageBackfillService.ExecuteAsync(
                _bitmap,
                mode,
                Common.appSettings.GlobalOCRLang,
                string.IsNullOrWhiteSpace(Common.UsingDstLang) ? "zh" : Common.UsingDstLang);

            if (res.Ok && res.RenderedBitmap != null)
            {
                if (res.Blocks.Count > 0)
                    _cachedBlocksByMode[mode] = res.Blocks;
                SetTranslatedOverlay(res.RenderedBitmap);
                ShowToast(res.Message);
            }
            else
            {
                ShowToast(res.Message);
            }
        }

        internal void SetWorkingToast(string msg) => ShowToast(msg);

        private void CopyMenuItem_Click(object sender, RoutedEventArgs e) => CopyToClipboard();
        private void CopyFileMenuItem_Click(object sender, RoutedEventArgs e) => CopyImageAsFile();
        private void SaveMenuItem_Click(object sender, RoutedEventArgs e) => SaveImage();
        private void CloseMenuItem_Click(object sender, RoutedEventArgs e) => Close();
        private void QrMenuItem_Click(object sender, RoutedEventArgs e) => DecodeQrFromPin();
        private void CropMenuItem_Click(object sender, RoutedEventArgs e) => BeginCropMode();
        private void ThumbnailMenuItem_Click(object sender, RoutedEventArgs e) => ToggleThumbnailMode();
        private void ConfirmCrop_Click(object sender, RoutedEventArgs e) => CommitCrop();
        private void CancelCrop_Click(object sender, RoutedEventArgs e) => CancelCropMode();

        private void CopyImageAsFile()
        {
            var activeBmp = _showingTranslated && _translatedBitmap != null ? _translatedBitmap : _bitmap;
            if (activeBmp == null) return;
            try
            {
                SnipCaptureHelper.CopyBitmapAsFileDrop(activeBmp, "DDDPin");
                ShowToast("已复制图像文件");
            }
            catch (Exception ex)
            {
                ShowToast("复制文件失败: " + ex.Message);
            }
        }

        private void OcrMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null) return;
            GlobalOCRWindow.ShowAtCursor(new Bitmap(_bitmap));
        }

        private void ResetSizeMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null) return;
            _isThumbnailMode = false;
            PinImage.Stretch = Stretch.Fill;
            _zoom = 1.0;
            Width = _baseWidthDip + BorderMarginTotal;
            Height = _baseHeightDip + BorderMarginTotal;
            ApplyCornerRadiusVisuals();
            ShowToast("100%");
        }

        private void OpacityMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && double.TryParse(mi.Tag?.ToString(), out double op))
            {
                double clamped = Math.Max(0.15, Math.Min(1.0, op));
                int affected = PinGroupManager.SelectedCount > 1
                    ? PinGroupManager.BatchSetOpacity(this, clamped)
                    : 1;
                if (PinGroupManager.SelectedCount <= 1) Opacity = clamped;
                ShowToast(affected > 1 ? $"已同步 {affected} 个贴图透明度 {(int)Math.Round(clamped * 100)}%" : $"透明度 {(int)Math.Round(clamped * 100)}%");
            }
        }

        private void BgModeMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && mi.Tag is string mode)
            {
                _bgMode = mode;
                ApplyCornerRadiusVisuals();
                ShowToast($"背景：{mi.Header}");
            }
        }

        private void SelectAllPins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.SelectAllVisible();
            ShowToast($"已选中 {cnt} 个贴图 (Ctrl 取消单选)");
        }

        private void ToggleSolo_Click(object sender, RoutedEventArgs e) => ToggleSoloModeAction();

        private void ToggleSoloModeAction()
        {
            bool entered = PinGroupManager.ToggleSolo(this, out int cnt);
            if (entered)
                ShowToast($"Solo 独显模式 · 已隐藏 {cnt} 个其它贴图 (H 恢复)");
            else
                ShowToast(cnt > 0 ? $"已恢复显示 {cnt} 个贴图" : "当前没有其它贴图可隐藏");
        }

        private void RestoreAllPins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.RestoreHiddenPins();
            ShowToast(cnt > 0 ? $"已恢复 {cnt} 个隐藏贴图" : "全部贴图均已显示");
        }

        private void AlignLeftPins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.AlignLeft(this);
            ShowToast(cnt >= 2 ? $"已左对齐 {cnt} 个贴图" : "请先 Ctrl 多选至少 2 个贴图");
        }

        private void AlignTopPins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.AlignTop(this);
            ShowToast(cnt >= 2 ? $"已顶对齐 {cnt} 个贴图" : "请先 Ctrl 多选至少 2 个贴图");
        }

        private void DistributePins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.DistributeHorizontally(this);
            ShowToast(cnt >= 2 ? $"已等距排列 {cnt} 个贴图" : "请先 Ctrl 多选至少 2 个贴图");
        }

        private void TileAllPins_Click(object sender, RoutedEventArgs e)
        {
            int cnt = PinGroupManager.TileAllInGrid();
            ShowToast($"已平铺整理 {cnt} 个贴图");
        }

        private void BatchClosePins_Click(object sender, RoutedEventArgs e) => PinGroupManager.BatchClose(this);

        private void TopmostMenuItem_Click(object sender, RoutedEventArgs e)
        {
            Topmost = TopmostMenuItem.IsChecked;
        }

        private void CopyToClipboard()
        {
            try
            {
                var activeSrc = _showingTranslated && _translatedSource != null ? _translatedSource : _bitmapSource;
                if (activeSrc != null)
                {
                    System.Windows.Clipboard.SetImage(activeSrc);
                    ShowToast("已复制图片");
                }
                else if (_pinnedText != null)
                {
                    System.Windows.Clipboard.SetText(_pinnedText);
                    ShowToast("已复制文本");
                }
            }
            catch (Exception ex)
            {
                ShowToast("复制失败: " + ex.Message);
            }
        }

        private void SaveImage()
        {
            var activeBmp = _showingTranslated && _translatedBitmap != null ? _translatedBitmap : _bitmap;
            if (activeBmp == null) return;
            if (SaveBitmapWithDialog(activeBmp, "DDDPin"))
                ShowToast("已保存");
        }

        private void ShowToast(string msg)
        {
            ToastText.Text = msg;
            ToastBadge.Visibility = Visibility.Visible;
            _toastTimer?.Stop();
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                ToastBadge.Visibility = Visibility.Collapsed;
            };
            _toastTimer.Start();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            PinGroupManager.Unregister(this);
            _toastTimer?.Stop();
            _bitmap?.Dispose();
            _bitmap = null;
            _bitmapSource = null;
            _translatedBitmap?.Dispose();
            _translatedBitmap = null;
            _translatedSource = null;
        }
    }
}
