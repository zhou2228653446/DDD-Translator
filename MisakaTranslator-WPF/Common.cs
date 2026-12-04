using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KeyboardMouseHookLibrary;
using OCRLibrary;
using SQLHelperLibrary;
using TextHookLibrary;
using TextRepairLibrary;

namespace MisakaTranslator_WPF
{
    public class Common
    {
        public static IAppSettings appSettings; //应用设置
        public static IRepeatRepairSettings repairSettings; //去重方法参数

        public static int transMode; //全局使用中的翻译模式 1=hook 2=ocr

        public static int GameID; //全局使用中的游戏ID(数据库)

        public static TextHookHandle textHooker; //全局使用中的Hook对象
        public static string UsingRepairFunc; //全局使用中的去重方法

        public static string UsingSrcLang; //全局使用中的源语言
        public static string UsingDstLang; //全局使用中的目标翻译语言

        public static OCREngine ocr; //全局使用中的OCR对象
        public static bool isAllWindowCap; //是否全屏截图
        public static IntPtr OCRWinHwnd; //全局的OCR的工作窗口
        public static HotKeyInfo UsingHotKey; //全局使用中的触发键信息
        public static int UsingOCRDelay; //全局使用中的OCR延时

        public static Window mainWin; //全局的主窗口对象

        public static GlobalHotKey GlobalOCRHotKey; //全局OCR热键

        public static SQLHelperLibrary.OCRProfile PendingOCRProfile; //OCR向导页间累积的档案，末页(语言页)统一落库

        /// <summary>
        /// 当前 Hook 会话的游戏档案快照（2026-09-11）。
        /// 用于游戏进程退出后按同样配置自动重挂，值为 null 表示当前不是从游戏库启动的 Hook 会话。
        /// </summary>
        public static SQLHelperLibrary.GameInfo CurrentHookGame;

