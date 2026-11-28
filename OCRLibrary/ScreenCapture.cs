using System;
using System.Drawing;
using System.Windows.Forms;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace OCRLibrary
{
    public class ScreenCapture
    {
        /// <summary>
        /// 根据窗口HWND截取窗口
        /// </summary>
        /// <param name="handle"></param>
        /// <returns></returns>
        public static Bitmap GetWindowCapture(IntPtr handle)
        {
            // get te hDC of the target window
            HDC hdcSrc = PInvoke.GetWindowDC((HWND)handle);
            PInvoke.ShowWindow((HWND)handle, SHOW_WINDOW_CMD.SW_SHOWNA);
            // get the size
            PInvoke.GetWindowRect((HWND)handle, out RECT windowRect);
            int width = windowRect.right - windowRect.left;
            int height = windowRect.bottom - windowRect.top;
            // create a device context we can copy to
            HDC hdcDest = PInvoke.CreateCompatibleDC(hdcSrc);
            // create a bitmap we can copy it to,
            // using GetDeviceCaps to get the width/height
            HBITMAP hBitmap = PInvoke.CreateCompatibleBitmap(hdcSrc, width, height);
            // select the bitmap object
            HGDIOBJ hOld = PInvoke.SelectObject(hdcDest, hBitmap);
            // bitblt over
            PInvoke.BitBlt(hdcDest, 0, 0, width, height, hdcSrc, 0, 0, ROP_CODE.SRCCOPY | ROP_CODE.CAPTUREBLT);
            // restore selection
            PInvoke.SelectObject(hdcDest, hOld);
            // clean up
            PInvoke.DeleteDC(hdcDest);
            PInvoke.ReleaseDC((HWND)handle, hdcSrc);
            // get a .NET image object for it
            Bitmap img = Image.FromHbitmap(hBitmap);
            // free up the Bitmap object
            PInvoke.DeleteObject(hBitmap);
            return img;
        }

        /// <summary>
        /// 得到截图中的某个区域
        /// </summary>
        /// <param name="handle"></param>
        /// <param name="rec"></param>
        /// <param name="isAllWin">是否是全屏截屏</param>
        /// <returns></returns>
        public static Bitmap GetWindowRectCapture(IntPtr handle, Rectangle rec, bool isAllWin)
        {
            if (rec.Width == 0 || rec.Height == 0)
                return null;

            using (Bitmap img = isAllWin? GetAllWindow():GetWindowCapture(handle))
            {
                // 钳制到图像边界：窗口缩小后旧区域越界时，GDI+ 的 Clone 会抛
                // OutOfMemoryException（实为参数越界），这里先收缩矩形。
                rec.Intersect(new Rectangle(0, 0, img.Width, img.Height));
                if (rec.Width <= 0 || rec.Height <= 0)
                    return null;
                try { return img.Clone(rec, img.PixelFormat); }
                catch (OutOfMemoryException) { return null; } // 双保险，防外部构造的越界矩形
            }
        }

        /// <summary>
        /// 取窗口客户区尺寸（不含标题栏与 DWM 不可见边框），失败返回 Size.Empty
        /// </summary>
        /// <param name="handle">目标窗口句柄</param>
        public static Size GetClientSize(IntPtr handle)
        {
            if (handle != IntPtr.Zero && PInvoke.GetClientRect((HWND)handle, out RECT rc))
            {
                int w = rc.right - rc.left;
                int h = rc.bottom - rc.top;
                if (w > 0 && h > 0)
                    return new Size(w, h);
            }
            return Size.Empty;
        }

        /// <summary>
        /// 截取窗口客户区。DC 原点即客户区左上角，不含标题栏与 DWM 不可见边框，
        /// 缩放窗口时边缘不会产生固定像素的偏差。
        /// </summary>
        /// <param name="handle">目标窗口句柄</param>
        public static Bitmap GetWindowClientCapture(IntPtr handle)
        {
            HDC hdcSrc = PInvoke.GetDC((HWND)handle);
            if (hdcSrc == default)
                return null;

            PInvoke.GetClientRect((HWND)handle, out RECT rc);
            int width = rc.right - rc.left;
            int height = rc.bottom - rc.top;
            if (width <= 0 || height <= 0)
            {
                PInvoke.ReleaseDC((HWND)handle, hdcSrc);
                return null;
            }

            HDC hdcDest = PInvoke.CreateCompatibleDC(hdcSrc);
            HBITMAP hBitmap = PInvoke.CreateCompatibleBitmap(hdcSrc, width, height);
            HGDIOBJ hOld = PInvoke.SelectObject(hdcDest, hBitmap);
            PInvoke.BitBlt(hdcDest, 0, 0, width, height, hdcSrc, 0, 0, ROP_CODE.SRCCOPY | ROP_CODE.CAPTUREBLT);
            PInvoke.SelectObject(hdcDest, hOld);
            PInvoke.DeleteDC(hdcDest);
            PInvoke.ReleaseDC((HWND)handle, hdcSrc);

            Bitmap img = Image.FromHbitmap(hBitmap);
            PInvoke.DeleteObject(hBitmap);
            return img;
        }

        /// <summary>
        /// 获取全部显示器组成的虚拟桌面边界（物理像素）
        /// </summary>
        public static Rectangle GetVirtualScreenBounds()
        {
            return SystemInformation.VirtualScreen;
        }

        /// <summary>
        /// 截取全部显示器组成的虚拟桌面，并返回其虚拟桌面原点与尺寸
        /// </summary>
        public static Bitmap GetVirtualScreen(out Rectangle virtualBounds)
        {
            virtualBounds = SystemInformation.VirtualScreen;
            Bitmap bitmap = new Bitmap(virtualBounds.Width, virtualBounds.Height);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Black);
                foreach (var screen in Screen.AllScreens)
                {
                    var b = screen.Bounds;
                    graphics.CopyFromScreen(
                        b.Left,
                        b.Top,
                        b.Left - virtualBounds.Left,
                        b.Top - virtualBounds.Top,
                        b.Size);
                }
            }
            return bitmap;
        }

        /// <summary>
        /// 全屏截屏（多屏虚拟桌面）
        /// </summary>
        /// <returns></returns>
        public static Bitmap GetAllWindow()
        {
            return GetVirtualScreen(out _);
        }
    }
}
