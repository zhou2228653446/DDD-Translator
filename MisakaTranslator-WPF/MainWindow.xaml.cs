using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Config.Net;
using HandyControl.Controls;
using KeyboardMouseHookLibrary;
using OCRLibrary;
using SQLHelperLibrary;
using TextHookLibrary;

namespace MisakaTranslator_WPF {
    public partial class MainWindow {
        private List<GameInfo> gameInfoList;
        private int gid; //当前选中的顺序，并非游戏ID
        private IntPtr hwnd;

        public static MainWindow Instance { get; set; }

        public MainWindow() {
            Instance = this;
            Common.mainWin = this;

            var settings = new ConfigurationBuilder<IAppSettings>().UseIniFile("settings/settings.ini").Build();
            InitializeLanguage();
            InitializeComponent();
            Initialize(settings);
            GrowlDisableSwitch();

            //注册全局OCR热键
            this.SourceInitialized += new EventHandler(MainWindow_SourceInitialized);
        }

        private static void InitializeLanguage() {
            var appResource = Application.Current.Resources.MergedDictionaries;
            Common.appSettings = new ConfigurationBuilder<IAppSettings>().UseIniFile($"{Environment.CurrentDirectory}\\settings\\settings.ini").Build();
            foreach (var item in appResource) {
                if (item.Source.ToString().Contains("lang") && item.Source.ToString() != $@"lang/{Common.appSettings.AppLanguage}.xaml") {
                    appResource.Remove(item);
                    break;
                }
            }
        }

        //按下快捷键时被调用的方法
        public void CallBack() {
            Common.GlobalOCR();
        }

        private void Initialize(IAppSettings settings) {
            this.Resources["Foreground"] = (SolidColorBrush)(new BrushConverter().ConvertFrom(settings.ForegroundHex));
            gameInfoList = GameLibraryHelper.GetAllGameLibrary();
            Common.repairSettings = new ConfigurationBuilder<IRepeatRepairSettings>().UseIniFile(Environment.CurrentDirectory + "\\settings\\RepairSettings.ini").Build();
            GameLibraryPanel_Init();
            //先初始化这两个语言，用于全局OCR识别
            Common.UsingDstLang = "zh";
            Common.UsingSrcLang = "jp";
        }

        /// <summary>
        /// 游戏库瀑布流初始化
        /// </summary>
        private void GameLibraryPanel_Init() {
            Random random = new Random();
            var bushLst = new List<SolidColorBrush>
                {
                    System.Windows.Media.Brushes.CornflowerBlue,
                    System.Windows.Media.Brushes.IndianRed,
                    System.Windows.Media.Brushes.Orange,
                    System.Windows.Media.Brushes.ForestGreen
                };
            if (gameInfoList != null) {
                for (var i = 0; i < gameInfoList.Count; i++) {
                    var tb = new TextBlock() {
                        Text = gameInfoList[i].GameName,
                        Foreground = System.Windows.Media.Brushes.White,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(3)
                    };
                    var ico = new System.Windows.Controls.Image() {
                        Source = ImageProcFunc.ImageToBitmapImage(ImageProcFunc.GetAppIcon(gameInfoList[i].FilePath)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Height = 64,
                        Width = 64
                    };
                    var gd = new Grid();
                    gd.Children.Add(ico);
                    gd.Children.Add(tb);
                    var back = new Border() {
                        Name = "game" + i,
                        Width = 150,
                        Child = gd,
                        Margin = new Thickness(5),
                        Background = bushLst[i % 4],
                    };
                    back.MouseEnter += Border_MouseEnter;
                    back.MouseLeave += Border_MouseLeave;
                    back.MouseLeftButtonDown += Back_MouseLeftButtonDown;
                    GameLibraryPanel.RegisterName("game" + i, back);
                    GameLibraryPanel.Children.Add(back);
                }
            }
            var textBlock = new TextBlock() {
                Text = Application.Current.Resources["MainWindow_ScrollViewer_AddNewGame"].ToString(),
                Foreground = System.Windows.Media.Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(3)
            };
            var grid = new Grid();
            grid.Children.Add(textBlock);
            var border = new Border() {
                Name = "AddNewName",
                Width = 150,
                Child = grid,
                Margin = new Thickness(5),
                Background = (SolidColorBrush)this.Resources["Foreground"]
            };
            border.MouseEnter += Border_MouseEnter;
            border.MouseLeave += Border_MouseLeave;
            border.MouseLeftButtonDown += Border_MouseLeftButtonDown;
            GameLibraryPanel.RegisterName("AddNewGame", border);
            GameLibraryPanel.Children.Add(border);
        }

        private void Border_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) {
            AddNewGameDrawer.IsOpen = true;
        }