        /// <summary>
        /// 导出Textractor历史记录，返回是否成功的结果
        /// </summary>
        /// <returns></returns>
        public static bool ExportTextractorHistory()
        {
            try
            {
                if (textHooker != null)
                {
                    FileStream fs = new FileStream("TextractorOutPutHistory.txt", FileMode.Create);
                    StreamWriter sw = new StreamWriter(fs);

                    //P3 诊断增强：导出时附带输出统计，便于排查「收不到文本」类问题
                    try
                    {
                        var (total, parsed, dispatched, dropped, idleSeconds) = textHooker.GetOutputStats();
                        sw.WriteLine($"===== 诊断统计 (总行数:{total} 解析:{parsed} 派发:{dispatched} 丢弃:{dropped} 距最后输出:{idleSeconds}s) =====");
                    }
                    catch { /* 旧版本程序集或统计不可用时不影响主导出 */ }

                    sw.WriteLine("=================以下是Textractor的历史输出记录================");
                    string[] history = textHooker.TextractorOutPutHistory.ToArray();
                    for (int i = 0; i < history.Length; i++)
                    {
                        sw.WriteLine(history[i]);
                    }

                    sw.Flush();
                    sw.Close();
                    fs.Close();

                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (System.NullReferenceException)
            {
                return false;
            }
        }

        /// <summary>
        /// 文本去重方法初始化
        /// </summary>
        public static void RepairFuncInit()
        {
            TextRepair.SingleWordRepeatTimes = repairSettings.SingleWordRepeatTimes;
            TextRepair.SentenceRepeatFindCharNum = repairSettings.SentenceRepeatFindCharNum;
            TextRepair.regexPattern = repairSettings.Regex;
            TextRepair.regexReplacement = repairSettings.Regex_Replace;
        }

        private static bool ShouldIgnoreGlobalHotkey()
            => SnipCaptureHelper.IsForegroundProcessIgnored(appSettings?.SnipIgnoreProcesses);

        /// <summary>
        /// 全局OCR（多屏框选并直接翻译）
        /// </summary>
        public static void GlobalOCR()
        {
            if (ShouldIgnoreGlobalHotkey()) return;
            SnipOverlayWindow.Launch(SnipOverlayMode.OcrTranslate);
        }

        /// <summary>
        /// 多屏截图（支持贴图 / 复制 / 保存 / OCR翻译）
        /// </summary>
        public static void StartSnip()
        {
            if (ShouldIgnoreGlobalHotkey()) return;
            SnipOverlayWindow.Launch(SnipOverlayMode.Snip);
        }

        /// <summary>
        /// 划词 / 剪贴板快捷翻译
        /// </summary>
        public static async Task TranslateSelectionAsync()
        {
            if (ShouldIgnoreGlobalHotkey()) return;
            var (text, _) = await SelectionHelper.TryCaptureSelectedTextAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                GlobalOCRWindow.ShowAtCursor(text!);
            }
            else
            {
                HandyControl.Controls.Growl.InfoGlobal("未获取到选中文本或剪贴板文本");
            }
        }

        /// <summary>
        /// 从剪贴板贴图（支持图片或文本）
        /// </summary>
        public static void PinFromClipboard()
        {
            if (ShouldIgnoreGlobalHotkey()) return;
            Windows.Win32.PInvoke.GetCursorPos(out System.Drawing.Point cursor);
            double scale = GetDpiScaleAtPhysicalPoint(cursor.X, cursor.Y);

            if (System.Windows.Clipboard.ContainsImage())
            {
                var src = System.Windows.Clipboard.GetImage();
                if (src == null) return;

                using var ms = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(src));
                encoder.Save(ms);
                ms.Position = 0;
                var bmp = new Bitmap(ms);

                var pin = PinWindow.FromPhysicalBounds(bmp, cursor.X, cursor.Y, bmp.Width, bmp.Height);
                pin.Show();
            }
            else if (System.Windows.Clipboard.ContainsText())
            {
                string text = System.Windows.Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var pin = new PinWindow(text, cursor.X / scale, cursor.Y / scale);
                    pin.Show();
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(System.Drawing.Point pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        /// <summary>
        /// 获取指定物理坐标所在显示器的 DPI 缩放倍数
        /// </summary>
        public static double GetDpiScaleAtPhysicalPoint(int physicalX, int physicalY)
        {
            try
            {
                IntPtr hMon = MonitorFromPoint(new System.Drawing.Point(physicalX, physicalY), 2);
                if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                    return dpiX / 96.0;
            }
            catch
            {
                // Win7 fallback
            }
            return GetScale();
        }

        /// <summary>
        /// 获取当前主窗口所在显示器的 DPI 缩放倍数
        /// </summary>
        /// <returns>DPI缩放倍数</returns>
        public static double GetScale()
        {
            if (mainWin != null)
            {
                var src = PresentationSource.FromVisual(mainWin);
                if (src?.CompositionTarget != null)
                    return src.CompositionTarget.TransformToDevice.M11;
            }
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            return g.DpiX / 96.0;
        }

        /// <summary>
        /// 检查软件更新
        /// </summary>
        /// <returns>如果已经是最新或获取更新失败，返回NULL，否则返回更新信息可直接显示</returns>
        public static List<string> CheckUpdate() {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            string currentVersion = version.ToString();

            string url = "https://raw.githubusercontent.com/zhou2228653446/DDD-Translator/master/index.html";

            string strResult = "";

            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                //声明一个HttpWebRequest请求
                request.Timeout = 30000;
                //设置连接超时时间
                request.Headers.Set("Pragma", "no-cache");
                HttpWebResponse response = (HttpWebResponse)request.GetResponse();
                Stream streamReceive = response.GetResponseStream();
                Encoding encoding = Encoding.GetEncoding("GB2312");
                StreamReader streamReader = new StreamReader(streamReceive, encoding);
                strResult = streamReader.ReadToEnd();
            }
            catch
            {
                return null;
            }

            if (strResult != null) {
                string newVersion = GetMiddleStr(strResult, "LatestVersion[", "]");

                if (newVersion == null) {
                    return null;
                }

                if (currentVersion == newVersion)
                {
                    return null;
                }
                else {
                    string downloadPath = GetMiddleStr(strResult, "DownloadPath[", "]");
                    return new List<string>() {
                        newVersion,downloadPath
                    };
                }
            }

            return null;
        }

        /// <summary>
        /// 取字符串中间
        /// </summary>
        /// <param name="oldStr"></param>
        /// <param name="preStr"></param>
        /// <param name="nextStr"></param>
        /// <returns></returns>
        public static string GetMiddleStr(string oldStr, string preStr, string nextStr)
        {
            try
            {
                string tempStr = oldStr.Substring(oldStr.IndexOf(preStr) + preStr.Length);
                tempStr = tempStr.Substring(0, tempStr.IndexOf(nextStr));
                return tempStr;
            }
            catch (Exception) {
                return null;
            }
        }
    }
}