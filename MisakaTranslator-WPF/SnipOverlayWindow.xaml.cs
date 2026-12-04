#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OCRLibrary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Drawing.Pen;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfImage = System.Windows.Controls.Image;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace MisakaTranslator_WPF
{
    public enum SnipOverlayMode
    {
        Snip,
        OcrTranslate
    }

    public partial class SnipOverlayWindow : Window
    {
        private static bool _isActive;
        private static readonly Cursor _highContrastCrossCursor = CreateHighContrastCrossCursor();

        private static readonly Color[] PaletteColors =
        {
            Color.FromRgb(239, 68, 68),   // 红
            Color.FromRgb(245, 158, 11),  // 橙
            Color.FromRgb(234, 179, 8),   // 黄
            Color.FromRgb(34, 197, 94),   // 绿
            Color.FromRgb(56, 189, 248),  // 蓝
            Color.FromRgb(168, 85, 247),  // 紫
            Color.FromRgb(255, 255, 255), // 白
            Color.FromRgb(15, 23, 42)     // 深黑
        };

        private static readonly int[] CornerRadiusPresets = { 0, 8, 16, 28 };
        private static readonly (string Label, double? Ratio)[] AspectPresets =
        {
            ("自由", null),
            ("1:1", 1.0),
            ("16:9", 16.0 / 9.0),
            ("4:3", 4.0 / 3.0)
        };

        private readonly SnipOverlayMode _mode;
        private Bitmap? _fullBitmap;
        private BitmapSource? _fullBitmapSource;
        private Rectangle _virtualBounds;

        private bool _hasSelection;
        private Rect _selectionRect;
        private double _cornerRadius;
        private int _aspectPresetIndex;
        private int _historyCursor = -1;

        // 桌面窗口 / UI 元素悬停自动检测
        private readonly List<DesktopElementRect> _topWindows;
        private readonly Dictionary<IntPtr, List<DesktopElementRect>> _controlCache = new Dictionary<IntPtr, List<DesktopElementRect>>();
        private readonly HashSet<IntPtr> _loadingHwnds = new HashSet<IntPtr>();
        private List<DesktopElementRect> _currentHierarchy = new List<DesktopElementRect>();
        private int _detectDepthIndex = -1;
        private IntPtr _lastHoveredHwnd = IntPtr.Zero;
        private Point _lastHoverPos;
        private bool _hasHoverDetect;
        private Rect _hoveredDetectRect;

        private enum DragAction { None, PendingCreateOrSelect, Creating, Moving, Resizing, Drawing, MovingAnnotation }
        private DragAction _dragAction = DragAction.None;
        private string _resizeHandle = "";
        private Point _dragStart;
        private Rect _dragStartRect;
        private Rect _pendingAutoDetectRect;
        private DateTime _lastSelectionClick = DateTime.MinValue;
        private string _currentHexColor = "#000000";

        private enum DrawTool { None, Rect, Ellipse, Arrow, Brush, Highlighter, Mosaic, Text, Step }
        private DrawTool _activeTool = DrawTool.None;
        private Color _drawColor = Color.FromRgb(239, 68, 68);
        private int _sizeLevel = 1; // 0=细/小, 1=中, 2=粗/大
        private bool _mosaicBlurMode;

        private readonly List<AnnotationRecord> _records = new List<AnnotationRecord>();
        private readonly Stack<IAnnotationAction> _undoStack = new Stack<IAnnotationAction>();
        private readonly Stack<IAnnotationAction> _redoStack = new Stack<IAnnotationAction>();
        private AnnotationRecord? _currentAnnotation;
        private AnnotationRecord? _selectedAnnotation;

        // 标注移动/Ctrl拖拽复制基准状态
        private bool _isDuplicateDragging;
        private Point _annDragAnchor;
        private AnnotationStateSnapshot? _annPreEditSnapshot;

        private TextBox? _activeTextBox;

        private sealed class AnnotationRecord
        {
            public DrawTool Tool { get; set; }
            public UIElement Visual { get; set; } = null!;
            public Point Start { get; set; }
            public Point End { get; set; }
            public List<Point> Points { get; } = new List<Point>();
            public Color Color { get; set; }
            public double StrokeWidth { get; set; }
            public string Text { get; set; } = "";
            public int StepNumber { get; set; }
            public Bitmap? MosaicBitmap { get; set; }
            public bool MosaicBlur { get; set; }
        }

        private sealed class AnnotationStateSnapshot
        {
            public Point Start;
            public Point End;
            public List<Point> Points = new List<Point>();
            public Color Color;
            public double StrokeWidth;
            public Bitmap? MosaicBitmap;

            public static AnnotationStateSnapshot Capture(AnnotationRecord rec)
            {
                return new AnnotationStateSnapshot
                {
                    Start = rec.Start,
                    End = rec.End,
                    Points = new List<Point>(rec.Points),
                    Color = rec.Color,
                    StrokeWidth = rec.StrokeWidth,
                    MosaicBitmap = rec.MosaicBitmap
                };
            }

            public void RestoreTo(AnnotationRecord rec, SnipOverlayWindow owner)
            {
                rec.Start = Start;
                rec.End = End;
                rec.Points.Clear();
                rec.Points.AddRange(Points);
                rec.Color = Color;
                rec.StrokeWidth = StrokeWidth;
                rec.MosaicBitmap = MosaicBitmap;
                owner.RefreshAnnotationVisual(rec);
            }
        }

        private interface IAnnotationAction
        {
            void Apply();
            void Revert();
        }

        private sealed class AddAnnotationAction : IAnnotationAction
        {
            private readonly SnipOverlayWindow _owner;
            private readonly AnnotationRecord _rec;
            public AddAnnotationAction(SnipOverlayWindow owner, AnnotationRecord rec) { _owner = owner; _rec = rec; }
            public void Apply() => _owner.InsertRecord(_rec, _owner._records.Count);
            public void Revert() => _owner.RemoveRecord(_rec);
        }

        private sealed class RemoveAnnotationAction : IAnnotationAction
        {
            private readonly SnipOverlayWindow _owner;
            private readonly AnnotationRecord _rec;
            private readonly int _index;
            public RemoveAnnotationAction(SnipOverlayWindow owner, AnnotationRecord rec, int index) { _owner = owner; _rec = rec; _index = index; }
            public void Apply() => _owner.RemoveRecord(_rec);
            public void Revert() => _owner.InsertRecord(_rec, _index);
        }

        private sealed class EditAnnotationAction : IAnnotationAction
        {
            private readonly SnipOverlayWindow _owner;
            private readonly AnnotationRecord _rec;
            private readonly AnnotationStateSnapshot _before;
            private readonly AnnotationStateSnapshot _after;
            public EditAnnotationAction(SnipOverlayWindow owner, AnnotationRecord rec, AnnotationStateSnapshot before, AnnotationStateSnapshot after)
            {
                _owner = owner;
                _rec = rec;
                _before = before;
                _after = after;
            }
            public void Apply() { _after.RestoreTo(_rec, _owner); _owner.UpdateSelectedHighlight(); }
            public void Revert() { _before.RestoreTo(_rec, _owner); _owner.UpdateSelectedHighlight(); }
        }

        public static void Launch(SnipOverlayMode mode)
        {
            if (_isActive) return;
            var win = new SnipOverlayWindow(mode);
            win.Show();
            win.Activate();
        }

        private SnipOverlayWindow(SnipOverlayMode mode)
        {
            _isActive = true;
            _mode = mode;

            _topWindows = SnipCaptureHelper.SnapshotTopLevelWindows(Process.GetCurrentProcess().Id);
            _fullBitmap = ScreenCapture.GetVirtualScreen(out _virtualBounds);
            _fullBitmapSource = PinWindow.ConvertToBitmapSource(_fullBitmap);

            InitializeComponent();
            BuildColorPaletteButtons();

            Cursor = _highContrastCrossCursor;
            RootGrid.Cursor = _highContrastCrossCursor;

            double scale = Common.GetScale();
            if (scale <= 0) scale = 1.0;
            Left = _virtualBounds.Left / scale;
            Top = _virtualBounds.Top / scale;
            Width = _virtualBounds.Width / scale;
            Height = _virtualBounds.Height / scale;

            ScreenImage.Source = _fullBitmapSource;
            UpdateMask();
        }

        private void InsertRecord(AnnotationRecord rec, int index)
        {
            int idx = Math.Max(0, Math.Min(_records.Count, index));
            if (!_records.Contains(rec))
                _records.Insert(idx, rec);
            if (!AnnotationCanvas.Children.Contains(rec.Visual))
                AnnotationCanvas.Children.Insert(Math.Min(idx, AnnotationCanvas.Children.Count), rec.Visual);
            RefreshAnnotationVisual(rec);
            RenumberStepAnnotations();
        }

        private void RemoveRecord(AnnotationRecord rec)
        {
            _records.Remove(rec);
            AnnotationCanvas.Children.Remove(rec.Visual);
            if (_selectedAnnotation == rec)
                SelectAnnotation(null);
            RenumberStepAnnotations();
        }

        private void PushAndCommitAction(IAnnotationAction action)
        {
            _redoStack.Clear();
            _undoStack.Push(action);
        }

        private void BuildColorPaletteButtons()
        {
            ColorPalettePanel.Children.Clear();
            foreach (var c in PaletteColors)
            {
                var btn = new Button
                {
                    Width = 20,
                    Height = 20,
                    Margin = new Thickness(2, 0, 2, 0),
                    Cursor = Cursors.Hand,
                    Tag = c,
                    ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}"
                };

                var template = new ControlTemplate(typeof(Button));
                var outer = new FrameworkElementFactory(typeof(Border), "Ring");
                outer.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
                outer.SetValue(Border.PaddingProperty, new Thickness(2));
                outer.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));

                var dot = new FrameworkElementFactory(typeof(WpfEllipse));
                dot.SetValue(WpfEllipse.FillProperty, new SolidColorBrush(c));
                dot.SetValue(WpfEllipse.StrokeProperty, new SolidColorBrush(Color.FromArgb(90, 148, 163, 184)));
                dot.SetValue(WpfEllipse.StrokeThicknessProperty, 0.8);
                outer.AppendChild(dot);

                template.VisualTree = outer;
                btn.Template = template;
                btn.Click += (_, _) =>
                {
                    _drawColor = c;
                    RefreshColorPaletteRing();
                    if (_activeTextBox != null)
                        _activeTextBox.Foreground = new SolidColorBrush(_drawColor);

                    if (_selectedAnnotation != null && _selectedAnnotation.Tool != DrawTool.Mosaic && _selectedAnnotation.Color != c)
                    {
                        var before = AnnotationStateSnapshot.Capture(_selectedAnnotation);
                        _selectedAnnotation.Color = c;
                        RefreshAnnotationVisual(_selectedAnnotation);
                        var after = AnnotationStateSnapshot.Capture(_selectedAnnotation);
                        PushAndCommitAction(new EditAnnotationAction(this, _selectedAnnotation, before, after));
                    }
                };
                ColorPalettePanel.Children.Add(btn);
            }
            RefreshColorPaletteRing();
        }

        private void RefreshColorPaletteRing()
        {
            Color activeCol = _selectedAnnotation != null && _selectedAnnotation.Tool != DrawTool.Mosaic
                ? _selectedAnnotation.Color
                : _drawColor;
            foreach (var child in ColorPalettePanel.Children)
            {
                if (child is Button btn && btn.Tag is Color c)
                {
                    btn.ApplyTemplate();
                    if (btn.Template.FindName("Ring", btn) is Border ring)
                    {
                        ring.BorderBrush = c == activeCol
                            ? new SolidColorBrush(Colors.White)
                            : System.Windows.Media.Brushes.Transparent;
                    }
                }
            }
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(OverlayWndProc);

            PInvoke.SetWindowPos(
                (HWND)hwnd,
                (HWND)(IntPtr)(-1),
                _virtualBounds.Left,
                _virtualBounds.Top,
                _virtualBounds.Width,
                _virtualBounds.Height,
                SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
            UpdateMask();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            PInvoke.SetWindowPos(
                (HWND)hwnd,
                (HWND)(IntPtr)(-1),
                _virtualBounds.Left,
                _virtualBounds.Top,
                _virtualBounds.Width,
                _virtualBounds.Height,
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            UpdateMask();
        }

        private static IntPtr OverlayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_DPICHANGED = 0x02E0;
            if (msg == WM_DPICHANGED)
                handled = true;
            return IntPtr.Zero;
        }

        private static double GetStrokeForToolAndLevel(DrawTool tool, int level)
        {
            return tool switch
            {
                DrawTool.Highlighter => level == 0 ? 11.0 : (level == 1 ? 18.0 : 28.0),
                DrawTool.Mosaic => level == 0 ? 8.0 : (level == 1 ? 14.0 : 22.0),
                DrawTool.Text => level == 0 ? 14.0 : (level == 1 ? 20.0 : 28.0),
                DrawTool.Step => level == 0 ? 11.0 : (level == 1 ? 14.0 : 18.0),
                _ => level == 0 ? 2.0 : (level == 1 ? 3.5 : 6.0)
            };
        }

        private void DrawTool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton btn) return;
            CommitActiveTextBox();
            SelectAnnotation(null);

            bool check = btn.IsChecked == true;
            var toolMap = new (ToggleButton Btn, DrawTool Tool)[]
            {
                (ToolRectBtn, DrawTool.Rect),
                (ToolEllipseBtn, DrawTool.Ellipse),
                (ToolArrowBtn, DrawTool.Arrow),
                (ToolBrushBtn, DrawTool.Brush),
                (ToolHighlighterBtn, DrawTool.Highlighter),
                (ToolMosaicBtn, DrawTool.Mosaic),
                (ToolTextBtn, DrawTool.Text),
                (ToolStepBtn, DrawTool.Step)
            };

            _activeTool = DrawTool.None;
            foreach (var pair in toolMap)
            {
                bool isThis = pair.Btn == btn && check;
                pair.Btn.IsChecked = isThis;
                if (isThis) _activeTool = pair.Tool;
            }

            UpdateAttributeToolbarState();
        }

        private void RoundCornerBtn_Click(object sender, RoutedEventArgs e)
        {
            CycleCornerRadius();
        }

        private void CycleCornerRadius()
        {
            int nextIdx = 0;
            for (int i = 0; i < CornerRadiusPresets.Length; i++)
            {
                if (Math.Abs(_cornerRadius - CornerRadiusPresets[i]) < 1.0)
                {
                    nextIdx = (i + 1) % CornerRadiusPresets.Length;
                    break;
                }
            }
            SetCornerRadius(CornerRadiusPresets[nextIdx]);
        }

        private void SetCornerRadius(double r)
        {
            _cornerRadius = Math.Max(0, Math.Min(48, r));
            RoundCornerBtn.IsChecked = _cornerRadius > 0.5;
            if (_hasSelection)
                UpdateSelectionVisuals();
        }

        private void UpdateAttributeToolbarState()
        {
            DrawTool? effectiveTool = _selectedAnnotation?.Tool ?? (_activeTool != DrawTool.None ? _activeTool : null);
            if (effectiveTool == null || !_hasSelection)
            {
                DrawAttrToolbar.Visibility = Visibility.Collapsed;
                return;
            }

            bool isMosaic = effectiveTool == DrawTool.Mosaic;
            MosaicModePanel.Visibility = isMosaic ? Visibility.Visible : Visibility.Collapsed;
            ColorPalettePanel.Visibility = isMosaic ? Visibility.Collapsed : Visibility.Visible;
            RefreshColorPaletteRing();

            DrawAttrToolbar.Visibility = Visibility.Visible;
            PositionToolbar();
        }

        private void SizeStep_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton btn && int.TryParse(btn.Tag?.ToString(), out int lvl))
                SetSizeLevel(lvl);
        }

        private void SetSizeLevel(int lvl)
        {
            _sizeLevel = Math.Max(0, Math.Min(2, lvl));
            SizeSmallBtn.IsChecked = _sizeLevel == 0;
            SizeMedBtn.IsChecked = _sizeLevel == 1;
            SizeLargeBtn.IsChecked = _sizeLevel == 2;
            if (_activeTextBox != null)
                _activeTextBox.FontSize = GetStrokeForToolAndLevel(DrawTool.Text, _sizeLevel);

            if (_selectedAnnotation != null)
            {
                double newStroke = GetStrokeForToolAndLevel(_selectedAnnotation.Tool, _sizeLevel);
                if (Math.Abs(_selectedAnnotation.StrokeWidth - newStroke) > 0.05)
                {
                    var before = AnnotationStateSnapshot.Capture(_selectedAnnotation);
                    _selectedAnnotation.StrokeWidth = newStroke;
                    if (_selectedAnnotation.Tool == DrawTool.Mosaic)
                        RegenerateMosaicBitmap(_selectedAnnotation);
                    RefreshAnnotationVisual(_selectedAnnotation);
                    var after = AnnotationStateSnapshot.Capture(_selectedAnnotation);
                    PushAndCommitAction(new EditAnnotationAction(this, _selectedAnnotation, before, after));
                    UpdateSelectedHighlight();
                }
            }
        }

        private void MosaicMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton btn) return;
            _mosaicBlurMode = string.Equals(btn.Tag?.ToString(), "Blur", StringComparison.OrdinalIgnoreCase);
            MosaicBlockBtn.IsChecked = !_mosaicBlurMode;
            MosaicBlurBtn.IsChecked = _mosaicBlurMode;
        }

        private void UndoBtn_Click(object sender, RoutedEventArgs e) => UndoLastAnnotation();
        private void RedoBtn_Click(object sender, RoutedEventArgs e) => RedoLastAnnotation();

        private void UndoLastAnnotation()
        {
            CommitActiveTextBox();
            if (_undoStack.Count == 0) return;
            var cmd = _undoStack.Pop();
            cmd.Revert();
            _redoStack.Push(cmd);
        }

        private void RedoLastAnnotation()
        {
            CommitActiveTextBox();
            if (_redoStack.Count == 0) return;
            var cmd = _redoStack.Pop();
            cmd.Apply();
            _undoStack.Push(cmd);
        }

        private void ClearAnnotations()
        {
            CancelActiveTextBox();
            SelectAnnotation(null);
            _records.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            AnnotationCanvas.Children.Clear();

            _activeTool = DrawTool.None;
            ToolRectBtn.IsChecked = false;
            ToolEllipseBtn.IsChecked = false;
            ToolArrowBtn.IsChecked = false;
            ToolBrushBtn.IsChecked = false;
            ToolHighlighterBtn.IsChecked = false;
            ToolMosaicBtn.IsChecked = false;
            ToolTextBtn.IsChecked = false;
            ToolStepBtn.IsChecked = false;
            DrawAttrToolbar.Visibility = Visibility.Collapsed;
        }

        private void RenumberStepAnnotations()
        {
            int n = 1;
            foreach (var ann in _records)
            {
                if (ann.Tool != DrawTool.Step) continue;
                ann.StepNumber = n++;
                if (ann.Visual is Grid grid)
                {
                    foreach (var child in grid.Children)
                    {
                        if (child is TextBlock tb)
                            tb.Text = ann.StepNumber.ToString();
                    }
                }
            }
        }

        private void SelectAnnotation(AnnotationRecord? rec)
        {
            _selectedAnnotation = rec;
            UpdateSelectedHighlight();
            UpdateAttributeToolbarState();
        }

        private void UpdateSelectedHighlight()
        {
            if (_selectedAnnotation == null)
            {
                AnnotationSelectRect.Visibility = Visibility.Collapsed;
                return;
            }
            var box = GetAnnotationDisplayBounds(_selectedAnnotation);
            box.Inflate(5, 5);
            AnnotationSelectRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(AnnotationSelectRect, box.X);
            Canvas.SetTop(AnnotationSelectRect, box.Y);
            AnnotationSelectRect.Width = Math.Max(8, box.Width);
            AnnotationSelectRect.Height = Math.Max(8, box.Height);
        }

        private void DeleteSelectedAnnotation()
        {
            if (_selectedAnnotation == null) return;
            var rec = _selectedAnnotation;
            int idx = _records.IndexOf(rec);
            if (idx < 0) return;
            var cmd = new RemoveAnnotationAction(this, rec, idx);
            cmd.Apply();
            PushAndCommitAction(cmd);
        }

        private static Rect GetAnnotationDisplayBounds(AnnotationRecord ann)
        {
            if (ann.Tool == DrawTool.Step)
            {
                double r = ann.StrokeWidth;
                return new Rect(ann.Start.X - r, ann.Start.Y - r, r * 2, r * 2);
            }
            if (ann.Tool == DrawTool.Text)
            {
                double w = 60, h = ann.StrokeWidth * 1.4;
                if (ann.Visual is FrameworkElement fe)
                {
                    if (fe.ActualWidth > 4) w = fe.ActualWidth;
                    if (fe.ActualHeight > 4) h = fe.ActualHeight;
                }
                return new Rect(ann.Start.X, ann.Start.Y, w, h);
            }
            if ((ann.Tool == DrawTool.Brush || ann.Tool == DrawTool.Highlighter) && ann.Points.Count > 0)
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var pt in ann.Points)
                {
                    if (pt.X < minX) minX = pt.X;
                    if (pt.Y < minY) minY = pt.Y;
                    if (pt.X > maxX) maxX = pt.X;
                    if (pt.Y > maxY) maxY = pt.Y;
                }
                return new Rect(minX, minY, Math.Max(4, maxX - minX), Math.Max(4, maxY - minY));
            }
            double x = Math.Min(ann.Start.X, ann.End.X);
            double y = Math.Min(ann.Start.Y, ann.End.Y);
            return new Rect(x, y, Math.Max(4, Math.Abs(ann.End.X - ann.Start.X)), Math.Max(4, Math.Abs(ann.End.Y - ann.Start.Y)));
        }

        private AnnotationRecord? FindAnnotationAt(Point pos)
        {
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                var ann = _records[i];
                if (ann.Tool == DrawTool.Step)
                {
                    if ((pos - ann.Start).Length <= ann.StrokeWidth + 5)
                        return ann;
                }
                else if (ann.Tool == DrawTool.Arrow)
                {
                    if (DistancePointToSegment(pos, ann.Start, ann.End) <= Math.Max(8, ann.StrokeWidth * 1.6))
                        return ann;
                }
                else if (ann.Tool == DrawTool.Brush || ann.Tool == DrawTool.Highlighter)
                {
                    double tol = Math.Max(8, ann.StrokeWidth * 0.75);
                    for (int k = 1; k < ann.Points.Count; k++)
                    {
                        if (DistancePointToSegment(pos, ann.Points[k - 1], ann.Points[k]) <= tol)
                            return ann;
                    }
                }
                else
                {
                    var box = GetAnnotationDisplayBounds(ann);
                    box.Inflate(7, 7);
                    if (box.Contains(pos))
                        return ann;
                }
            }
            return null;
        }

        private static double DistancePointToSegment(Point p, Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 0.001) return (p - a).Length;
            double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq));
            var proj = new Point(a.X + t * dx, a.Y + t * dy);
            return (p - proj).Length;
        }

        private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is FrameworkElement fe && IsToolbarOrInputElement(fe))
                return;

            CommitActiveTextBox();
            Point pos = e.GetPosition(OverlayCanvas);

            if (_hasSelection && _selectionRect.Contains(pos))
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

                // 二次选中/移动/Ctrl拖拽复制标注（无选定绘制工具 或 按住 Ctrl 直接选标注）
                if (_activeTool == DrawTool.None || ctrl)
                {
                    var hit = FindAnnotationAt(pos);
                    if (hit != null)
                    {
                        if (ctrl)
                        {
                            var clone = CloneAnnotation(hit, offset: new Vector(0, 0));
                            InsertRecord(clone, _records.Count);
                            SelectAnnotation(clone);
                            _isDuplicateDragging = true;
                        }
                        else
                        {
                            SelectAnnotation(hit);
                            _isDuplicateDragging = false;
                        }

                        _dragAction = DragAction.MovingAnnotation;
                        _dragStart = pos;
                        _annDragAnchor = pos;
                        _annPreEditSnapshot = AnnotationStateSnapshot.Capture(_selectedAnnotation!);
                        RootGrid.CaptureMouse();
                        e.Handled = true;
                        return;
                    }
                    SelectAnnotation(null);
                }

                if (_activeTool == DrawTool.Text)
                {
                    SelectAnnotation(null);
                    OpenInlineTextBox(pos);
                    e.Handled = true;
                    return;
                }

                if (_activeTool == DrawTool.Step)
                {
                    SelectAnnotation(null);
                    PlaceStepBadge(pos);
                    e.Handled = true;
                    return;
                }

                if (_activeTool != DrawTool.None)
                {
                    SelectAnnotation(null);
                    StartDrawing(pos);
                    RootGrid.CaptureMouse();
                    e.Handled = true;
                    return;
                }

                var now = DateTime.UtcNow;
                if ((now - _lastSelectionClick).TotalMilliseconds <= 300)
                {
                    _lastSelectionClick = DateTime.MinValue;
                    ExecuteCopy();
                    return;
                }
                _lastSelectionClick = now;

                _dragAction = DragAction.Moving;
                _dragStart = pos;
                _dragStartRect = _selectionRect;
                ActionToolbar.Visibility = Visibility.Collapsed;
                DrawAttrToolbar.Visibility = Visibility.Collapsed;
                RootGrid.CaptureMouse();
                e.Handled = true;
                return;
            }

            ClearAnnotations();
            _dragAction = DragAction.PendingCreateOrSelect;
            _dragStart = pos;
            _pendingAutoDetectRect = _hasHoverDetect ? _hoveredDetectRect : Rect.Empty;
            _hasHoverDetect = false;
            AutoDetectBorder.Visibility = Visibility.Collapsed;
            ActionToolbar.Visibility = Visibility.Collapsed;
            DrawAttrToolbar.Visibility = Visibility.Collapsed;
            RootGrid.CaptureMouse();
            e.Handled = true;
        }

        private AnnotationRecord CloneAnnotation(AnnotationRecord src, Vector offset)
        {
            var rec = new AnnotationRecord
            {
                Tool = src.Tool,
                Start = src.Start + offset,
                End = src.End + offset,
                Color = src.Color,
                StrokeWidth = src.StrokeWidth,
                Text = src.Text,
                MosaicBlur = src.MosaicBlur
            };
            foreach (var pt in src.Points)
                rec.Points.Add(pt + offset);

            UIElement visual;
            switch (rec.Tool)
            {
                case DrawTool.Rect:
                    visual = new WpfRectangle { RadiusX = 2, RadiusY = 2 };
                    break;
                case DrawTool.Ellipse:
                    visual = new WpfEllipse();
                    break;
                case DrawTool.Arrow:
                    visual = new Path { StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                    break;
                case DrawTool.Brush:
                case DrawTool.Highlighter:
                    visual = new Polyline
                    {
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = rec.Tool == DrawTool.Highlighter ? PenLineCap.Square : PenLineCap.Round,
                        StrokeEndLineCap = rec.Tool == DrawTool.Highlighter ? PenLineCap.Square : PenLineCap.Round
                    };
                    break;
                case DrawTool.Mosaic:
                    rec.MosaicBitmap = src.MosaicBitmap != null ? (Bitmap)src.MosaicBitmap.Clone() : null;
                    var img = new WpfImage { Stretch = Stretch.Fill };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                    visual = img;
                    break;
                case DrawTool.Text:
                    visual = new TextBlock
                    {
                        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                        TextWrapping = TextWrapping.Wrap,
                        Padding = new Thickness(2, 1, 2, 1)
                    };
                    break;
                default: // Step
                    visual = CreateStepBadgeVisual(rec.Color, rec.StrokeWidth);
                    break;
            }

            rec.Visual = visual;
            RefreshAnnotationVisual(rec);
            return rec;
        }

        private static Grid CreateStepBadgeVisual(Color col, double radius)
        {
            double dia = radius * 2;
            var grid = new Grid { Width = dia, Height = dia };
            grid.Children.Add(new WpfEllipse
            {
                Fill = new SolidColorBrush(col),
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 1.5
            });
            Color txtCol = (0.299 * col.R + 0.587 * col.G + 0.114 * col.B) > 170
                ? Color.FromRgb(15, 23, 42)
                : Colors.White;
            grid.Children.Add(new TextBlock
            {
                Foreground = new SolidColorBrush(txtCol),
                FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                FontWeight = FontWeights.Bold,
                FontSize = Math.Max(10, radius * 1.15),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            return grid;
        }

        private void RefreshAnnotationVisual(AnnotationRecord rec)
        {
            Color col = rec.Color;
            Brush strokeBrush = rec.Tool == DrawTool.Highlighter
                ? new SolidColorBrush(Color.FromArgb(110, col.R, col.G, col.B))
                : new SolidColorBrush(col);

            if (rec.Tool == DrawTool.Rect || rec.Tool == DrawTool.Ellipse)
            {
                if (rec.Visual is Shape shape)
                {
                    shape.Stroke = strokeBrush;
                    shape.StrokeThickness = rec.StrokeWidth;
                    Canvas.SetLeft(shape, Math.Min(rec.Start.X, rec.End.X));
                    Canvas.SetTop(shape, Math.Min(rec.Start.Y, rec.End.Y));
                    shape.Width = Math.Abs(rec.End.X - rec.Start.X);
                    shape.Height = Math.Abs(rec.End.Y - rec.Start.Y);
                }
            }
            else if (rec.Tool == DrawTool.Arrow && rec.Visual is Path path)
            {
                path.Stroke = strokeBrush;
                path.Fill = strokeBrush;
                path.StrokeThickness = rec.StrokeWidth;
                path.Data = BuildArrowGeometry(rec.Start, rec.End, rec.StrokeWidth);
            }
            else if ((rec.Tool == DrawTool.Brush || rec.Tool == DrawTool.Highlighter) && rec.Visual is Polyline poly)
            {
                poly.Stroke = strokeBrush;
                poly.StrokeThickness = rec.StrokeWidth;
                poly.Points.Clear();
                foreach (var pt in rec.Points) poly.Points.Add(pt);
            }
            else if (rec.Tool == DrawTool.Mosaic && rec.Visual is WpfImage img)
            {
                double x = Math.Min(rec.Start.X, rec.End.X);
                double y = Math.Min(rec.Start.Y, rec.End.Y);
                double w = Math.Abs(rec.End.X - rec.Start.X);
                double h = Math.Abs(rec.End.Y - rec.Start.Y);
                Canvas.SetLeft(img, x);
                Canvas.SetTop(img, y);
                img.Width = w;
                img.Height = h;
                if (rec.MosaicBitmap != null)
                    img.Source = PinWindow.ConvertToBitmapSource(rec.MosaicBitmap);
            }
            else if (rec.Tool == DrawTool.Text && rec.Visual is TextBlock tb)
            {
                tb.Text = rec.Text;
                tb.Foreground = strokeBrush;
                tb.FontSize = rec.StrokeWidth;
                tb.MaxWidth = Math.Max(40, rec.End.X - rec.Start.X);
                Canvas.SetLeft(tb, rec.Start.X);
                Canvas.SetTop(tb, rec.Start.Y);
            }
            else if (rec.Tool == DrawTool.Step && rec.Visual is Grid grid)
            {
                double r = rec.StrokeWidth;
                grid.Width = r * 2;
                grid.Height = r * 2;
                Color txtCol = (0.299 * col.R + 0.587 * col.G + 0.114 * col.B) > 170
                    ? Color.FromRgb(15, 23, 42)
                    : Colors.White;
                foreach (var child in grid.Children)
                {
                    if (child is WpfEllipse ell)
                        ell.Fill = strokeBrush;
                    else if (child is TextBlock ntb)
                    {
                        ntb.Foreground = new SolidColorBrush(txtCol);
                        ntb.FontSize = Math.Max(10, r * 1.15);
                    }
                }
                Canvas.SetLeft(grid, rec.Start.X - r);
                Canvas.SetTop(grid, rec.Start.Y - r);
            }
        }

        private void RegenerateMosaicBitmap(AnnotationRecord rec)
        {
            if (_fullBitmap == null || ActualWidth <= 0 || ActualHeight <= 0) return;
            double x = Math.Min(rec.Start.X, rec.End.X);
            double y = Math.Min(rec.Start.Y, rec.End.Y);
            double w = Math.Abs(rec.End.X - rec.Start.X);
            double h = Math.Abs(rec.End.Y - rec.Start.Y);
            if (w < 2 || h < 2) return;

            double scaleX = _fullBitmap.Width / ActualWidth;
            double scaleY = _fullBitmap.Height / ActualHeight;
            var physRect = new Rectangle(
                Math.Max(0, (int)Math.Round(x * scaleX)),
                Math.Max(0, (int)Math.Round(y * scaleY)),
                Math.Max(2, (int)Math.Round(w * scaleX)),
                Math.Max(2, (int)Math.Round(h * scaleY)));

            rec.MosaicBitmap = SnipCaptureHelper.CreatePixelatedRegion(
                _fullBitmap, physRect, (int)Math.Round(rec.StrokeWidth), rec.MosaicBlur);
        }

        private void PlaceStepBadge(Point center)
        {
            double radius = GetStrokeForToolAndLevel(DrawTool.Step, _sizeLevel);
            var grid = CreateStepBadgeVisual(_drawColor, radius);
            var rec = new AnnotationRecord
            {
                Tool = DrawTool.Step,
                Visual = grid,
                Start = center,
                End = center,
                Color = _drawColor,
                StrokeWidth = radius
            };
            var cmd = new AddAnnotationAction(this, rec);
            cmd.Apply();
            PushAndCommitAction(cmd);
        }

        private void OpenInlineTextBox(Point pos)
        {
            double fontSize = GetStrokeForToolAndLevel(DrawTool.Text, _sizeLevel);
            var tb = new TextBox
            {
                Foreground = new SolidColorBrush(_drawColor),
                Background = new SolidColorBrush(Color.FromArgb(140, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 2, 4, 2),
                FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                FontSize = fontSize,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinWidth = 68,
                MaxWidth = Math.Max(80, _selectionRect.Right - pos.X - 4),
                CaretBrush = new SolidColorBrush(_drawColor)
            };

            tb.PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Escape)
                {
                    CancelActiveTextBox();
                    args.Handled = true;
                }
                else if (args.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
                {
                    CommitActiveTextBox();
                    args.Handled = true;
                }
            };

            Canvas.SetLeft(tb, Math.Max(_selectionRect.Left, Math.Min(_selectionRect.Right - 40, pos.X)));
            Canvas.SetTop(tb, Math.Max(_selectionRect.Top, Math.Min(_selectionRect.Bottom - 26, pos.Y)));
            OverlayCanvas.Children.Add(tb);
            _activeTextBox = tb;
            Dispatcher.BeginInvoke((Action)(() => tb.Focus()));
        }

        private void CommitActiveTextBox()
        {
            if (_activeTextBox == null) return;
            var tb = _activeTextBox;
            string txt = tb.Text.TrimEnd();
            double left = Canvas.GetLeft(tb);
            double top = Canvas.GetTop(tb);
            double maxW = tb.MaxWidth;
            double fontSize = tb.FontSize;
            OverlayCanvas.Children.Remove(tb);
            _activeTextBox = null;

            if (string.IsNullOrWhiteSpace(txt)) return;

            var label = new TextBlock
            {
                FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(2, 1, 2, 1)
            };
            var rec = new AnnotationRecord
            {
                Tool = DrawTool.Text,
                Visual = label,
                Start = new Point(left, top),
                End = new Point(left + maxW, top),
                Color = _drawColor,
                StrokeWidth = fontSize,
                Text = txt
            };
            var cmd = new AddAnnotationAction(this, rec);
            cmd.Apply();
            PushAndCommitAction(cmd);
        }

        private void CancelActiveTextBox()
        {
            if (_activeTextBox == null) return;
            OverlayCanvas.Children.Remove(_activeTextBox);
            _activeTextBox = null;
        }

        private void StartDrawing(Point start)
        {
            _dragAction = DragAction.Drawing;
            double strokeWidth = GetStrokeForToolAndLevel(_activeTool, _sizeLevel);
            Color col = _drawColor;
            Brush stroke = _activeTool == DrawTool.Highlighter
                ? new SolidColorBrush(Color.FromArgb(110, col.R, col.G, col.B))
                : new SolidColorBrush(col);

            if (_activeTool == DrawTool.Rect)
            {
                var rect = new WpfRectangle { Stroke = stroke, StrokeThickness = strokeWidth, RadiusX = 2, RadiusY = 2 };
                Canvas.SetLeft(rect, start.X);
                Canvas.SetTop(rect, start.Y);
                AnnotationCanvas.Children.Add(rect);
                _currentAnnotation = new AnnotationRecord { Tool = DrawTool.Rect, Visual = rect, Start = start, End = start, Color = col, StrokeWidth = strokeWidth };
            }
            else if (_activeTool == DrawTool.Ellipse)
            {
                var ell = new WpfEllipse { Stroke = stroke, StrokeThickness = strokeWidth };
                Canvas.SetLeft(ell, start.X);
                Canvas.SetTop(ell, start.Y);
                AnnotationCanvas.Children.Add(ell);
                _currentAnnotation = new AnnotationRecord { Tool = DrawTool.Ellipse, Visual = ell, Start = start, End = start, Color = col, StrokeWidth = strokeWidth };
            }
            else if (_activeTool == DrawTool.Mosaic)
            {
                var box = new WpfRectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(180, 56, 189, 248)),
                    StrokeThickness = 1.5,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(40, 56, 189, 248))
                };
                Canvas.SetLeft(box, start.X);
                Canvas.SetTop(box, start.Y);
                AnnotationCanvas.Children.Add(box);
                _currentAnnotation = new AnnotationRecord { Tool = DrawTool.Mosaic, Visual = box, Start = start, End = start, Color = col, StrokeWidth = strokeWidth, MosaicBlur = _mosaicBlurMode };
            }
            else if (_activeTool == DrawTool.Arrow)
            {
                var path = new Path { Stroke = stroke, Fill = stroke, StrokeThickness = strokeWidth, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                AnnotationCanvas.Children.Add(path);
                _currentAnnotation = new AnnotationRecord { Tool = DrawTool.Arrow, Visual = path, Start = start, End = start, Color = col, StrokeWidth = strokeWidth };
            }
            else if (_activeTool == DrawTool.Brush || _activeTool == DrawTool.Highlighter)
            {
                var poly = new Polyline
                {
                    Stroke = stroke,
                    StrokeThickness = strokeWidth,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = _activeTool == DrawTool.Highlighter ? PenLineCap.Square : PenLineCap.Round,
                    StrokeEndLineCap = _activeTool == DrawTool.Highlighter ? PenLineCap.Square : PenLineCap.Round
                };
                poly.Points.Add(start);
                AnnotationCanvas.Children.Add(poly);
                _currentAnnotation = new AnnotationRecord { Tool = _activeTool, Visual = poly, Start = start, End = start, Color = col, StrokeWidth = strokeWidth };
                _currentAnnotation.Points.Add(start);
            }
        }

        private void UpdateDrawing(Point pos)
        {
            if (_currentAnnotation == null) return;
            pos = new Point(
                Math.Max(_selectionRect.Left, Math.Min(_selectionRect.Right, pos.X)),
                Math.Max(_selectionRect.Top, Math.Min(_selectionRect.Bottom, pos.Y)));
            _currentAnnotation.End = pos;

            if (_currentAnnotation.Tool == DrawTool.Rect ||
                _currentAnnotation.Tool == DrawTool.Ellipse ||
                _currentAnnotation.Tool == DrawTool.Mosaic)
            {
                if (_currentAnnotation.Visual is Shape shape)
                {
                    Canvas.SetLeft(shape, Math.Min(_currentAnnotation.Start.X, pos.X));
                    Canvas.SetTop(shape, Math.Min(_currentAnnotation.Start.Y, pos.Y));
                    shape.Width = Math.Abs(pos.X - _currentAnnotation.Start.X);
                    shape.Height = Math.Abs(pos.Y - _currentAnnotation.Start.Y);
                }
            }
            else if (_currentAnnotation.Tool == DrawTool.Arrow && _currentAnnotation.Visual is Path path)
            {
                path.Data = BuildArrowGeometry(_currentAnnotation.Start, pos, _currentAnnotation.StrokeWidth);
            }
            else if ((_currentAnnotation.Tool == DrawTool.Brush || _currentAnnotation.Tool == DrawTool.Highlighter) &&
                     _currentAnnotation.Visual is Polyline poly)
            {
                poly.Points.Add(pos);
                _currentAnnotation.Points.Add(pos);
            }
        }

        private static Geometry BuildArrowGeometry(Point start, Point end, double strokeWidth)
        {
            var group = new GeometryGroup();
            group.Children.Add(new LineGeometry(start, end));

            Vector dir = start - end;
            if (dir.Length > 4)
            {
                dir.Normalize();
                Vector perp = new Vector(-dir.Y, dir.X);
                double headLen = Math.Max(11, strokeWidth * 4.2);
                double headHalfW = Math.Max(5, strokeWidth * 2.0);
                Point p1 = end + dir * headLen + perp * headHalfW;
                Point p2 = end + dir * headLen - perp * headHalfW;
                var fig = new PathFigure { StartPoint = end, IsClosed = true };
                fig.Segments.Add(new LineSegment(p1, true));
                fig.Segments.Add(new LineSegment(p2, true));
                var head = new PathGeometry();
                head.Figures.Add(fig);
                group.Children.Add(head);
            }
            return group;
        }

        private void Handle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string tag && _hasSelection)
            {
                CommitActiveTextBox();
                SelectAnnotation(null);
                _dragAction = DragAction.Resizing;
                _resizeHandle = tag;
                _dragStart = e.GetPosition(OverlayCanvas);
                _dragStartRect = _selectionRect;
                ActionToolbar.Visibility = Visibility.Collapsed;
                DrawAttrToolbar.Visibility = Visibility.Collapsed;
                RootGrid.CaptureMouse();
                e.Handled = true;
            }
        }

        private void RootGrid_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(OverlayCanvas);

            if (_dragAction == DragAction.MovingAnnotation && _selectedAnnotation != null)
            {
                Vector delta = pos - _annDragAnchor;
                _annDragAnchor = pos;
                _selectedAnnotation.Start += delta;
                _selectedAnnotation.End += delta;
                for (int i = 0; i < _selectedAnnotation.Points.Count; i++)
                    _selectedAnnotation.Points[i] += delta;
                RefreshAnnotationVisual(_selectedAnnotation);
                UpdateSelectedHighlight();
                return;
            }

            if (_dragAction == DragAction.PendingCreateOrSelect)
            {
                if ((pos - _dragStart).Length >= 5.0)
                {
                    _dragAction = DragAction.Creating;
                    _hasSelection = true;
                    _selectionRect = new Rect(
                        Math.Min(_dragStart.X, pos.X),
                        Math.Min(_dragStart.Y, pos.Y),
                        Math.Abs(pos.X - _dragStart.X),
                        Math.Abs(pos.Y - _dragStart.Y));
                    UpdateSelectionVisuals();
                    UpdateMagnifier(pos);
                }
                return;
            }

            if (_dragAction == DragAction.Drawing)
            {
                UpdateDrawing(pos);
                return;
            }

            if (_dragAction == DragAction.Creating)
            {
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                double? ratio = shift ? 1.0 : AspectPresets[_aspectPresetIndex].Ratio;

                double dx = pos.X - _dragStart.X;
                double dy = pos.Y - _dragStart.Y;
                if (ratio.HasValue && ratio.Value > 0)
                {
                    double wAbs = Math.Abs(dx);
                    double hAbs = Math.Abs(dy);
                    if (wAbs / ratio.Value >= hAbs)
                        hAbs = wAbs / ratio.Value;
                    else
                        wAbs = hAbs * ratio.Value;
                    dx = dx >= 0 ? wAbs : -wAbs;
                    dy = dy >= 0 ? hAbs : -hAbs;
                }

                double endX = Math.Max(0, Math.Min(ActualWidth, _dragStart.X + dx));
                double endY = Math.Max(0, Math.Min(ActualHeight, _dragStart.Y + dy));
                double x = Math.Min(_dragStart.X, endX);
                double y = Math.Min(_dragStart.Y, endY);
                _selectionRect = new Rect(x, y, Math.Max(0, Math.Abs(endX - _dragStart.X)), Math.Max(0, Math.Abs(endY - _dragStart.Y)));
                UpdateSelectionVisuals();
                UpdateMagnifier(pos);
                return;
            }

            if (_dragAction == DragAction.Moving)
            {
                double dx = pos.X - _dragStart.X;
                double dy = pos.Y - _dragStart.Y;
                double nx = Math.Max(0, Math.Min(ActualWidth - _dragStartRect.Width, _dragStartRect.X + dx));
                double ny = Math.Max(0, Math.Min(ActualHeight - _dragStartRect.Height, _dragStartRect.Y + dy));
                _selectionRect = new Rect(nx, ny, _dragStartRect.Width, _dragStartRect.Height);
                UpdateSelectionVisuals();
                return;
            }

            if (_dragAction == DragAction.Resizing)
            {
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                double? ratio = shift ? 1.0 : AspectPresets[_aspectPresetIndex].Ratio;

                double dx = pos.X - _dragStart.X;
                double dy = pos.Y - _dragStart.Y;
                double l = _dragStartRect.Left;
                double t = _dragStartRect.Top;
                double r = _dragStartRect.Right;
                double b = _dragStartRect.Bottom;

                if (_resizeHandle.Contains("W")) l = Math.Min(r - 4, Math.Max(0, l + dx));
                if (_resizeHandle.Contains("E")) r = Math.Max(l + 4, Math.Min(ActualWidth, r + dx));
                if (_resizeHandle.Contains("N")) t = Math.Min(b - 4, Math.Max(0, t + dy));
                if (_resizeHandle.Contains("S")) b = Math.Max(t + 4, Math.Min(ActualHeight, b + dy));

                if (ratio.HasValue && ratio.Value > 0 && (_resizeHandle.Length == 2 || _resizeHandle == "E" || _resizeHandle == "W"))
                {
                    double targetH = (r - l) / ratio.Value;
                    if (_resizeHandle.Contains("N") && !_resizeHandle.Contains("S"))
                        t = Math.Max(0, b - targetH);
                    else
                        b = Math.Min(ActualHeight, t + targetH);
                }
                else if (ratio.HasValue && ratio.Value > 0 && (_resizeHandle == "N" || _resizeHandle == "S"))
                {
                    double targetW = (b - t) * ratio.Value;
                    r = Math.Min(ActualWidth, l + targetW);
                }

                _selectionRect = new Rect(l, t, r - l, b - t);
                UpdateSelectionVisuals();
                UpdateMagnifier(pos);
                return;
            }

            if (_hasSelection && _selectionRect.Contains(pos))
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                if ((_activeTool == DrawTool.None || ctrl) && FindAnnotationAt(pos) != null)
                {
                    RootGrid.Cursor = Cursors.Hand;
                }
                else
                {
                    RootGrid.Cursor = _activeTool switch
                    {
                        DrawTool.Text => Cursors.IBeam,
                        DrawTool.None => Cursors.SizeAll,
                        _ => Cursors.Pen
                    };
                }
                MagnifierPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                RootGrid.Cursor = _highContrastCrossCursor;
                if (!_hasSelection)
                {
                    UpdateHoverAutoDetect(pos);
                    UpdateMagnifier(pos);
                }
                else
                {
                    MagnifierPanel.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void UpdateHoverAutoDetect(Point pos)
        {
            if (_fullBitmap == null || ActualWidth <= 0 || ActualHeight <= 0 || _topWindows.Count == 0)
                return;

            _lastHoverPos = pos;
            double scaleX = _fullBitmap.Width / ActualWidth;
            double scaleY = _fullBitmap.Height / ActualHeight;
            int physX = _virtualBounds.Left + (int)Math.Round(pos.X * scaleX);
            int physY = _virtualBounds.Top + (int)Math.Round(pos.Y * scaleY);

            var prevSelectedBounds = (_detectDepthIndex >= 0 && _detectDepthIndex < _currentHierarchy.Count)
                ? _currentHierarchy[_detectDepthIndex].BoundsPhys
                : Rectangle.Empty;

            var hierarchy = SnipCaptureHelper.FindHierarchyAtPoint(physX, physY, _topWindows, _controlCache, out IntPtr topHwnd);
            _currentHierarchy = hierarchy;

            if (topHwnd != IntPtr.Zero && !_controlCache.ContainsKey(topHwnd) && !_loadingHwnds.Contains(topHwnd))
            {
                _loadingHwnds.Add(topHwnd);
                var winRect = hierarchy.Count > 0 ? hierarchy[0].BoundsPhys : Rectangle.Empty;
                Task.Run(() =>
                {
                    var items = SnipCaptureHelper.CollectControlRectsForWindow(topHwnd, winRect);
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        _controlCache[topHwnd] = items;
                        if (!_hasSelection && _dragAction == DragAction.None)
                            UpdateHoverAutoDetect(_lastHoverPos);
                    }));
                });
            }

            if (hierarchy.Count == 0)
            {
                _hasHoverDetect = false;
                _lastHoveredHwnd = IntPtr.Zero;
                _detectDepthIndex = -1;
                UpdateAutoDetectVisuals();
                return;
            }

            if (topHwnd != _lastHoveredHwnd || _detectDepthIndex < 0 || _detectDepthIndex >= hierarchy.Count ||
                !prevSelectedBounds.Contains(physX, physY))
            {
                _lastHoveredHwnd = topHwnd;
                _detectDepthIndex = hierarchy.Count - 1;
            }

            ApplyDetectedIndex(_detectDepthIndex);
        }

        private void ApplyDetectedIndex(int idx)
        {
            if (_fullBitmap == null || ActualWidth <= 0 || ActualHeight <= 0 || idx < 0 || idx >= _currentHierarchy.Count)
            {
                _hasHoverDetect = false;
                UpdateAutoDetectVisuals();
                return;
            }

            var phys = _currentHierarchy[idx].BoundsPhys;
            double scaleX = ActualWidth / _fullBitmap.Width;
            double scaleY = ActualHeight / _fullBitmap.Height;

            double x = Math.Max(0, (phys.Left - _virtualBounds.Left) * scaleX);
            double y = Math.Max(0, (phys.Top - _virtualBounds.Top) * scaleY);
            double r = Math.Min(ActualWidth, (phys.Right - _virtualBounds.Left) * scaleX);
            double b = Math.Min(ActualHeight, (phys.Bottom - _virtualBounds.Top) * scaleY);

            if (r - x < 6 || b - y < 6)
            {
                _hasHoverDetect = false;
                UpdateAutoDetectVisuals();
                return;
            }

            _hoveredDetectRect = new Rect(x, y, r - x, b - y);
            _hasHoverDetect = true;
            UpdateAutoDetectVisuals();
        }

        private void UpdateAutoDetectVisuals()
        {
            UpdateMask();
            if (!_hasHoverDetect || _hasSelection)
            {
                AutoDetectBorder.Visibility = Visibility.Collapsed;
                if (!_hasSelection) SizeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            AutoDetectBorder.Visibility = Visibility.Visible;
            Canvas.SetLeft(AutoDetectBorder, _hoveredDetectRect.X);
            Canvas.SetTop(AutoDetectBorder, _hoveredDetectRect.Y);
            AutoDetectBorder.Width = _hoveredDetectRect.Width;
            AutoDetectBorder.Height = _hoveredDetectRect.Height;

            if (_detectDepthIndex >= 0 && _detectDepthIndex < _currentHierarchy.Count)
            {
                var phys = _currentHierarchy[_detectDepthIndex].BoundsPhys;
                string depthHint = _currentHierarchy.Count > 1 ? $" · 层级 {_detectDepthIndex + 1}/{_currentHierarchy.Count}" : "";
                SizeBadgeText.Text = $"{phys.Width} × {phys.Height}{depthHint}";
                SizeBadge.Visibility = Visibility.Visible;
                double badgeTop = _hoveredDetectRect.Top >= 28 ? _hoveredDetectRect.Top - 26 : _hoveredDetectRect.Top + 4;
                Canvas.SetLeft(SizeBadge, Math.Max(4, _hoveredDetectRect.Left));
                Canvas.SetTop(SizeBadge, badgeTop);
            }
        }

        private void RootGrid_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_hasSelection && _dragAction == DragAction.None && _currentHierarchy.Count > 1)
            {
                if (e.Delta > 0)
                    _detectDepthIndex = Math.Max(0, _detectDepthIndex - 1);
                else if (e.Delta < 0)
                    _detectDepthIndex = Math.Min(_currentHierarchy.Count - 1, _detectDepthIndex + 1);

                ApplyDetectedIndex(_detectDepthIndex);
                e.Handled = true;
                return;
            }

            if (_hasSelection && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                double nextRadius = e.Delta > 0 ? _cornerRadius + 4 : _cornerRadius - 4;
                SetCornerRadius(nextRadius);
                e.Handled = true;
                return;
            }

            if (_hasSelection && (_activeTool != DrawTool.None || _selectedAnnotation != null))
            {
                int next = e.Delta > 0 ? _sizeLevel + 1 : _sizeLevel - 1;
                SetSizeLevel(next);
                e.Handled = true;
            }
        }

        private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_dragAction == DragAction.None) return;

            RootGrid.ReleaseMouseCapture();
            var finishedAction = _dragAction;
            _dragAction = DragAction.None;
            MagnifierPanel.Visibility = Visibility.Collapsed;

            if (finishedAction == DragAction.MovingAnnotation && _selectedAnnotation != null)
            {
                bool moved = (e.GetPosition(OverlayCanvas) - _dragStart).Length >= 2.0;
                if (moved && _selectedAnnotation.Tool == DrawTool.Mosaic)
                {
                    RegenerateMosaicBitmap(_selectedAnnotation);
                    RefreshAnnotationVisual(_selectedAnnotation);
                }

                if (_isDuplicateDragging)
                {
                    PushAndCommitAction(new AddAnnotationAction(this, _selectedAnnotation));
                    _isDuplicateDragging = false;
                }
                else if (moved && _annPreEditSnapshot != null)
                {
                    var after = AnnotationStateSnapshot.Capture(_selectedAnnotation);
                    PushAndCommitAction(new EditAnnotationAction(this, _selectedAnnotation, _annPreEditSnapshot, after));
                }
                _annPreEditSnapshot = null;
                UpdateSelectedHighlight();
                return;
            }

            if (finishedAction == DragAction.PendingCreateOrSelect)
            {
                if (!_pendingAutoDetectRect.IsEmpty && _pendingAutoDetectRect.Width >= 8 && _pendingAutoDetectRect.Height >= 8)
                {
                    _hasSelection = true;
                    _selectionRect = _pendingAutoDetectRect;
                    UpdateSelectionVisuals();
                    if (_mode == SnipOverlayMode.OcrTranslate)
                    {
                        ExecuteOcrTranslate();
                        return;
                    }
                    ShowActionToolbar();
                }
                else
                {
                    _hasSelection = false;
                    UpdateHoverAutoDetect(e.GetPosition(OverlayCanvas));
                }
                return;
            }

            if (finishedAction == DragAction.Drawing)
            {
                if (_currentAnnotation != null)
                {
                    if (_currentAnnotation.Tool == DrawTool.Mosaic)
                    {
                        FinalizeMosaicAnnotation(_currentAnnotation);
                    }
                    else
                    {
                        AnnotationCanvas.Children.Remove(_currentAnnotation.Visual);
                        var cmd = new AddAnnotationAction(this, _currentAnnotation);
                        cmd.Apply();
                        PushAndCommitAction(cmd);
                    }
                    _currentAnnotation = null;
                }
                return;
            }

            if (_selectionRect.Width < 4 || _selectionRect.Height < 4)
            {
                _hasSelection = false;
                UpdateSelectionVisuals();
                return;
            }

            if (_mode == SnipOverlayMode.OcrTranslate && finishedAction == DragAction.Creating)
            {
                ExecuteOcrTranslate();
                return;
            }

            ShowActionToolbar();
            UpdateAttributeToolbarState();
        }

        private void FinalizeMosaicAnnotation(AnnotationRecord rec)
        {
            AnnotationCanvas.Children.Remove(rec.Visual);

            double x = Math.Min(rec.Start.X, rec.End.X);
            double y = Math.Min(rec.Start.Y, rec.End.Y);
            double w = Math.Abs(rec.End.X - rec.Start.X);
            double h = Math.Abs(rec.End.Y - rec.Start.Y);
            if (_fullBitmap == null || w < 4 || h < 4 || ActualWidth <= 0 || ActualHeight <= 0)
                return;

            rec.Start = new Point(x, y);
            rec.End = new Point(x + w, y + h);
            RegenerateMosaicBitmap(rec);
            if (rec.MosaicBitmap == null) return;

            var imgControl = new WpfImage
            {
                Source = PinWindow.ConvertToBitmapSource(rec.MosaicBitmap),
                Width = w,
                Height = h,
                Stretch = Stretch.Fill
            };
            RenderOptions.SetBitmapScalingMode(imgControl, BitmapScalingMode.NearestNeighbor);
            rec.Visual = imgControl;

            var cmd = new AddAnnotationAction(this, rec);
            cmd.Apply();
            PushAndCommitAction(cmd);
        }

        private void RootGrid_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_activeTextBox != null)
            {
                CancelActiveTextBox();
                e.Handled = true;
                return;
            }

            if (_selectedAnnotation != null)
            {
                SelectAnnotation(null);
                e.Handled = true;
                return;
            }

            if (_hasSelection)
            {
                ClearAnnotations();
                _hasSelection = false;
                _dragAction = DragAction.None;
                ActionToolbar.Visibility = Visibility.Collapsed;
                RootGrid.Cursor = _highContrastCrossCursor;
                UpdateSelectionVisuals();
                UpdateHoverAutoDetect(e.GetPosition(OverlayCanvas));
                e.Handled = true;
            }
            else
            {
                Close();
            }
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (_activeTextBox != null || SizeEditPopup.Visibility == Visibility.Visible)
                return;

            if (e.Key == Key.Escape)
            {
                if (_selectedAnnotation != null)
                {
                    SelectAnnotation(null);
                    e.Handled = true;
                    return;
                }
                Close();
                e.Handled = true;
                return;
            }

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (ctrl && e.Key == Key.Z)
            {
                if (shift) RedoLastAnnotation();
                else UndoLastAnnotation();
                e.Handled = true;
                return;
            }

            if (ctrl && e.Key == Key.Y)
            {
                RedoLastAnnotation();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F5)
            {
                _ = RefreshCaptureAsync(ctrl ? 3000 : 120);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.OemComma)
            {
                NavigateHistory(-1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.OemPeriod)
            {
                NavigateHistory(1);
                e.Handled = true;
                return;
            }

            if ((e.Key == Key.Delete || e.Key == Key.Back) && _selectedAnnotation != null)
            {
                DeleteSelectedAnnotation();
                e.Handled = true;
                return;
            }

            if (!_hasSelection && e.Key == Key.C && !ctrl)
            {
                try { System.Windows.Clipboard.SetText(_currentHexColor); } catch { }
                e.Handled = true;
                return;
            }

            if (!_hasSelection || _selectionRect.Width < 4 || _selectionRect.Height < 4) return;

            if (e.Key == Key.F2)
            {
                OpenSizeEditor();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.A && !ctrl)
            {
                CycleAspectLock();
                e.Handled = true;
                return;
            }

            if (ctrl && alt && e.Key == Key.C)
            {
                ExecuteCopyAsFile();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter || (ctrl && e.Key == Key.C))
            {
                ExecuteCopy();
                e.Handled = true;
            }
            else if (e.Key == Key.P)
            {
                ExecutePin();
                e.Handled = true;
            }
            else if (e.Key == Key.Q)
            {
                ExecuteQrDecode();
                e.Handled = true;
            }
            else if (e.Key == Key.E && !ctrl && !alt)
            {
                ExecuteQuickExtract(openPinOverlay: !shift);
                e.Handled = true;
            }
            else if (e.Key == Key.R)
            {
                CycleCornerRadius();
                e.Handled = true;
            }
            else if (e.Key == Key.T)
            {
                ExecuteOcrTranslate();
                e.Handled = true;
            }
            else if (e.Key == Key.B)
            {
                ExecuteDirectBackfill();
                e.Handled = true;
            }
            else if (e.Key == Key.S)
            {
                ExecuteSave();
                e.Handled = true;
            }
            else if (e.Key == Key.OemOpenBrackets)
            {
                SetSizeLevel(_sizeLevel - 1);
                e.Handled = true;
            }
            else if (e.Key == Key.OemCloseBrackets)
            {
                SetSizeLevel(_sizeLevel + 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Left || e.Key == Key.Right || e.Key == Key.Up || e.Key == Key.Down)
            {
                double dx = e.Key == Key.Left ? -1 : (e.Key == Key.Right ? 1 : 0);
                double dy = e.Key == Key.Up ? -1 : (e.Key == Key.Down ? 1 : 0);
                if (shift)
                {
                    _selectionRect = new Rect(
                        _selectionRect.X,
                        _selectionRect.Y,
                        Math.Max(4, Math.Min(ActualWidth - _selectionRect.X, _selectionRect.Width + dx)),
                        Math.Max(4, Math.Min(ActualHeight - _selectionRect.Y, _selectionRect.Height + dy)));
                }
                else
                {
                    _selectionRect = new Rect(
                        Math.Max(0, Math.Min(ActualWidth - _selectionRect.Width, _selectionRect.X + dx)),
                        Math.Max(0, Math.Min(ActualHeight - _selectionRect.Height, _selectionRect.Y + dy)),
                        _selectionRect.Width,
                        _selectionRect.Height);
                }
                UpdateSelectionVisuals();
                PositionToolbar();
                e.Handled = true;
            }
        }

        private void UpdateSelectionVisuals()
        {
            UpdateMask();

            if (!_hasSelection || _selectionRect.Width < 1 || _selectionRect.Height < 1)
            {
                SelectionBorder.Visibility = Visibility.Collapsed;
                SizeBadge.Visibility = Visibility.Collapsed;
                SetHandlesVisibility(Visibility.Collapsed);
                return;
            }

            AutoDetectBorder.Visibility = Visibility.Collapsed;
            SelectionBorder.Visibility = Visibility.Visible;
            Canvas.SetLeft(SelectionBorder, _selectionRect.X);
            Canvas.SetTop(SelectionBorder, _selectionRect.Y);
            SelectionBorder.Width = _selectionRect.Width;
            SelectionBorder.Height = _selectionRect.Height;
            double clampedCorner = Math.Min(_cornerRadius, Math.Min(_selectionRect.Width, _selectionRect.Height) * 0.5);
            SelectionBorder.RadiusX = clampedCorner;
            SelectionBorder.RadiusY = clampedCorner;

            var pxRect = GetPhysicalCropRect();
            string cornerNote = _cornerRadius > 0.5 ? $" · 圆角 {(int)Math.Round(_cornerRadius)}" : "";
            SizeBadgeText.Text = $"{pxRect.Width} × {pxRect.Height}{cornerNote}";
            SizeBadge.Visibility = Visibility.Visible;
            double canvasW = OverlayCanvas.ActualWidth > 0 ? OverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : Width);
            SizeBadge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double badgeW = SizeBadge.DesiredSize.Width > 0 ? SizeBadge.DesiredSize.Width : 120;
            double badgeTop = _selectionRect.Top >= 28 ? _selectionRect.Top - 26 : _selectionRect.Top + 4;
            double badgeLeft = Math.Max(4, Math.Min(canvasW - badgeW - 4, _selectionRect.Left));
            Canvas.SetLeft(SizeBadge, badgeLeft);
            Canvas.SetTop(SizeBadge, badgeTop);

            PositionHandle(HandleNW, _selectionRect.Left - 4, _selectionRect.Top - 4);
            PositionHandle(HandleN,  _selectionRect.Left + _selectionRect.Width / 2 - 4, _selectionRect.Top - 4);
            PositionHandle(HandleNE, _selectionRect.Right - 4, _selectionRect.Top - 4);
            PositionHandle(HandleW,  _selectionRect.Left - 4, _selectionRect.Top + _selectionRect.Height / 2 - 4);
            PositionHandle(HandleE,  _selectionRect.Right - 4, _selectionRect.Top + _selectionRect.Height / 2 - 4);
            PositionHandle(HandleSW, _selectionRect.Left - 4, _selectionRect.Bottom - 4);
            PositionHandle(HandleS,  _selectionRect.Left + _selectionRect.Width / 2 - 4, _selectionRect.Bottom - 4);
            PositionHandle(HandleSE, _selectionRect.Right - 4, _selectionRect.Bottom - 4);
            SetHandlesVisibility(Visibility.Visible);
        }

        private static void PositionHandle(FrameworkElement handle, double left, double top)
        {
            Canvas.SetLeft(handle, left);
            Canvas.SetTop(handle, top);
        }

        private void SetHandlesVisibility(Visibility v)
        {
            HandleNW.Visibility = v;
            HandleN.Visibility = v;
            HandleNE.Visibility = v;
            HandleW.Visibility = v;
            HandleE.Visibility = v;
            HandleSW.Visibility = v;
            HandleS.Visibility = v;
            HandleSE.Visibility = v;
        }

        private void UpdateMask()
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double h = ActualHeight > 0 ? ActualHeight : Height;
            var outer = new RectangleGeometry(new Rect(0, 0, w, h));

            if (_hasSelection && _selectionRect.Width > 0 && _selectionRect.Height > 0)
            {
                double cr = Math.Min(_cornerRadius, Math.Min(_selectionRect.Width, _selectionRect.Height) * 0.5);
                MaskPath.Data = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    outer,
                    new RectangleGeometry(_selectionRect, cr, cr));
            }
            else if (!_hasSelection && _hasHoverDetect && _hoveredDetectRect.Width > 0 && _hoveredDetectRect.Height > 0)
            {
                MaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, new RectangleGeometry(_hoveredDetectRect));
            }
            else
            {
                MaskPath.Data = outer;
            }
        }

        private void ShowActionToolbar()
        {
            ActionToolbar.Visibility = Visibility.Visible;
            PositionToolbar();
        }

        private Rect GetActiveMonitorDipBounds(Rect anchorRect)
        {
            double canvasW = OverlayCanvas.ActualWidth > 0 ? OverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : Width);
            double canvasH = OverlayCanvas.ActualHeight > 0 ? OverlayCanvas.ActualHeight : (ActualHeight > 0 ? ActualHeight : Height);
            if (canvasW <= 0) canvasW = SystemParameters.PrimaryScreenWidth;
            if (canvasH <= 0) canvasH = SystemParameters.PrimaryScreenHeight;

            Rect fullDip = new Rect(0, 0, canvasW, canvasH);
            if (_fullBitmap == null || _fullBitmap.Width <= 0 || _fullBitmap.Height <= 0 || _virtualBounds.Width <= 0 || _virtualBounds.Height <= 0)
                return fullDip;

            double scaleX = _fullBitmap.Width / canvasW;
            double scaleY = _fullBitmap.Height / canvasH;
            int probeX = _virtualBounds.Left + (int)Math.Round(Math.Max(0, Math.Min(canvasW - 1, anchorRect.Right - 4)) * scaleX);
            int probeY = _virtualBounds.Top + (int)Math.Round(Math.Max(0, Math.Min(canvasH - 1, anchorRect.Bottom - 4)) * scaleY);

            try
            {
                var scr = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(probeX, probeY));
                var sb = scr.Bounds;
                double left = Math.Max(0, (sb.Left - _virtualBounds.Left) / scaleX);
                double top = Math.Max(0, (sb.Top - _virtualBounds.Top) / scaleY);
                double right = Math.Min(canvasW, (sb.Right - _virtualBounds.Left) / scaleX);
                double bottom = Math.Min(canvasH, (sb.Bottom - _virtualBounds.Top) / scaleY);
                if (right - left >= 200 && bottom - top >= 120)
                    return new Rect(left, top, right - left, bottom - top);
            }
            catch
            {
                // Fallback to full overlay bounds
            }

            return fullDip;
        }

        private void PositionToolbar()
        {
            Rect mon = GetActiveMonitorDipBounds(_selectionRect);
            double maxTbWidth = Math.Max(220, mon.Width - 12);

            ActionToolbar.MaxWidth = maxTbWidth;
            ActionToolbar.InvalidateMeasure();
            ActionToolbar.Measure(new System.Windows.Size(maxTbWidth, double.PositiveInfinity));
            ActionToolbar.UpdateLayout();

            double tbW = ActionToolbar.ActualWidth > 0
                ? ActionToolbar.ActualWidth
                : (ActionToolbar.DesiredSize.Width > 0 ? ActionToolbar.DesiredSize.Width : Math.Min(maxTbWidth, 900));
            double tbH = ActionToolbar.ActualHeight > 0
                ? ActionToolbar.ActualHeight
                : (ActionToolbar.DesiredSize.Height > 0 ? ActionToolbar.DesiredSize.Height : 44);
            tbW = Math.Min(tbW, maxTbWidth);

            double minLeft = mon.Left + 4;
            double maxLeft = Math.Max(minLeft, mon.Right - tbW - 4);
            double left = Math.Max(minLeft, Math.Min(maxLeft, _selectionRect.Right - tbW));

            double top;
            if (_selectionRect.Bottom + 8 + tbH <= mon.Bottom - 4)
            {
                top = _selectionRect.Bottom + 8;
            }
            else if (_selectionRect.Top - 8 - tbH >= mon.Top + 4)
            {
                top = _selectionRect.Top - 8 - tbH;
            }
            else
            {
                // 选区上下拉满屏幕时贴底内嵌摆放，避免遮挡左上角 SizeBadge 且保持可点击
                top = Math.Max(mon.Top + 4, mon.Bottom - tbH - 8);
            }

            Canvas.SetLeft(ActionToolbar, left);
            Canvas.SetTop(ActionToolbar, top);

            if (DrawAttrToolbar.Visibility == Visibility.Visible)
            {
                DrawAttrToolbar.MaxWidth = maxTbWidth;
                DrawAttrToolbar.InvalidateMeasure();
                DrawAttrToolbar.Measure(new System.Windows.Size(maxTbWidth, double.PositiveInfinity));
                DrawAttrToolbar.UpdateLayout();

                double attrW = DrawAttrToolbar.ActualWidth > 0
                    ? DrawAttrToolbar.ActualWidth
                    : (DrawAttrToolbar.DesiredSize.Width > 0 ? DrawAttrToolbar.DesiredSize.Width : Math.Min(maxTbWidth, 380));
                double attrH = DrawAttrToolbar.ActualHeight > 0
                    ? DrawAttrToolbar.ActualHeight
                    : (DrawAttrToolbar.DesiredSize.Height > 0 ? DrawAttrToolbar.DesiredSize.Height : 38);
                attrW = Math.Min(attrW, maxTbWidth);

                double attrMaxLeft = Math.Max(minLeft, mon.Right - attrW - 4);
                double attrLeft = Math.Max(minLeft, Math.Min(attrMaxLeft, left));
                double attrTop = (top + tbH + 6 + attrH <= mon.Bottom - 4)
                    ? top + tbH + 6
                    : Math.Max(mon.Top + 4, top - attrH - 6);
                Canvas.SetLeft(DrawAttrToolbar, attrLeft);
                Canvas.SetTop(DrawAttrToolbar, attrTop);
            }
        }

        private void UpdateMagnifier(Point pos)
        {
            if (_fullBitmap == null || _fullBitmapSource == null || ActualWidth <= 0 || ActualHeight <= 0)
                return;

            double scaleX = _fullBitmap.Width / ActualWidth;
            double scaleY = _fullBitmap.Height / ActualHeight;
            int px = Math.Max(0, Math.Min(_fullBitmap.Width - 1, (int)Math.Round(pos.X * scaleX)));
            int py = Math.Max(0, Math.Min(_fullBitmap.Height - 1, (int)Math.Round(pos.Y * scaleY)));

            var c = _fullBitmap.GetPixel(px, py);
            _currentHexColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            ColorSwatch.Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
            MagnifierCoordText.Text = $"({px + _virtualBounds.Left}, {py + _virtualBounds.Top})";
            MagnifierColorText.Text = _currentHexColor;

            int cropW = 15, cropH = 11;
            int sx = Math.Max(0, Math.Min(_fullBitmap.Width - cropW, px - cropW / 2));
            int sy = Math.Max(0, Math.Min(_fullBitmap.Height - cropH, py - cropH / 2));
            MagnifierImage.Source = new CroppedBitmap(_fullBitmapSource, new Int32Rect(sx, sy, cropW, cropH));

            double magW = 140, magH = 160;
            double left = pos.X + 18 + magW <= ActualWidth ? pos.X + 18 : pos.X - magW - 14;
            double top = pos.Y + 18 + magH <= ActualHeight ? pos.Y + 18 : pos.Y - magH - 14;
            Canvas.SetLeft(MagnifierPanel, Math.Max(4, left));
            Canvas.SetTop(MagnifierPanel, Math.Max(4, top));
            MagnifierPanel.Visibility = Visibility.Visible;
        }

        private Rectangle GetPhysicalCropRect()
        {
            if (_fullBitmap == null || ActualWidth <= 0 || ActualHeight <= 0)
                return Rectangle.Empty;

            double scaleX = _fullBitmap.Width / ActualWidth;
            double scaleY = _fullBitmap.Height / ActualHeight;

            int x = Math.Max(0, (int)Math.Round(_selectionRect.X * scaleX));
            int y = Math.Max(0, (int)Math.Round(_selectionRect.Y * scaleY));
            int w = Math.Max(1, (int)Math.Round(_selectionRect.Width * scaleX));
            int h = Math.Max(1, (int)Math.Round(_selectionRect.Height * scaleY));

            if (x + w > _fullBitmap.Width) w = _fullBitmap.Width - x;
            if (y + h > _fullBitmap.Height) h = _fullBitmap.Height - y;

            return new Rectangle(x, y, Math.Max(1, w), Math.Max(1, h));
        }

        private Bitmap? CropSelectedBitmap(bool includeAnnotations = true)
        {
            CommitActiveTextBox();
            if (_fullBitmap == null || !_hasSelection) return null;
            var rect = GetPhysicalCropRect();
            if (rect.Width <= 0 || rect.Height <= 0) return null;

            double scaleX = ActualWidth > 0 ? _fullBitmap.Width / ActualWidth : 1.0;
            double scaleY = ActualHeight > 0 ? _fullBitmap.Height / ActualHeight : 1.0;

            var bmp = _fullBitmap.Clone(rect, PixelFormat.Format32bppArgb);
            if (includeAnnotations && _records.Count > 0 && ActualWidth > 0 && ActualHeight > 0)
            {
                using var g = Graphics.FromImage(bmp);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                foreach (var ann in _records)
                {
                    if (ann.Tool != DrawTool.Mosaic || ann.MosaicBitmap == null) continue;
                    float mx = (float)((ann.Start.X - _selectionRect.X) * scaleX);
                    float my = (float)((ann.Start.Y - _selectionRect.Y) * scaleY);
                    float mw = (float)((ann.End.X - ann.Start.X) * scaleX);
                    float mh = (float)((ann.End.Y - ann.Start.Y) * scaleY);
                    g.DrawImage(ann.MosaicBitmap, new RectangleF(mx, my, mw, mh));
                }

                foreach (var ann in _records)
                {
                    if (ann.Tool == DrawTool.Mosaic) continue;

                    float x1 = (float)((ann.Start.X - _selectionRect.X) * scaleX);
                    float y1 = (float)((ann.Start.Y - _selectionRect.Y) * scaleY);
                    float x2 = (float)((ann.End.X - _selectionRect.X) * scaleX);
                    float y2 = (float)((ann.End.Y - _selectionRect.Y) * scaleY);
                    var gdiCol = System.Drawing.Color.FromArgb(
                        ann.Tool == DrawTool.Highlighter ? 110 : 255,
                        ann.Color.R, ann.Color.G, ann.Color.B);
                    float penW = (float)(ann.StrokeWidth * scaleX);

                    if (ann.Tool == DrawTool.Rect)
                    {
                        using var pen = new Pen(gdiCol, penW);
                        g.DrawRectangle(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                    }
                    else if (ann.Tool == DrawTool.Ellipse)
                    {
                        using var pen = new Pen(gdiCol, penW);
                        g.DrawEllipse(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                    }
                    else if (ann.Tool == DrawTool.Arrow)
                    {
                        using var arrowPen = new Pen(gdiCol, penW)
                        {
                            StartCap = LineCap.Round,
                            CustomEndCap = new AdjustableArrowCap(Math.Max(4f, penW * 1.6f), Math.Max(5f, penW * 2.1f))
                        };
                        g.DrawLine(arrowPen, x1, y1, x2, y2);
                    }
                    else if ((ann.Tool == DrawTool.Brush || ann.Tool == DrawTool.Highlighter) && ann.Points.Count > 1)
                    {
                        var pts = new PointF[ann.Points.Count];
                        for (int i = 0; i < ann.Points.Count; i++)
                        {
                            pts[i] = new PointF(
                                (float)((ann.Points[i].X - _selectionRect.X) * scaleX),
                                (float)((ann.Points[i].Y - _selectionRect.Y) * scaleY));
                        }
                        LineCap cap = ann.Tool == DrawTool.Highlighter ? LineCap.Square : LineCap.Round;
                        using var brushPen = new Pen(gdiCol, penW)
                        {
                            StartCap = cap,
                            EndCap = cap,
                            LineJoin = LineJoin.Round
                        };
                        g.DrawLines(brushPen, pts);
                    }
                    else if (ann.Tool == DrawTool.Text && !string.IsNullOrEmpty(ann.Text))
                    {
                        float maxW = Math.Max(40f, (float)((ann.End.X - ann.Start.X) * scaleX));
                        float pxFont = (float)(ann.StrokeWidth * scaleX);
                        using var font = new Font("Microsoft YaHei UI", pxFont, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel);
                        using var brush = new SolidBrush(gdiCol);
                        g.DrawString(ann.Text, font, brush, new RectangleF(x1, y1, maxW, bmp.Height - y1));
                    }
                    else if (ann.Tool == DrawTool.Step)
                    {
                        float rad = (float)(ann.StrokeWidth * scaleX);
                        using var bgBrush = new SolidBrush(gdiCol);
                        using var borderPen = new Pen(System.Drawing.Color.White, (float)(1.5 * scaleX));
                        var circleRect = new RectangleF(x1 - rad, y1 - rad, rad * 2, rad * 2);
                        g.FillEllipse(bgBrush, circleRect);
                        g.DrawEllipse(borderPen, circleRect);

                        System.Drawing.Color txtCol = (0.299 * gdiCol.R + 0.587 * gdiCol.G + 0.114 * gdiCol.B) > 170
                            ? System.Drawing.Color.FromArgb(15, 23, 42)
                            : System.Drawing.Color.White;
                        using var numFont = new Font("Microsoft YaHei UI", Math.Max(9f, rad * 1.15f), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                        using var numBrush = new SolidBrush(txtCol);
                        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString(ann.StepNumber.ToString(), numFont, numBrush, circleRect, sf);
                    }
                }
            }

            if (includeAnnotations && _cornerRadius > 0.5)
            {
                int radiusPx = (int)Math.Round(_cornerRadius * scaleX);
                var rounded = SnipCaptureHelper.CreateRoundedBitmap(bmp, radiusPx);
                bmp.Dispose();
                return rounded;
            }

            return bmp;
        }

        private void PinBtn_Click(object sender, RoutedEventArgs e) => ExecutePin();
        private void ExtractBtn_Click(object sender, RoutedEventArgs e) => ExecuteQuickExtract(openPinOverlay: true);
        private void ExtractPinBtn_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            ExecuteQuickExtract(openPinOverlay: false);
        }
        private void QrBtn_Click(object sender, RoutedEventArgs e) => ExecuteQrDecode();
        private void OcrBtn_Click(object sender, RoutedEventArgs e) => ExecuteOcrTranslate();
        private void BackfillBtn_Click(object sender, RoutedEventArgs e) => ExecuteDirectBackfill();
        private void CopyFileBtn_Click(object sender, RoutedEventArgs e) => ExecuteCopyAsFile();
        private void SaveBtn_Click(object sender, RoutedEventArgs e) => ExecuteSave();
        private void CopyBtn_Click(object sender, RoutedEventArgs e) => ExecuteCopy();
        private void CancelBtn_Click(object sender, RoutedEventArgs e) => Close();

        private void RecordCompletedSelection()
        {
            if (_hasSelection && _selectionRect.Width >= 4 && _selectionRect.Height >= 4)
                SnipHistoryManager.Record(_virtualBounds, _selectionRect, _cornerRadius);
        }

        private void ExecuteCopy()
        {
            RecordCompletedSelection();
            using var cropped = CropSelectedBitmap(true);
            if (cropped != null)
            {
                System.Windows.Clipboard.SetImage(PinWindow.ConvertToBitmapSource(cropped));
            }
            Close();
        }

        private void ExecuteCopyAsFile()
        {
            RecordCompletedSelection();
            using var cropped = CropSelectedBitmap(true);
            if (cropped != null)
            {
                SnipCaptureHelper.CopyBitmapAsFileDrop(cropped, "DDDSnap");
                HandyControl.Controls.Growl.SuccessGlobal("已复制图像文件，可直接 Ctrl+V 粘贴发送");
            }
            Close();
        }

        private void ExecuteQrDecode()
        {
            RecordCompletedSelection();
            using var cropped = CropSelectedBitmap(false);
            if (cropped == null)
            {
                Close();
                return;
            }

            var codes = SnipCaptureHelper.DecodeBarcodes(cropped);
            if (codes.Count == 0)
            {
                HandyControl.Controls.Growl.WarningGlobal("选区中未检测到二维码或条形码");
                return;
            }

            string joined = codes.Count == 1
                ? codes[0].Text
                : string.Join(Environment.NewLine, codes.ConvertAll(c => $"[{c.Format}] {c.Text}"));

            try { System.Windows.Clipboard.SetText(codes[0].Text); } catch { }

            double showLeft = Left + _selectionRect.Left;
            double showTop = Top + _selectionRect.Bottom + 8;
            Close();

            var pin = new PinWindow(joined, showLeft, showTop);
            pin.Show();
            pin.SetWorkingToast($"扫码成功 · 已复制 ({codes[0].Format})");
        }

        private async void ExecuteQuickExtract(bool openPinOverlay)
        {
            RecordCompletedSelection();
            var cropped = CropSelectedBitmap(false);
            if (cropped == null)
            {
                Close();
                return;
            }

            var pxRect = GetPhysicalCropRect();
            int physLeft = _virtualBounds.Left + pxRect.X;
            int physTop = _virtualBounds.Top + pxRect.Y;
            Close();

            if (openPinOverlay)
            {
                var pin = PinWindow.FromPhysicalBounds(cropped, physLeft, physTop, pxRect.Width, pxRect.Height, _cornerRadius);
                pin.Show();
                pin.StartTextExtractMode(copyAllOnly: false);
                return;
            }

            using (cropped)
            {
                var res = await QuickOcrService.ExtractAsync(cropped);
                if (res.Ok && !string.IsNullOrWhiteSpace(res.Text))
                {
                    try { System.Windows.Clipboard.SetText(res.Text); } catch { }
                    string preview = res.Text.Replace("\r", "").Replace("\n", " ");
                    if (preview.Length > 48)
                        preview = preview.Substring(0, 48) + "…";
                    HandyControl.Controls.Growl.SuccessGlobal($"{res.Message}\n{preview}");
                }
                else
                {
                    HandyControl.Controls.Growl.WarningGlobal(string.IsNullOrWhiteSpace(res.Message) ? "未检测到可提取文字" : res.Message);
                }
            }
        }

        private void ExecuteSave()
        {
            RecordCompletedSelection();
            using var cropped = CropSelectedBitmap(true);
            if (cropped != null)
            {
                PinWindow.SaveBitmapWithDialog(cropped, "DDDSnap");
            }
            Close();
        }

        private void ExecutePin()
        {
            RecordCompletedSelection();
            var cropped = CropSelectedBitmap(true);
            if (cropped == null)
            {
                Close();
                return;
            }

            var pxRect = GetPhysicalCropRect();
            int physLeft = _virtualBounds.Left + pxRect.X;
            int physTop = _virtualBounds.Top + pxRect.Y;
            double cornerDip = _cornerRadius;

            Close();

            var pinWin = PinWindow.FromPhysicalBounds(cropped, physLeft, physTop, pxRect.Width, pxRect.Height, cornerDip);
            pinWin.Show();
        }

        private void ExecuteOcrTranslate()
        {
            RecordCompletedSelection();
            var cropped = CropSelectedBitmap(false);
            if (cropped == null)
            {
                Close();
                return;
            }

            var pxRect = GetPhysicalCropRect();
            var physBounds = new Rectangle(_virtualBounds.Left + pxRect.X, _virtualBounds.Top + pxRect.Y, pxRect.Width, pxRect.Height);

            Close();
            GlobalOCRWindow.ShowAtCursor(cropped, physBounds);
        }

        private async void ExecuteDirectBackfill()
        {
            RecordCompletedSelection();
            var cropped = CropSelectedBitmap(false);
            if (cropped == null)
            {
                Close();
                return;
            }

            var pxRect = GetPhysicalCropRect();
            int physLeft = _virtualBounds.Left + pxRect.X;
            int physTop = _virtualBounds.Top + pxRect.Y;

            Close();

            var pin = PinWindow.FromPhysicalBounds(cropped, physLeft, physTop, pxRect.Width, pxRect.Height, _cornerRadius);
            pin.Show();
            pin.SetWorkingToast("正在回填…");

            var mode = ImageBackfillService.ParseMode(Common.appSettings.DesktopBackfillMode);
            if (mode == BackfillMode.Single)
                mode = BackfillMode.VlmMulti;

            var res = await ImageBackfillService.ExecuteAsync(
                cropped,
                mode,
                Common.appSettings.GlobalOCRLang,
                string.IsNullOrWhiteSpace(Common.UsingDstLang) ? "zh" : Common.UsingDstLang);

            if (res.Ok && res.RenderedBitmap != null)
            {
                pin.SetTranslatedOverlay(res.RenderedBitmap);
                pin.SetWorkingToast(res.Message);
            }
            else
            {
                HandyControl.Controls.Growl.WarningGlobal(res.Message);
            }
        }

        private void AspectLockBtn_Click(object sender, RoutedEventArgs e) => CycleAspectLock();

        private void CycleAspectLock()
        {
            _aspectPresetIndex = (_aspectPresetIndex + 1) % AspectPresets.Length;
            var preset = AspectPresets[_aspectPresetIndex];
            AspectLockText.Text = preset.Label;
            AspectLockBtn.IsChecked = preset.Ratio.HasValue;

            if (preset.Ratio.HasValue && _hasSelection && _selectionRect.Width >= 4)
            {
                double newH = Math.Max(4, _selectionRect.Width / preset.Ratio.Value);
                if (_selectionRect.Y + newH > ActualHeight)
                    newH = Math.Max(4, ActualHeight - _selectionRect.Y);
                double newW = Math.Max(4, newH * preset.Ratio.Value);
                _selectionRect = new Rect(_selectionRect.X, _selectionRect.Y, Math.Min(newW, ActualWidth - _selectionRect.X), newH);
                UpdateSelectionVisuals();
                PositionToolbar();
            }
        }

        private void RefreshSnipBtn_Click(object sender, RoutedEventArgs e) => _ = RefreshCaptureAsync(120);

        private void RefreshSnipDelayed_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            _ = RefreshCaptureAsync(3000);
        }

        private async Task RefreshCaptureAsync(int delayMs)
        {
            bool savedHasSel = _hasSelection;
            Rect savedSel = _selectionRect;

            if (delayMs >= 1000)
                HandyControl.Controls.Growl.InfoGlobal($"{delayMs / 1000} 秒后刷新截图，现在可悬停展开菜单…");

            Hide();
            await Task.Delay(Math.Max(100, delayMs));
            if (!_isActive) return;

            var newTopWindows = SnipCaptureHelper.SnapshotTopLevelWindows(Process.GetCurrentProcess().Id);
            var newBmp = ScreenCapture.GetVirtualScreen(out Rectangle newVBounds);
            var newSrc = PinWindow.ConvertToBitmapSource(newBmp);

            var oldBmp = _fullBitmap;
            _topWindows.Clear();
            _topWindows.AddRange(newTopWindows);
            _controlCache.Clear();
            _loadingHwnds.Clear();
            _virtualBounds = newVBounds;
            _fullBitmap = newBmp;
            _fullBitmapSource = newSrc;
            ScreenImage.Source = _fullBitmapSource;
            oldBmp?.Dispose();

            Show();
            Activate();

            if (savedHasSel && savedSel.Width >= 4 && savedSel.Height >= 4)
            {
                _hasSelection = true;
                _selectionRect = new Rect(
                    Math.Max(0, Math.Min(ActualWidth - 4, savedSel.X)),
                    Math.Max(0, Math.Min(ActualHeight - 4, savedSel.Y)),
                    Math.Min(savedSel.Width, ActualWidth),
                    Math.Min(savedSel.Height, ActualHeight));
                UpdateSelectionVisuals();
                ShowActionToolbar();
            }
        }

        private void HistoryPrevBtn_Click(object sender, RoutedEventArgs e) => NavigateHistory(-1);
        private void HistoryNextBtn_Click(object sender, RoutedEventArgs e) => NavigateHistory(1);

        private void NavigateHistory(int step)
        {
            int total = SnipHistoryManager.Count;
            if (total == 0)
            {
                HandyControl.Controls.Growl.InfoGlobal("暂无历史截图选区记录");
                return;
            }

            if (_historyCursor < 0 || _historyCursor > total)
                _historyCursor = total;

            int nextIdx = Math.Max(0, Math.Min(total - 1, _historyCursor + step));
            var entry = SnipHistoryManager.GetAt(nextIdx);
            if (entry == null) return;
            _historyCursor = nextIdx;

            ClearAnnotations();
            _hasSelection = true;
            double x = Math.Max(0, Math.Min(ActualWidth - 8, entry.SelectionDip.X));
            double y = Math.Max(0, Math.Min(ActualHeight - 8, entry.SelectionDip.Y));
            double w = Math.Max(8, Math.Min(ActualWidth - x, entry.SelectionDip.Width));
            double h = Math.Max(8, Math.Min(ActualHeight - y, entry.SelectionDip.Height));
            _selectionRect = new Rect(x, y, w, h);
            SetCornerRadius(entry.CornerRadius);
            ShowActionToolbar();
        }

        private void SizeBadge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_hasSelection) return;
            OpenSizeEditor();
            e.Handled = true;
        }

        private void OpenSizeEditor()
        {
            var pxRect = GetPhysicalCropRect();
            WidthInputBox.Text = pxRect.Width.ToString();
            HeightInputBox.Text = pxRect.Height.ToString();
            SizeEditPopup.Visibility = Visibility.Visible;
            SizeEditPopup.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double popW = SizeEditPopup.DesiredSize.Width > 0 ? SizeEditPopup.DesiredSize.Width : 260;
            double popH = SizeEditPopup.DesiredSize.Height > 0 ? SizeEditPopup.DesiredSize.Height : 40;
            Rect mon = GetActiveMonitorDipBounds(_selectionRect);
            double popLeft = Math.Max(mon.Left + 4, Math.Min(Math.Max(mon.Left + 4, mon.Right - popW - 4), Canvas.GetLeft(SizeBadge)));
            double popTop = Math.Max(mon.Top + 4, Math.Min(Math.Max(mon.Top + 4, mon.Bottom - popH - 4), Canvas.GetTop(SizeBadge)));
            Canvas.SetLeft(SizeEditPopup, popLeft);
            Canvas.SetTop(SizeEditPopup, popTop);
            Dispatcher.BeginInvoke((Action)(() =>
            {
                WidthInputBox.Focus();
                WidthInputBox.SelectAll();
            }));
        }

        private void SizeInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplySizeEdit();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                SizeEditPopup.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
        }

        private void ApplySizeEdit_Click(object sender, RoutedEventArgs e) => ApplySizeEdit();
        private void CancelSizeEdit_Click(object sender, RoutedEventArgs e) => SizeEditPopup.Visibility = Visibility.Collapsed;

        private void ApplySizeEdit()
        {
            SizeEditPopup.Visibility = Visibility.Collapsed;
            if (!_hasSelection || _fullBitmap == null || ActualWidth <= 0 || ActualHeight <= 0)
                return;

            if (!int.TryParse(WidthInputBox.Text.Trim(), out int wPx) || !int.TryParse(HeightInputBox.Text.Trim(), out int hPx))
                return;

            wPx = Math.Max(4, Math.Min(_fullBitmap.Width, wPx));
            hPx = Math.Max(4, Math.Min(_fullBitmap.Height, hPx));

            double scaleX = _fullBitmap.Width / ActualWidth;
            double scaleY = _fullBitmap.Height / ActualHeight;
            double wDip = Math.Min(ActualWidth - _selectionRect.X, wPx / scaleX);
            double hDip = Math.Min(ActualHeight - _selectionRect.Y, hPx / scaleY);

            _selectionRect = new Rect(_selectionRect.X, _selectionRect.Y, Math.Max(4, wDip), Math.Max(4, hDip));
            UpdateSelectionVisuals();
            PositionToolbar();
        }

        private bool IsToolbarOrInputElement(DependencyObject? dep)
        {
            while (dep != null)
            {
                if (dep == ActionToolbar || dep == DrawAttrToolbar || dep == _activeTextBox ||
                    dep == SizeBadge || dep == SizeEditPopup)
                    return true;
                dep = VisualTreeHelper.GetParent(dep);
            }
            return false;
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _isActive = false;
            var toDispose = new HashSet<Bitmap>();
            foreach (var r in _records)
                if (r.MosaicBitmap != null) toDispose.Add(r.MosaicBitmap);
            ClearAnnotations();
            foreach (var b in toDispose)
                b.Dispose();

            _fullBitmap?.Dispose();
            _fullBitmap = null;
            _fullBitmapSource = null;
        }

        /// <summary>
        /// 生成高对比度亮青/白双色十字准星光标（带深色描边，在压暗遮罩和浅色背景上都清晰可见）
        /// </summary>
        private static Cursor CreateHighContrastCrossCursor()
        {
            try
            {
                const int size = 32;
                const int hotX = 16;
                const int hotY = 16;

                using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    g.SmoothingMode = SmoothingMode.None;

                    using var outlinePen = new Pen(System.Drawing.Color.FromArgb(245, 15, 23, 42), 4f);
                    g.DrawLine(outlinePen, 2, hotY, 12, hotY);
                    g.DrawLine(outlinePen, 20, hotY, 30, hotY);
                    g.DrawLine(outlinePen, hotX, 2, hotX, 12);
                    g.DrawLine(outlinePen, hotX, 20, hotX, 30);

                    using var cyanPen = new Pen(System.Drawing.Color.FromArgb(255, 0, 229, 255), 2f);
                    g.DrawLine(cyanPen, 3, hotY, 12, hotY);
                    g.DrawLine(cyanPen, 20, hotY, 29, hotY);
                    g.DrawLine(cyanPen, hotX, 3, hotX, 12);
                    g.DrawLine(cyanPen, hotX, 20, hotX, 29);

                    bmp.SetPixel(hotX - 1, hotY - 1, System.Drawing.Color.FromArgb(240, 15, 23, 42));
                    bmp.SetPixel(hotX + 1, hotY - 1, System.Drawing.Color.FromArgb(240, 15, 23, 42));
                    bmp.SetPixel(hotX - 1, hotY + 1, System.Drawing.Color.FromArgb(240, 15, 23, 42));
                    bmp.SetPixel(hotX + 1, hotY + 1, System.Drawing.Color.FromArgb(240, 15, 23, 42));
                    bmp.SetPixel(hotX, hotY, System.Drawing.Color.White);
                }

                int andRowBytes = size / 8;
                byte[] andMask = new byte[andRowBytes * size];
                for (int y = 0; y < size; y++)
                {
                    int flippedY = size - 1 - y;
                    for (int x = 0; x < size; x++)
                    {
                        if (bmp.GetPixel(x, y).A == 0)
                            andMask[flippedY * andRowBytes + (x / 8)] |= (byte)(0x80 >> (x % 8));
                    }
                }

                var rect = new Rectangle(0, 0, size, size);
                BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                byte[] pixels = new byte[size * size * 4];
                try
                {
                    int stride = data.Stride;
                    for (int y = 0; y < size; y++)
                    {
                        IntPtr rowPtr = IntPtr.Add(data.Scan0, (size - 1 - y) * stride);
                        System.Runtime.InteropServices.Marshal.Copy(rowPtr, pixels, y * size * 4, size * 4);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                int imageSize = 40 + pixels.Length + andMask.Length;

                using var ms = new System.IO.MemoryStream(22 + imageSize);
                using (var bw = new System.IO.BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write((ushort)0);
                    bw.Write((ushort)2);
                    bw.Write((ushort)1);

                    bw.Write((byte)size);
                    bw.Write((byte)size);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((ushort)hotX);
                    bw.Write((ushort)hotY);
                    bw.Write(imageSize);
                    bw.Write(22);

                    bw.Write(40);
                    bw.Write(size);
                    bw.Write(size * 2);
                    bw.Write((ushort)1);
                    bw.Write((ushort)32);
                    bw.Write(0);
                    bw.Write(pixels.Length);
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);

                    bw.Write(pixels);
                    bw.Write(andMask);
                }

                ms.Position = 0;
                return new Cursor(ms);
            }
            catch
            {
                return Cursors.Cross;
            }
        }
    }
}