        private void MainWindow_SourceInitialized(object sender, EventArgs e) {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            //注册热键
            Common.GlobalOCRHotKey = new GlobalHotKey();
            if (Common.GlobalOCRHotKey.RegisterHotKeyByStr(Common.appSettings.GlobalOCRHotkey, hwnd, CallBack) == false) {
                Growl.ErrorGlobal(Application.Current.Resources["MainWindow_GlobalOCRError_Hint"].ToString());
            }
            //解决UAC选择No后窗口会被Explorer覆盖 并通过TopMost调整窗口Z Order
            base.Activate();
            base.Topmost = true;
            base.Topmost = false;
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
            Common.GlobalOCRHotKey.ProcessHotKey(System.Windows.Forms.Message.Create(hwnd, msg, wParam, lParam));
            return IntPtr.Zero;
        }

        private WeakReference<SettingsWindow> _settingsWindow;

        private void SettingsBtn_Click(object sender, RoutedEventArgs e) {
            if(_settingsWindow != null && _settingsWindow.TryGetTarget(out var sw))
            {
                sw.Show();
                sw.WindowState = WindowState.Normal;
                sw.Activate();
            }
            else
            {
                sw = new SettingsWindow();
                _settingsWindow = new WeakReference<SettingsWindow>(sw);
                sw.Show();
            }
        }

        private void HookGuideBtn_Click(object sender, RoutedEventArgs e) {
            var ggw = new GameGuideWindow(1);
            ggw.Show();
        }

        private void OCRGuideBtn_Click(object sender, RoutedEventArgs e) {
            var ggw = new GameGuideWindow(2);
            ggw.Show();
        }

        private static void Border_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) {
            var b = (Border)sender;
            b.BorderThickness = new Thickness(2);
        }

