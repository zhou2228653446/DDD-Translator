#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using ZXing;
using ZXing.Common;

namespace MisakaTranslator_WPF
{
    public sealed class DesktopElementRect
    {
        public IntPtr Hwnd { get; set; }
        public Rectangle BoundsPhys { get; set; }
        public string Label { get; set; } = "";
    }

    /// <summary>
    /// 截图增强辅助引擎：桌面窗口与 UI 控件层级识别、马赛克/高斯模糊滤镜、图像文件对象剪贴板写入
    /// </summary>
    public static class SnipCaptureHelper
    {
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        /// <summary>
        /// 按 Z-Order 从前景到背景快照所有可见顶层窗口矩形（物理像素）
        /// </summary>
        public static List<DesktopElementRect> SnapshotTopLevelWindows(int excludePid)
        {
            var result = new List<DesktopElementRect>();
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == (uint)excludePid)
                    return true;

                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TRANSPARENT) != 0)
                    return true;

                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                var cls = new StringBuilder(128);
                GetClassName(hwnd, cls, cls.Capacity);
                string clsName = cls.ToString();
                if (clsName == "Progman" || clsName == "WorkerW" || clsName == "Windows.UI.Core.CoreWindow")
                    return true;

                Rectangle rect = GetAccurateWindowRect(hwnd);
                if (rect.Width < 16 || rect.Height < 16)
                    return true;

                int len = GetWindowTextLength(hwnd);
                string title = "";
                if (len > 0)
                {
                    var sb = new StringBuilder(Math.Min(len + 1, 128));
                    GetWindowText(hwnd, sb, sb.Capacity);
                    title = sb.ToString();
                }

                result.Add(new DesktopElementRect
                {
                    Hwnd = hwnd,
                    BoundsPhys = rect,
                    Label = string.IsNullOrWhiteSpace(title) ? clsName : title
                });
                return true;
            }, IntPtr.Zero);

            return result;
        }

        private static Rectangle GetAccurateWindowRect(IntPtr hwnd)
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
            {
                int w = dwmRect.Right - dwmRect.Left;
                int h = dwmRect.Bottom - dwmRect.Top;
                if (w > 0 && h > 0)
                    return new Rectangle(dwmRect.Left, dwmRect.Top, w, h);
            }

            if (GetWindowRect(hwnd, out RECT r))
                return new Rectangle(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));

            return Rectangle.Empty;
        }

        /// <summary>
        /// 为指定顶层窗口收集内部子控件与 UIA 控件矩形（有节点数与时间上限保护，避免大页面卡顿）
        /// </summary>
        public static List<DesktopElementRect> CollectControlRectsForWindow(IntPtr hwnd, Rectangle windowBounds)
        {
            var items = new List<DesktopElementRect>();
            if (hwnd == IntPtr.Zero || windowBounds.Width < 16 || windowBounds.Height < 16)
                return items;

            // 1. 快速收集 Win32 原生子窗口控件
            EnumChildWindows(hwnd, (child, _) =>
            {
                if (!IsWindowVisible(child)) return true;
                var r = GetAccurateWindowRect(child);
                r.Intersect(windowBounds);
                if (r.Width >= 10 && r.Height >= 10 && items.Count < 160)
                {
                    items.Add(new DesktopElementRect { Hwnd = child, BoundsPhys = r });
                }
                return items.Count < 160;
            }, IntPtr.Zero);

            // 2. 使用 UI Automation 补充收集 WPF / Electron / 浏览器 / UWP 内部控件层级
            var sw = Stopwatch.StartNew();
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root != null)
                {
                    var walker = TreeWalker.ControlViewWalker;
                    var queue = new Queue<(AutomationElement El, int Depth)>();
                    queue.Enqueue((root, 0));

                    while (queue.Count > 0 && items.Count < 260 && sw.ElapsedMilliseconds < 130)
                    {
                        var (cur, depth) = queue.Dequeue();
                        if (depth > 0)
                        {
                            try
                            {
                                var br = cur.Current.BoundingRectangle;
                                if (!br.IsEmpty && br.Width >= 10 && br.Height >= 10 &&
                                    !double.IsInfinity(br.Width) && !double.IsInfinity(br.Height))
                                {
                                    var pr = new Rectangle(
                                        (int)Math.Round(br.X),
                                        (int)Math.Round(br.Y),
                                        (int)Math.Round(br.Width),
                                        (int)Math.Round(br.Height));
                                    pr.Intersect(windowBounds);
                                    if (pr.Width >= 10 && pr.Height >= 10)
                                    {
                                        items.Add(new DesktopElementRect { Hwnd = hwnd, BoundsPhys = pr });
                                    }
                                }
                            }
                            catch { }
                        }

                        if (depth >= 5) continue;

                        AutomationElement? childEl = null;
                        try { childEl = walker.GetFirstChild(cur); } catch { }
                        int siblingBudget = 0;
                        while (childEl != null && siblingBudget < 45 && sw.ElapsedMilliseconds < 130)
                        {
                            queue.Enqueue((childEl, depth + 1));
                            siblingBudget++;
                            try { childEl = walker.GetNextSibling(childEl); } catch { childEl = null; }
                        }
                    }
                }
            }
            catch
            {
                // 个别高权限或无 UIA 窗口降级仅用 Win32 子窗口结果
            }

            return items;
        }

        /// <summary>
        /// 计算当前物理坐标下从“最外层窗口 → 逐级父容器 → 最内层控件”的去重矩形列表
        /// </summary>
        public static List<DesktopElementRect> FindHierarchyAtPoint(
            int physX,
            int physY,
            IReadOnlyList<DesktopElementRect> topWindows,
            IReadOnlyDictionary<IntPtr, List<DesktopElementRect>> controlCache,
            out IntPtr hitTopHwnd)
        {
            hitTopHwnd = IntPtr.Zero;
            DesktopElementRect? topWin = null;
            for (int i = 0; i < topWindows.Count; i++)
            {
                if (topWindows[i].BoundsPhys.Contains(physX, physY))
                {
                    topWin = topWindows[i];
                    hitTopHwnd = topWin.Hwnd;
                    break;
                }
            }

            var hierarchy = new List<DesktopElementRect>();
            if (topWin == null) return hierarchy;

            hierarchy.Add(topWin);

            if (controlCache.TryGetValue(topWin.Hwnd, out var controls))
            {
                var matched = new List<DesktopElementRect>();
                for (int i = 0; i < controls.Count; i++)
                {
                    var c = controls[i];
                    if (c.BoundsPhys.Contains(physX, physY))
                        matched.Add(c);
                }

                // 按面积从大到小排列（顶层父容器 → 内层控件）
                matched.Sort((a, b) =>
                {
                    long areaA = (long)a.BoundsPhys.Width * a.BoundsPhys.Height;
                    long areaB = (long)b.BoundsPhys.Width * b.BoundsPhys.Height;
                    return areaB.CompareTo(areaA);
                });

                foreach (var m in matched)
                {
                    var prev = hierarchy[hierarchy.Count - 1].BoundsPhys;
                    // 合并几乎完全重合的壳层矩形
                    bool nearDuplicate =
                        Math.Abs(prev.X - m.BoundsPhys.X) <= 3 &&
                        Math.Abs(prev.Y - m.BoundsPhys.Y) <= 3 &&
                        Math.Abs(prev.Width - m.BoundsPhys.Width) <= 6 &&
                        Math.Abs(prev.Height - m.BoundsPhys.Height) <= 6;
                    if (!nearDuplicate)
                        hierarchy.Add(m);
                }
            }

            return hierarchy;
        }

        /// <summary>
        /// 对截图局部物理区域应用像素马赛克或平滑模糊，同时供预览图与导出图无损复用
        /// </summary>
        public static Bitmap? CreatePixelatedRegion(Bitmap source, Rectangle physRect, int strength, bool gaussianBlur)
        {
            if (source == null) return null;
            var imgBounds = new Rectangle(0, 0, source.Width, source.Height);
            var cropRect = physRect;
            cropRect.Intersect(imgBounds);
            if (cropRect.Width < 2 || cropRect.Height < 2)
                return null;

            var bmp = new Bitmap(cropRect.Width, cropRect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.DrawImage(source, new Rectangle(0, 0, cropRect.Width, cropRect.Height), cropRect, GraphicsUnit.Pixel);
            }

            int w = bmp.Width;
            int h = bmp.Height;
            var lockRect = new Rectangle(0, 0, w, h);
            BitmapData data = bmp.LockBits(lockRect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                byte[] buf = new byte[stride * h];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);

                if (!gaussianBlur)
                {
                    int block = Math.Max(4, Math.Min(42, strength));
                    for (int by = 0; by < h; by += block)
                    {
                        int yEnd = Math.Min(h, by + block);
                        for (int bx = 0; bx < w; bx += block)
                        {
                            int xEnd = Math.Min(w, bx + block);
                            long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                            int cnt = 0;
                            for (int y = by; y < yEnd; y++)
                            {
                                int rowOff = y * stride;
                                for (int x = bx; x < xEnd; x++)
                                {
                                    int idx = rowOff + x * 4;
                                    sumB += buf[idx];
                                    sumG += buf[idx + 1];
                                    sumR += buf[idx + 2];
                                    sumA += buf[idx + 3];
                                    cnt++;
                                }
                            }
                            if (cnt == 0) continue;
                            byte bAvg = (byte)(sumB / cnt);
                            byte gAvg = (byte)(sumG / cnt);
                            byte rAvg = (byte)(sumR / cnt);
                            byte aAvg = (byte)(sumA / cnt);
                            for (int y = by; y < yEnd; y++)
                            {
                                int rowOff = y * stride;
                                for (int x = bx; x < xEnd; x++)
                                {
                                    int idx = rowOff + x * 4;
                                    buf[idx] = bAvg;
                                    buf[idx + 1] = gAvg;
                                    buf[idx + 2] = rAvg;
                                    buf[idx + 3] = aAvg;
                                }
                            }
                        }
                    }
                }
                else
                {
                    // 3 次可分离盒式模糊近似高斯平滑，速度极快
                    int radius = Math.Max(2, Math.Min(22, strength / 2 + 2));
                    byte[] tmp = new byte[buf.Length];
                    for (int pass = 0; pass < 3; pass++)
                    {
                        BoxBlurHorizontal(buf, tmp, w, h, stride, radius);
                        BoxBlurVertical(tmp, buf, w, h, stride, radius);
                    }
                }

                Marshal.Copy(buf, 0, data.Scan0, buf.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            return bmp;
        }

        private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int stride, int radius)
        {
            int win = radius * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * stride;
                int sumB = 0, sumG = 0, sumR = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = k < 0 ? 0 : (k >= w ? w - 1 : k);
                    int idx = rowOff + sx * 4;
                    sumB += src[idx];
                    sumG += src[idx + 1];
                    sumR += src[idx + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int dstIdx = rowOff + x * 4;
                    dst[dstIdx] = (byte)(sumB / win);
                    dst[dstIdx + 1] = (byte)(sumG / win);
                    dst[dstIdx + 2] = (byte)(sumR / win);
                    dst[dstIdx + 3] = src[dstIdx + 3];

                    int outX = x - radius;
                    if (outX < 0) outX = 0;
                    int inX = x + radius + 1;
                    if (inX >= w) inX = w - 1;

                    int outIdx = rowOff + outX * 4;
                    int inIdx = rowOff + inX * 4;
                    sumB += src[inIdx] - src[outIdx];
                    sumG += src[inIdx + 1] - src[outIdx + 1];
                    sumR += src[inIdx + 2] - src[outIdx + 2];
                }
            }
        }

        private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int stride, int radius)
        {
            int win = radius * 2 + 1;
            for (int x = 0; x < w; x++)
            {
                int colOff = x * 4;
                int sumB = 0, sumG = 0, sumR = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = k < 0 ? 0 : (k >= h ? h - 1 : k);
                    int idx = sy * stride + colOff;
                    sumB += src[idx];
                    sumG += src[idx + 1];
                    sumR += src[idx + 2];
                }

                for (int y = 0; y < h; y++)
                {
                    int dstIdx = y * stride + colOff;
                    dst[dstIdx] = (byte)(sumB / win);
                    dst[dstIdx + 1] = (byte)(sumG / win);
                    dst[dstIdx + 2] = (byte)(sumR / win);
                    dst[dstIdx + 3] = src[dstIdx + 3];

                    int outY = y - radius;
                    if (outY < 0) outY = 0;
                    int inY = y + radius + 1;
                    if (inY >= h) inY = h - 1;

                    int outIdx = outY * stride + colOff;
                    int inIdx = inY * stride + colOff;
                    sumB += src[inIdx] - src[outIdx];
                    sumG += src[inIdx + 1] - src[outIdx + 1];
                    sumR += src[inIdx + 2] - src[outIdx + 2];
                }
            }
        }

        /// <summary>
        /// 生成带平滑抗锯齿透明圆角的 32bppArgb 位图
        /// </summary>
        public static Bitmap CreateRoundedBitmap(Bitmap source, int cornerRadiusPx)
        {
            if (cornerRadiusPx <= 0)
                return (Bitmap)source.Clone();

            int w = source.Width;
            int h = source.Height;
            int d = Math.Min(cornerRadiusPx * 2, Math.Min(w, h));
            if (d <= 1)
                return (Bitmap)source.Clone();

            var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                using var path = new GraphicsPath();
                path.AddArc(0, 0, d, d, 180, 90);
                path.AddArc(w - d, 0, d, d, 270, 90);
                path.AddArc(w - d, h - d, d, d, 0, 90);
                path.AddArc(0, h - d, d, d, 90, 90);
                path.CloseFigure();

                using var brush = new TextureBrush(source);
                g.FillPath(brush, path);
            }
            return result;
        }

        /// <summary>
        /// 识别图像中的二维码 / 条形码（支持反色、自动旋转与小尺寸 2x 放大重试）
        /// </summary>
        public static List<(string Format, string Text)> DecodeBarcodes(Bitmap source)
        {
            var results = new List<(string Format, string Text)>();
            if (source == null || source.Width < 8 || source.Height < 8)
                return results;

            var reader = new BarcodeReader
            {
                AutoRotate = true,
                TryInverted = true,
                Options = new DecodingOptions
                {
                    TryHarder = true
                }
            };

            void AppendDecoded(Result[]? raw)
            {
                if (raw == null) return;
                foreach (var item in raw)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Text)) continue;
                    string fmt = item.BarcodeFormat.ToString();
                    string txt = item.Text.Trim();
                    bool dup = false;
                    foreach (var existing in results)
                    {
                        if (existing.Text == txt && existing.Format == fmt) { dup = true; break; }
                    }
                    if (!dup) results.Add((fmt, txt));
                }
            }

            try
            {
                AppendDecoded(reader.DecodeMultiple(source));
                if (results.Count == 0)
                {
                    var single = reader.Decode(source);
                    if (single != null && !string.IsNullOrWhiteSpace(single.Text))
                        results.Add((single.BarcodeFormat.ToString(), single.Text.Trim()));
                }

                // 若图较小导致编码密度高而漏识，做一次锐利 2x 最近邻放大后重试
                if (results.Count == 0 && Math.Max(source.Width, source.Height) < 900)
                {
                    using var upscaled = new Bitmap(source.Width * 2, source.Height * 2, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(upscaled))
                    {
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.DrawImage(source, 0, 0, upscaled.Width, upscaled.Height);
                    }
                    AppendDecoded(reader.DecodeMultiple(upscaled));
                    if (results.Count == 0)
                    {
                        var singleUp = reader.Decode(upscaled);
                        if (singleUp != null && !string.IsNullOrWhiteSpace(singleUp.Text))
                            results.Add((singleUp.BarcodeFormat.ToString(), singleUp.Text.Trim()));
                    }
                }
            }
            catch
            {
                // 忽略异常码流导致的偶发解码失败
            }

            return results;
        }

        /// <summary>
        /// 将截图保存为临时 PNG 并以文件对象 (FileDrop) 写入系统剪贴板，便于聊天工具直接粘贴成文件发送
        /// </summary>
        public static string CopyBitmapAsFileDrop(Bitmap bmp, string prefix = "DDDSnap")
        {
            string dir = Path.Combine(Path.GetTempPath(), "DDDTranslator", "ClipFiles");
            Directory.CreateDirectory(dir);

            // 清理超过 24 小时的历史临时图片，避免堆积
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (var oldFile in Directory.GetFiles(dir, "*.png"))
                {
                    if (File.GetLastWriteTimeUtc(oldFile) < cutoff)
                        File.Delete(oldFile);
                }
            }
            catch { }

            string filePath = Path.Combine(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            bmp.Save(filePath, ImageFormat.Png);

            var drop = new StringCollection { filePath };
            var data = new System.Windows.DataObject();
            data.SetFileDropList(drop);

            Exception? lastErr = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(data, true);
                    return filePath;
                }
                catch (COMException ex)
                {
                    lastErr = ex;
                    System.Threading.Thread.Sleep(35);
                }
            }
            if (lastErr != null)
                throw lastErr;
            return filePath;
        }

        /// <summary>
        /// 检查当前前台焦点进程是否命中全局热键忽略列表（防止全屏游戏或特定软件内误触发截图）
        /// </summary>
        public static bool IsForegroundProcessIgnored(string? ignoreSpec)
        {
            if (string.IsNullOrWhiteSpace(ignoreSpec))
                return false;

            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == 0 || pid == (uint)Process.GetCurrentProcess().Id)
                    return false;

                using var proc = Process.GetProcessById((int)pid);
                string procName = (proc.ProcessName ?? "").Trim();
                if (string.IsNullOrEmpty(procName)) return false;

                var tokens = ignoreSpec!.Split(new[] { ';', ',', '|', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var raw in tokens)
                {
                    string item = raw.Trim();
                    if (item.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        item = item.Substring(0, item.Length - 4);
                    if (string.Equals(procName, item, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // 高权限或已退出进程直接放行
            }
            return false;
        }
    }
}