        private static void Border_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) {
            var b = (Border)sender;
            b.BorderThickness = new Thickness(0);
        }

        private void Back_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) {
            var b = (Border)sender;
            var str = b.Name;
            var temp = str.Remove(0, 4);
            gid = int.Parse(temp);

            GameNameTag.Text = Application.Current.Resources["MainWindow_Drawer_Tag_GameName"].ToString() + gameInfoList[gid].GameName;
            if (gameInfoList[gid].TransMode == 1) {
                TransModeTag.Text = Application.Current.Resources["MainWindow_Drawer_Tag_TransMode"].ToString() + "Hook";
            }
            else {
                TransModeTag.Text = Application.Current.Resources["MainWindow_Drawer_Tag_TransMode"].ToString() + "OCR";
            }

            GameInfoDrawer.IsOpen = true;
            e.Handled = true;
        }

        private async Task StartTranslateByGid(int gid) {
            var pidList = new List<Process>();

            foreach (var (pid, path) in ProcessHelper.GetProcessesData(gameInfoList[gid].Isx64))
                if (path == gameInfoList[gid].FilePath)
                    pidList.Add(Process.GetProcessById(pid));

            if (pidList.Count == 0) {
                HandyControl.Controls.MessageBox.Show(Application.Current.Resources["MainWindow_StartError_Hint"].ToString(), Application.Current.Resources["MessageBox_Hint"].ToString());
                return;
            }
            else {
                var pid = pidList[0].Id;
                pidList.Clear();
                pidList = ProcessHelper.FindSameNameProcess(pid);
            }

            Common.GameID = gameInfoList[gid].GameID;
            Common.UsingDstLang = gameInfoList[gid].DstLang;
            Common.UsingSrcLang = gameInfoList[gid].SrcLang;
            Common.UsingRepairFunc = gameInfoList[gid].RepairFunc;

            if (gameInfoList[gid].TransMode == 2) {
                StartTranslateByGidOCR(gameInfoList[gid], pidList);
                return;
            }
            Common.transMode = 1;
            Common.CurrentHookGame = gameInfoList[gid]; //记录本次 Hook 会话的档案，供游戏重开后自动重挂
            WatchGameProcess(pidList); //监听游戏进程退出，退出后提供「自动重挂」

            switch (Common.UsingRepairFunc) {
                case "RepairFun_RemoveSingleWordRepeat":
                    Common.repairSettings.SingleWordRepeatTimes = int.Parse(gameInfoList[gid].RepairParamA);
                    break;
                case "RepairFun_RemoveSentenceRepeat":
                    Common.repairSettings.SentenceRepeatFindCharNum = int.Parse(gameInfoList[gid].RepairParamA);
                    break;
                case "RepairFun_RegexReplace":
                    Common.repairSettings.Regex = gameInfoList[gid].RepairParamA;
                    Common.repairSettings.Regex_Replace = gameInfoList[gid].RepairParamB;
                    break;
                default:
                    break;
            }

            Common.RepairFuncInit();

            Common.textHooker = pidList.Count == 1 ? new TextHookHandle(pidList[0].Id) : new TextHookHandle(pidList);

            if (!Common.textHooker.Init(gameInfoList[gid].Isx64 ? Common.appSettings.Textractor_Path64 : Common.appSettings.Textractor_Path32))
            {
                HandyControl.Controls.MessageBox.Show(Application.Current.Resources["MainWindow_TextractorError_Hint"].ToString());
                return;
            }
            Common.textHooker.AddHookCode(gameInfoList[gid].Hookcode);
            Common.textHooker.HookCode_Custom = gameInfoList[gid].HookCodeCustom;

            if (gameInfoList[gid].IsMultiHook) {
                var ggw = new GameGuideWindow(3);
                ggw.Show();
            }
            else {
                //无重复码。直接进游戏
                Common.textHooker.MisakaCodeList = null;
                //2020-06-08 大部分情况无重复码的游戏不会hook到很多，不进行去多余hook
                //Common.textHooker.DetachUnrelatedHookWhenDataRecv = Convert.ToBoolean(Common.appSettings.AutoDetach);
                await Common.textHooker.StartHook(Convert.ToBoolean(Common.appSettings.AutoHook));

                //等待 Textractor 真正开始对本进程产出 hook（不再是固定睡3秒盲等）：
                //慢机不至于注入失败，快机也不用白等。
                await WaitForHookReadyAsync(pidList, 5000);
                await Common.textHooker.Auto_AddHookToGame();

                var tw = new TranslateWindow();
                tw.Show();
            }
        }

        /// <summary>
        /// 监听游戏进程退出（2026-09-11 新增）。
        /// 游戏重启后 PID 会变、Hook 全丢，原实现要求用户重走整个向导；
        /// 这里在检测到进程退出后，按记录的特殊码自动重新定位窗口并重挂。
        /// </summary>
        /// <param name="pidList">本次注入的进程列表</param>
        private void WatchGameProcess(List<Process> pidList) {
            if (pidList == null || pidList.Count == 0)
                return;

            var watched = pidList[0];
            string exePath;
            try { exePath = Common.CurrentHookGame?.FilePath; }
            catch (Exception) { exePath = null; }

            watched.EnableRaisingEvents = true;
            watched.Exited += async (s, e) => {
                try {
                    //等游戏完全退出，避免刚关就被判定
                    await Task.Delay(1000);

                    var game = Common.CurrentHookGame;
                    if (game == null || Common.transMode != 1)
                        return; //已切到别的会话，不再干预

                    //主动清理旧的 Hook 会话（此时游戏已退出，detach 会被跳过，直接 Kill 子进程）
                    if (Common.textHooker != null)
                    {
                        try { await Common.textHooker.StopHook(); }
                        catch (Exception ex) { Debug.WriteLine("[MainWindow] 进程退出清理 Hook 异常：" + ex); }
                        Common.textHooker = null;
                    }

                    //询问用户是否在游戏重开后自动重挂
                    var result = Application.Current.Dispatcher.Invoke(() =>
                        HandyControl.Controls.MessageBox.Show(
                            Application.Current.Resources["MainWindow_GameExitedRehook_Ask"].ToString(),
                            Application.Current.Resources["MessageBox_Ask"].ToString(),
                            MessageBoxButton.YesNo, MessageBoxImage.Question));

                    if (result != MessageBoxResult.Yes)
                        return;

                    //轮询等待同名进程重新出现（最多 5 分钟），出现后按同样配置重挂
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.Elapsed.TotalMinutes < 5)
                    {
                        await Task.Delay(2000);
                        if (Common.transMode != 1 || Common.CurrentHookGame != game)
                            return; //用户中途切了别的会话

                        List<Process> newPids = null;
                        try
                        {
                            foreach (var (pid, path) in ProcessHelper.GetProcessesData(game.Isx64))
                                if (path == exePath)
                                {
                                    newPids = ProcessHelper.FindSameNameProcess(pid);
                                    break;
                                }
                        }
                        catch (Exception ex) { Debug.WriteLine("[MainWindow] 查找重开进程异常：" + ex); }

                        if (newPids == null || newPids.Count == 0)
                            continue;

                        //重挂：复用同一套配置（特殊码、去重、语言）
                        await Application.Current.Dispatcher.InvokeAsync(async () =>
                        {
                            try
                            {
                                Common.textHooker = newPids.Count == 1
                                    ? new TextHookHandle(newPids[0].Id)
                                    : new TextHookHandle(newPids);

                                if (!Common.textHooker.Init(game.Isx64
                                        ? Common.appSettings.Textractor_Path64
                                        : Common.appSettings.Textractor_Path32))
                                {
                                    HandyControl.Controls.MessageBox.Show(
                                        Application.Current.Resources["MainWindow_TextractorError_Hint"].ToString());
                                    Common.textHooker = null;
                                    return;
                                }

                                Common.textHooker.AddHookCode(game.Hookcode);
                                Common.textHooker.HookCode_Custom = game.HookCodeCustom;

                                if (game.IsMultiHook)
                                {
                                    //重复码游戏需要用户再次确认 Hook 方法，走重选向导
                                    new GameGuideWindow(3).Show();
                                }
                                else
                                {
                                    Common.textHooker.MisakaCodeList = null;
                                    await Common.textHooker.StartHook(Convert.ToBoolean(Common.appSettings.AutoHook));
                                    await WaitForHookReadyAsync(newPids, 5000);
                                    await Common.textHooker.Auto_AddHookToGame();
                                    WatchGameProcess(newPids); //重新挂监听，支持连续重开

                                    var tw = new TranslateWindow();
                                    tw.Show();
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("[MainWindow] 自动重挂失败：" + ex);
                            }
                        });

                        return;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[MainWindow] 游戏进程退出监听异常：" + ex);
                }
            };
        }

        /// <summary>
        /// 等待 Textractor 报告任意一个目标进程的 hook（通过输出历史判断）。
        /// 超时未就绪也照常放行（保持原有行为，不阻断用户）。
        /// </summary>
        /// <param name="pidList">本次注入的进程列表</param>
        /// <param name="timeoutMs">最长等待毫秒数</param>
        private static async Task WaitForHookReadyAsync(List<Process> pidList, int timeoutMs) {
            var targets = new HashSet<int>();
            foreach (var p in pidList) {
                try { targets.Add(p.Id); } catch (InvalidOperationException) { }
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs) {
                string[] snapshot;
                try { snapshot = Common.textHooker.TextractorOutPutHistory.ToArray(); }
                catch (Exception) { return; }

                for (int i = snapshot.Length - 1; i >= 0; i--) {
                    string line = snapshot[i];
                    if (string.IsNullOrEmpty(line))
                        continue;
                    int lb = line.IndexOf('[');
                    int rb = line.IndexOf(']', lb + 1);
                    if (lb < 0 || rb < 0)
                        continue;
                    string[] parts = line.Substring(lb + 1, rb - lb - 1).Split(':');
                    if (parts.Length < 7)
                        continue;
                    //Textractor 的进程ID字段是十六进制；且 Console/Clipboard 行不算 hook 就绪
                    if (!int.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out int pid))
                        continue;
                    string func = parts[5];
                    if (func == "Console" || func == "Clipboard" || func == "")
                        continue;
                    if (targets.Contains(pid))
                        return;
                }

                await Task.Delay(100);
            }
        }

        private void CloseDrawerBtn_Click(object sender, RoutedEventArgs e) {
            GameInfoDrawer.IsOpen = false;
        }

        /// <summary>
        /// OCR 游戏一键启动：按档案还原区域（比例缩放 + 钳制），档案缺失或失效则回落向导。
        /// </summary>
        private void StartTranslateByGidOCR(GameInfo game, List<Process> pidList) {
            var profile = SQLHelperLibrary.OCRProfileHelper.Get(game.GameID);
            if (profile == null || profile.BaseW <= 0 || profile.BaseH <= 0) {
                new GameGuideWindow(2).Show(); //无档案，走完整向导
                return;
            }

            //HWND跨启动会变：通过进程重新定位主窗口
            IntPtr gameHwnd = IntPtr.Zero;
            foreach (var p in pidList) {
                if (p.MainWindowHandle != IntPtr.Zero) {
                    gameHwnd = p.MainWindowHandle;
                    break;
                }
            }
            if (gameHwnd == IntPtr.Zero) {
                HandyControl.Controls.Growl.WarningGlobal("未找到游戏窗口，请确认游戏已启动且未最小化");
                return;
            }

            var cur = ScreenCapture.GetClientSize(gameHwnd);
            if (cur.IsEmpty) {
                HandyControl.Controls.Growl.WarningGlobal("无法获取游戏窗口尺寸");
                return;
            }

            //比例还原：当前客户区 / 框选时基准
            double kx = (double)cur.Width / profile.BaseW;
            double ky = (double)cur.Height / profile.BaseH;

            var rect = new System.Drawing.Rectangle(
                (int)Math.Round(profile.X * kx),
                (int)Math.Round(profile.Y * ky),
                (int)Math.Round(profile.W * kx),
                (int)Math.Round(profile.H * ky));

            //钳制到当前客户区边界，防窗口剧变后越界
            rect.Intersect(new System.Drawing.Rectangle(0, 0, cur.Width, cur.Height));
            if (rect.Width < 10 || rect.Height < 10) {
                HandyControl.Controls.Growl.WarningGlobal("OCR 区域已因窗口尺寸变化失效，请重新框选");
                new GameGuideWindow(2).Show();
                return;
            }

            if (Math.Abs(kx - 1) > 0.2 || Math.Abs(ky - 1) > 0.2) {
                HandyControl.Controls.Growl.InfoGlobal("窗口尺寸与框选时差异较大，已按比例还原识别区域（建议重新框选以提高精度）");
            }

            //热键必须先恢复，TranslateWindow.MouseKeyboardHook_Init 依赖它
            Common.UsingHotKey = ParseHotKeyString(profile.HotKey);
            if (Common.UsingHotKey == null) {
                HandyControl.Controls.Growl.WarningGlobal("OCR 触发键档案缺失，请重走OCR向导补齐");
                new GameGuideWindow(2).Show();
                return;
            }
            Common.UsingOCRDelay = profile.Delay;

            //初始化OCR引擎（与向导/全局OCR同一套判断）
            Common.ocr = OCRCommon.OCRAuto(Common.appSettings.OCRsource);
            bool ok;
            switch (Common.appSettings.OCRsource) {
                case "TesseractOCR":
                case "WindowsOCR":
                    ok = Common.ocr.OCR_Init("", "");
                    break;
                case "BaiduOCR":
                    ok = Common.ocr.OCR_Init(Common.appSettings.BDOCR_APIKEY, Common.appSettings.BDOCR_SecretKey);
                    break;
                case "BaiduFanyiOCR":
                    ok = Common.ocr.OCR_Init(Common.appSettings.BDappID, Common.appSettings.BDsecretKey);
                    break;
                case "TencentOCR":
                    ok = Common.ocr.OCR_Init(Common.appSettings.TXOSecretId, Common.appSettings.TXOSecretKey);
                    break;
                case "TesseractCli":
                    ok = Common.ocr.OCR_Init(Common.appSettings.TesseractCli_Path, Common.appSettings.TesseractCli_Args);
                    break;
                default:
                    ok = false;
                    break;
            }
            if (!ok) {
                HandyControl.Controls.Growl.ErrorGlobal("OCR 初始化失败：" + Common.ocr.GetLastError());
                return;
            }

            //还原会话状态并打开翻译窗
            Common.transMode = 2;
            Common.UsingRepairFunc = null;
            Common.ocr.SetOCRArea(gameHwnd, rect, false); //一律窗口模式（客户区坐标）
            Common.ocr.SetOCRSourceLang(profile.Lang);
            Common.ocr.SetOCRSourceImgProc(profile.ImgProc);

            var tw = new TranslateWindow();
            tw.Show();
        }

        /// <summary>
        /// "K:键码" / "M:L" / "M:R" → HotKeyInfo（与 ChooseHotKeyPage 的写入对称）。
        /// 解析失败返回 null。
        /// </summary>
        private static HotKeyInfo ParseHotKeyString(string s) {
            if (string.IsNullOrEmpty(s)) return null;
            var parts = s.Split(':');
            if (parts.Length != 2) return null;

            var info = new HotKeyInfo();
            try {
                if (parts[0] == "M") {
                    info.IsMouse = true;
                    info.MouseButton = (System.Windows.Forms.MouseButtons)int.Parse(parts[1]);
                }
                else if (parts[0] == "K") {
                    info.IsMouse = false;
                    info.KeyCode = (System.Windows.Forms.Keys)int.Parse(parts[1]);
                }
                else {
                    return null;
                }
            }
            catch (FormatException) {
                return null;
            }
            return info;
        }

        private async void StartBtn_Click(object sender, RoutedEventArgs e) {
            var res = Process.Start(gameInfoList[gid].FilePath);
            res?.WaitForInputIdle(5000);
            GameInfoDrawer.IsOpen = false;
            await Task.Delay(2000);
            await StartTranslateByGid(gid);
        }

        /// <summary>
        /// 删除游戏按钮事件
        /// </summary>
        private void DeleteGameBtn_Click(object sender, RoutedEventArgs e) {
            if (HandyControl.Controls.MessageBox.Show(Application.Current.Resources["MainWindow_Drawer_DeleteGameConfirmBox"].ToString(), Application.Current.Resources["MessageBox_Ask"].ToString(), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) {
                GameLibraryHelper.DeleteGameByID(gameInfoList[gid].GameID);
                var b = GameLibraryPanel.FindName($"game{gid}") as Border;
                GameLibraryPanel.Children.Remove(b);
                GameInfoDrawer.IsOpen = false;
            }

        }

        private void UpdateNameBtn_Click(object sender, RoutedEventArgs e) {
            Dialog.Show(new GameNameDialog(gameInfoList, gid));
        }

        /*
         * 插眼
         */
        private async void LEStartBtn_Click(object sender, RoutedEventArgs e) {
            var filepath = gameInfoList[gid].FilePath;
            var p = new ProcessStartInfo();
            var lePath = Common.appSettings.LEPath;
            p.FileName = lePath + "\\LEProc.exe";
            // 记住加上引号，否则可能会因为路径带空格而无法启动
            p.Arguments = $"-run \"{filepath}\"";
            p.UseShellExecute = false;
            p.WorkingDirectory = lePath;
            var res = Process.Start(p);
            res?.WaitForInputIdle(5000);
            GameInfoDrawer.IsOpen = false;
            await Task.Delay(2000);
            await StartTranslateByGid(gid);
        }

        private void BlurWindow_Closing(object sender, CancelEventArgs e) {
            e.Cancel = true;
            switch (Common.appSettings.OnClickCloseButton) {
                case "Minimization":
                    Visibility = Visibility.Collapsed;
                    break;
                case "Exit":
                    Common.GlobalOCRHotKey.UnRegisterGlobalHotKey(hwnd, CallBack);
                    CloseNotifyIcon();
                    Application.Current.Shutdown();
                    break;
            }
        }

        public void CloseNotifyIcon() {
            Application.Current.Dispatcher.Invoke(() => NotifyIconContextContent.Dispose());
        }

        private void ButtonPush_OnClick(object sender, RoutedEventArgs e) => NotifyIconContextContent.CloseContextControl();

        /// <summary>
        /// 切换语言通用事件
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Language_MenuItem_Click(object sender, RoutedEventArgs e) {
            if (sender is MenuItem menuItem) {
                switch (menuItem.Tag) {
                    case "zh-cn":
                        Common.appSettings.AppLanguage = "zh-CN";
                        HandyControl.Controls.MessageBox.Show("语言配置已修改！重启软件后生效！", "提示");
                        break;
                    case "en-us":
                        Common.appSettings.AppLanguage = "en-US";
                        HandyControl.Controls.MessageBox.Show("Language configuration has been modified! It will take effect after restarting MisakaTranslator!", "Hint");
                        break;
                }
            }
        }

        private async void AutoStart_BtnClick(object sender, RoutedEventArgs e) {
            var res = GetGameListHasProcessGame_PID_ID();
            if (res == -1) {
                Growl.ErrorGlobal(Application.Current.Resources["MainWindow_AutoStartError_Hint"].ToString());
            }
            else {
                await StartTranslateByGid(res);
            }
        }

        /// <summary>
        /// 寻找任何正在运行中的之前已保存过的游戏
        /// </summary>
        /// <returns>数组索引（非GameID），-1代表未找到</returns>
        private int GetGameListHasProcessGame_PID_ID() {
            var ret = new List<int>();
            gameInfoList = GameLibraryHelper.GetAllGameLibrary();
            if (gameInfoList == null)
                return -1;

            foreach (var (_, path) in ProcessHelper.GetProcessesData(true))
                for (int j = 0; j < gameInfoList.Count; j++) {
                    if (path == gameInfoList[j].FilePath)
                        return j;
                }

            return -1;
        }

        private void ClipboardGuideBtn_Click(object sender, RoutedEventArgs e) {
            Common.textHooker = new TextHookHandle();
            Common.GameID = 0;
            Common.transMode = 1;
            Common.textHooker.AddClipBoardThread();

            //剪贴板方式读取的特殊码和misakacode
            Common.textHooker.AddHookCode("HB0@0");
            Common.textHooker.AddMisakaCode("【0:-1:-1】");

            var ggw = new GameGuideWindow(4);
            ggw.Show();
        }


        private void BlurWindow_ContentRendered(object sender, EventArgs e) {
            List<string> res = Common.CheckUpdate();
            if (res != null) {
                MessageBoxResult dr = HandyControl.Controls.MessageBox.Show(res[0] + "\n" + Application.Current.Resources["MainWindow_AutoUpdateCheck"].ToString(), "AutoUpdateCheck", MessageBoxButton.OKCancel);

                if (dr == MessageBoxResult.OK) {
                    System.Diagnostics.Process.Start(res[1]);
                }

            }
        }

        private void ComicTransBtn_Click(object sender, RoutedEventArgs e) {
            var ctmw = new ComicTranslator.ComicTransMainWindow();
            ctmw.Show();
        }

        /// <summary>
        /// 允许关闭全局通知。实际做法是新建了一个无关联的panel，那些通知本质上还是会生成。
        /// </summary>
        void GrowlDisableSwitch() {
            if (!Common.appSettings.GrowlEnabled) {
                Growl.InfoGlobal("将不会显示全局通知。"); // 必须先显示一句否则GrowlWindow是null
                var gw = typeof(Growl).GetField("GrowlWindow", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
                var panel = gw.GetType().GetProperty("GrowlPanel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var sp = new StackPanel();
                sp.Children.Add(new UIElement()); // 必须添加一个成员否则HC检测到成员为空时就把GrowlWindow设为null了
                panel.SetValue(gw, sp);
                this.Closing += (o, e) => gw.GetType().GetMethod("Close").Invoke(gw, null); // 关闭主窗口时关闭GrowlWindow否则程序无法退出
            }
        }

        private void LanguageBtn_Click(object sender, RoutedEventArgs e)
        {
            LanguageContextMenu.IsOpen = true;
        }
    }
}
