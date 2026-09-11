using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace TextHookLibrary {
    /// <summary>
    /// 该类使用TextractorCLI版本进行读写
    ///
    /// 线程模型（2026-09-11 加固）：
    /// - Textractor 的 stdout 由后台线程推送到 <see cref="OutputHandler"/>；
    /// - 所有对 Textractor stdin 的写入必须经 <see cref="WriteCommandAsync"/> 串行化，否则命令会交错；
    /// - 内部字典/队列有锁保护，事件在锁外触发（避免用户回调里再调本类方法造成死锁）；
    /// - 所有输出处理包在 try/catch 内，畸形输出只丢弃该行，不会让程序崩溃。
    /// </summary>
    public class TextHookHandle {
        /// <summary>
        /// Textractor进程
        /// </summary>
        public Process ProcessTextractor;

        /// <summary>
        /// Hook功能选择界面提供的数据收到事件
        /// </summary>
        public event HookFunSelectDataRecvEventHandler HFSevent;

        /// <summary>
        /// Hook功能重新选择界面提供的数据收到事件
        /// </summary>
        public event HookFunReSelectDataRecvEventHandler HFRSevent;

        /// <summary>
        /// 翻译界面或文本去重界面提供的数据收到事件
        /// </summary>
        public event SolvedDataRecvEventHandler Sevent;

        private volatile bool pause;
        /// <summary>
        /// 暂停Hook标志,为真时暂停获取文本
        /// </summary>
        public bool Pause {
            get { return pause; }
            set { pause = value; }
        }

        /// <summary>
        /// 去除无关Hook标志（当前实现未启用，保留字段以兼容旧调用）
        /// </summary>
        [Obsolete("该功能当前未实现，字段仅作兼容保留")]
        public bool DetachUnrelatedHookWhenDataRecv;


        /// <summary>
        /// Misaka特殊码列表：一个Misaka特殊码能固定匹配一个入口函数
        /// 此列表就表示当前进程要Hook的函数
        /// 注意：getter 返回快照，避免跨线程迭代时被修改
        /// </summary>
        private List<string> misakaCodeList = new List<string>();
        public List<string> MisakaCodeList {
            get { lock (syncRoot) return new List<string>(misakaCodeList); }
            set { lock (syncRoot) misakaCodeList = value == null ? new List<string>() : new List<string>(value); }
        }

        /// <summary>
        /// Hook特殊码列表：用于非首次设置好游戏时，已知特殊码但未知函数入口的情况（一个特殊码对应多个函数入口），这个就是Hook的函数的特殊码列表
        /// 注意：getter 返回快照，避免跨线程迭代时被修改
        /// </summary>
        private List<string> hookCodeList = new List<string>();
        public List<string> HookCodeList {
            get { lock (syncRoot) return new List<string>(hookCodeList); }
            set { lock (syncRoot) hookCodeList = value == null ? new List<string>() : new List<string>(value); }
        }

        /// <summary>
        /// 追加一个Misaka特殊码（线程安全）
        /// </summary>
        public void AddMisakaCode(string code) {
            if (string.IsNullOrEmpty(code)) return;
            lock (syncRoot) misakaCodeList.Add(code);
        }

        /// <summary>
        /// 追加一个Hook特殊码（线程安全）
        /// </summary>
        public void AddHookCode(string code) {
            if (string.IsNullOrEmpty(code)) return;
            lock (syncRoot) hookCodeList.Add(code);
        }

        /// <summary>
        /// 用户自定义Hook特殊码：用于非首次设置好游戏时，能让系统自动注入一次
        /// </summary>
        public string HookCode_Custom;

        private readonly Queue<string> textractorOutPutHistory = new Queue<string>(1024);
        /// <summary>
        /// Textractor的输出记录队列快照，用于查错（线程安全）
        /// </summary>
        public Queue<string> TextractorOutPutHistory {
            get { lock (syncRoot) return new Queue<string>(textractorOutPutHistory); }
        }

        //———— P3 诊断统计（2026-09-11）：跨 Init 累计，Int32 足够（每行最多溢出需 21 亿次输出）————
        private long statTotalLines;        //收到的总输出行数（含空行）
        private long statParsedLines;       //成功解析为候选的行数
        private long statDispatchedLines;   //派发到 UI 事件的行数（选中/重选/翻译）
        private long statDroppedLines;      //解析失败/被过滤丢弃的行数
        private long statLastActivityTick = -1; //最后一次收到输出的 Environment.TickCount

        /// <summary>诊断快照：用于导出历史/排查问题（线程安全）</summary>
        public (long total, long parsed, long dispatched, long dropped, int idleSeconds) GetOutputStats() {
            lock (syncRoot) {
                long now =
#if NETCOREAPP
                    Environment.TickCount64;
#else
                    Environment.TickCount; //net472 无 TickCount64；int 回绕仅在连续运行 24.9 天后影响一次 idle 计算，诊断用途可接受
#endif
                int idle = statLastActivityTick < 0
                    ? -1
                    : (int)((now - statLastActivityTick) / 1000);
                return (statTotalLines, statParsedLines, statDispatchedLines, statDroppedLines, idle);
            }
        }

        /// <summary>
        /// 本对象所有可变状态的同步根
        /// </summary>
        private readonly object syncRoot = new object();

        /// <summary>
        /// Textractor stdin 写入锁：保证命令按调用顺序完整写入，不会交错
        /// </summary>
        private readonly SemaphoreSlim inputLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// 关闭标志：为真时不再写命令/不再派发事件
        /// </summary>
        private volatile bool closing;

        /// <summary>
        /// Textractor 子进程所属的作业对象句柄（2026-09-11）。
        /// 配置了 JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE —— 本程序一旦退出（含崩溃），
        /// 子进程会被操作系统连带终止，避免残留的 Textractor 占住游戏注入导致
        /// 「下次无法 hook 其他游戏」。
        /// </summary>
        private IntPtr tractorJob = IntPtr.Zero;

        private int GamePID;//能够获取到文本的游戏进程ID
        private Dictionary<Process, bool> PossibleGameProcessList;//与gamePID进程同名的进程列表
        private int HandleMode;//处理的方式 1=已确定的单个进程 2=多个进程寻找能搜到文本的进程 3=剪贴板
        private Process MaxMemoryProcess;//最大内存进程，用于智能处理时单独注入这个进程而不是PossibleGameProcessList中的每个进程都注入

        private int listIndex;//用于Hook功能选择界面的方法序号
        private Dictionary<string, int> TextractorFun_Index_List;//Misaka特殊码与列表索引一一对应

        private int listIndex_Re;//用于Hook功能重新选择界面的方法序号
        private Dictionary<string, int> TextractorFun_Re_Index_List;//Misaka特殊码与列表索引一一对应

        private ClipboardMonitor cm;//剪贴板监视 对象

        public TextHookHandle(int gamePID) {
            MaxMemoryProcess = null;
            GamePID = gamePID;
            PossibleGameProcessList = null;
            HandleMode = 1;
            InitInternal();
        }

        public TextHookHandle(List<Process> GameProcessList) {
            GamePID = -1;
            PossibleGameProcessList = new Dictionary<Process, bool>();
            MaxMemoryProcess = GameProcessList[0];
            for (int i = 0; i < GameProcessList.Count; i++) {
                if (GameProcessList[i].WorkingSet64 > MaxMemoryProcess.WorkingSet64) {
                    MaxMemoryProcess = GameProcessList[i];
                }
                PossibleGameProcessList.Add(GameProcessList[i], false);
            }

            HandleMode = 2;
            InitInternal();
        }

        public TextHookHandle() {
            //剪贴板方式读取专用
            MaxMemoryProcess = null;
            GamePID = -1;
            PossibleGameProcessList = null;
            HandleMode = 3;
            InitInternal();
        }

        private void InitInternal() {
            ProcessTextractor = null;
            listIndex = 0;
            listIndex_Re = 0;
            TextractorFun_Index_List = new Dictionary<string, int>();
            TextractorFun_Re_Index_List = new Dictionary<string, int>();
        }

        /// <summary>
        /// 判断Textractor子进程是否还活着且可写
        /// </summary>
        private bool IsTextractorAlive() {
            try {
                return ProcessTextractor != null && !ProcessTextractor.HasExited;
            }
            catch (InvalidOperationException) {
                //进程对象未启动或已释放
                return false;
            }
        }

        /// <summary>
        /// 为该子进程建立「随我而死」的作业对象（2026-09-11）。
        /// 失败不影响主流程（部分受限环境不允许分配作业对象），只是少了兜底。
        /// </summary>
        /// <param name="proc">刚启动的 Textractor 进程</param>
        private void AttachJobObject(Process proc) {
            if (proc == null)
                return;
            try {
                //若已存在旧作业对象（重复 Init），先释放句柄引用
                tractorJob = PInvoke.CreateJobObject(null, (string)null);
                if (tractorJob == IntPtr.Zero)
                    return;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

                unsafe
                {
                    uint size = (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
                    bool ok = PInvoke.SetInformationJobObject(
                        (HANDLE)tractorJob,
                        JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                        &info,
                        size);
                    if (!ok)
                        return;
                }

                PInvoke.AssignProcessToJobObject((HANDLE)tractorJob, (HANDLE)proc.Handle);
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[TextHookHandle] 作业对象绑定失败（不影响使用）：" + ex);
                tractorJob = IntPtr.Zero;
            }
        }

        /// <summary>
        /// 关闭作业对象句柄。若进程仍存活会被连带终止（KILL_ON_JOB_CLOSE）。
        /// </summary>
        private void CloseJobObject() {
            if (tractorJob == IntPtr.Zero)
                return;
            try {
                PInvoke.CloseHandle((HANDLE)tractorJob);
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine("[TextHookHandle] 关闭作业对象异常：" + ex);
            }
            tractorJob = IntPtr.Zero;
        }

        /// <summary>
        /// 串行化写入一条命令到 Textractor CLI。
        /// 所有 stdin 写入都必须走这里，否则并发调用会造成命令交错。
        /// </summary>
        /// <returns>成功写入返回真</returns>
        private async Task<bool> WriteCommandAsync(string command) {
            if (closing || !IsTextractorAlive())
                return false;

            await inputLock.WaitAsync().ConfigureAwait(false);
            try {
                if (closing || !IsTextractorAlive())
                    return false;

                await ProcessTextractor.StandardInput.WriteLineAsync(command).ConfigureAwait(false);
                await ProcessTextractor.StandardInput.FlushAsync().ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException
                                        || ex is IOException || ex is System.ComponentModel.Win32Exception) {
                //Textractor 在写入途中退出：静默失败，由 CloseTextractor / 全局异常处理兜底
                return false;
            }
            finally {
                inputLock.Release();
            }
        }

        /// <summary>
        /// 初始化Textractor,建立CLI与本软件间的通信
        /// </summary>
        /// <returns>成功返回真，失败返回假</returns>
        public bool Init(string path)
        {
            if(!File.Exists(path))
            {
                return false;
            }

            closing = false;
            ProcessTextractor = new Process()
            {
                StartInfo = new ProcessStartInfo()
                {
                    FileName = path,
                    CreateNoWindow = true,
                    UseShellExecute = false,
#if NETCOREAPP
                    StandardInputEncoding = new UnicodeEncoding(false, false),
#endif
                    StandardOutputEncoding = Encoding.Unicode,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Path.GetDirectoryName(path)
                },
            };
            //Textractor 被意外关闭时不弹窗、不阻塞
            ProcessTextractor.EnableRaisingEvents = true;
            ProcessTextractor.Exited += (s, e) => { /* 存活与否统一由 IsTextractorAlive 判断 */ };

            ProcessTextractor.OutputDataReceived += new DataReceivedEventHandler(OutputHandler);
            try
            {
#if NETFRAMEWORK
                // .NET Framework根据Console.InputEncoding编码在Start()中创建输入流
                FieldInfo inputEncodingField = typeof(Console).GetField("_inputEncoding", BindingFlags.Static | BindingFlags.NonPublic);
                inputEncodingField.SetValue(null, new UnicodeEncoding(false, false));
#endif
                bool res = ProcessTextractor.Start();
#if NETFRAMEWORK
                // 非控制台应用Console.InputEncoding修改为非UTF16编码需要反射_inputEncoding 否则失败
                inputEncodingField.SetValue(null, Encoding.Default);
#endif
                ProcessTextractor.BeginOutputReadLine();
                //子进程纳入作业对象：本程序（含崩溃）退出时连带终止，防残留注入
                AttachJobObject(ProcessTextractor);
                return res;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                ProcessTextractor.Dispose();
                ProcessTextractor = null;
                return false;
            }
        }

        /// <summary>
        /// 向Textractor CLI写入命令
        /// 注入进程
        /// </summary>
        /// <param name="pid"></param>
        public async Task AttachProcess(int pid) {
            await WriteCommandAsync("attach -P" + pid).ConfigureAwait(false);
        }

        /// <summary>
        /// 向Textractor CLI写入命令
        /// 结束注入进程
        /// </summary>
        /// <param name="pid"></param>
        public async Task DetachProcess(int pid) {
            if (!ProcessHelper.IsProcessRunning(pid))
                return;
            await WriteCommandAsync("detach -P" + pid).ConfigureAwait(false);
        }

        /// <summary>
        /// 向Textractor CLI写入命令
        /// 给定特殊码注入，由Textractor作者指导方法
        /// </summary>
        /// <param name="pid"></param>
        public async Task AttachProcessByHookCode(int pid, string HookCode) {
            if (string.IsNullOrEmpty(HookCode))
                return;
            await WriteCommandAsync(HookCode + " -P" + pid).ConfigureAwait(false);
        }

        /// <summary>
        /// 向Textractor CLI写入命令
        /// 根据Hook入口地址卸载一个Hook，由Textractor作者指导方法
        /// </summary>
        /// <param name="pid"></param>
        public async Task DetachProcessByHookAddress(int pid, string HookAddress) {
            //这个方法的原理是注入一个用户给定的钩子，给定一个Hook地址，由于hook地址存在，Textractor会自动卸载掉之前的
            //但是后续给定的模块并不存在，于是Textractor再卸载掉这个用户自定义钩子，达到卸载一个指定Hook办法
            if (string.IsNullOrEmpty(HookAddress) || HookAddress == "0")
                return;
            if (!ProcessHelper.IsProcessRunning(pid))
                return;
            await WriteCommandAsync("HW0@" + HookAddress + ":module_which_never_exists" + " -P" + pid).ConfigureAwait(false);
        }

        /// <summary>
        /// 关闭Textractor进程，关闭前Detach所有Hook。
        /// 注意：本方法为 async Task，调用方应 await，否则可能出现「关闭未完成又开新游戏」导致的注入残留。
        /// </summary>
        public async Task CloseTextractor() {
            if (closing)
                return;
            closing = true;

            Process proc = ProcessTextractor;
            if (proc != null) {
                try {
                    if (!proc.HasExited) {
                        if (HandleMode == 1 && ProcessHelper.IsProcessRunning(GamePID)) {
                            await DetachProcess(GamePID).ConfigureAwait(false);
                        }
                        else if (HandleMode == 2 && PossibleGameProcessList != null) {
                            foreach (var item in PossibleGameProcessList.ToList())
                                if (PossibleGameProcessList[item.Key] == true) {
                                    if (ProcessHelper.IsProcessRunning(item.Key.Id))
                                        await DetachProcess(item.Key.Id).ConfigureAwait(false);
                                    PossibleGameProcessList[item.Key] = false;
                                }
                        }
                        proc.Kill();
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception
                                            || ex is NotSupportedException) {
                    //进程已退出或无法访问：忽略，目标已达成
                }
            }

            ProcessTextractor = null;
            CloseJobObject();
        }

        /// <summary>
        /// 开始注入，会判断是否智能注入
        /// </summary>
        public async Task StartHook(bool AutoHook = false) {
            if (HandleMode == 1) {
                await AttachProcess(GamePID).ConfigureAwait(false);
            }
            else if (HandleMode == 2) {
                //不管是否进行智能注入，为了保证再次开启游戏时某些用户自定义特殊码能直接导入，这里强制让游戏ID为最大进程ID
                GamePID = MaxMemoryProcess.Id;

                if (AutoHook == false) {
                    //不进行智能注入
                    foreach (var item in PossibleGameProcessList.ToList())
                    {
                        await AttachProcess(item.Key.Id).ConfigureAwait(false);
                        PossibleGameProcessList[item.Key] = true;
                    }
                }
                else {
                    await AttachProcess(MaxMemoryProcess.Id).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 控制台输出事件，在这做内部消化处理。
        /// 本方法运行在 Textractor stdout 的读取线程上，任何异常都必须被吞掉，
        /// 否则未处理异常会沿 ThreadPool 冒泡并终止整个程序（历史崩溃点）。
        /// </summary>
        /// <param name="sendingProcess"></param>
        /// <param name="outLine"></param>
        void OutputHandler(object sendingProcess, DataReceivedEventArgs outLine) {
            try {
                string line = outLine?.Data;
                lock (syncRoot) {
                    statTotalLines++;
#if NETCOREAPP
                    statLastActivityTick = Environment.TickCount64;
#else
                    statLastActivityTick = Environment.TickCount;
#endif
                }
                AddTextractorHistory(line);

                if (pause || closing)
                    return;

                TextHookData data = DealTextratorOutput(line);
                if (data == null) {
                    lock (syncRoot) statDroppedLines++;
                    return;
                }

                if (data.HookFunc == "Console" || data.HookFunc == "Clipboard" || data.HookFunc == "") {
                    lock (syncRoot) statDroppedLines++;
                    return;
                }

                lock (syncRoot) statParsedLines++;

                HookSelectRecvEventArgs selectArgs = null;
                HookSelectRecvEventArgs reSelectArgs = null;
                SolvedDataRecvEventArgs solvedArgs = null;

                //所有决策在锁内完成，事件在锁外触发，
                //避免用户回调（如向导页里再次调用本类方法）造成死锁。
                lock (syncRoot) {
                    if (TextractorFun_Index_List.ContainsKey(data.MisakaHookCode) == true) {
                        selectArgs = new HookSelectRecvEventArgs {
                            Index = TextractorFun_Index_List[data.MisakaHookCode],
                            Data = data
                        };
                    }
                    else {
                        TextractorFun_Index_List.Add(data.MisakaHookCode, listIndex);
                        selectArgs = new HookSelectRecvEventArgs {
                            Index = listIndex,
                            Data = data
                        };
                        listIndex++;
                    }

                    //Hook入口重复确认窗口处理
                    if (hookCodeList.Count != 0 && hookCodeList.Contains(data.HookCode)) {
                        if (TextractorFun_Re_Index_List.ContainsKey(data.MisakaHookCode) == true) {
                            reSelectArgs = new HookSelectRecvEventArgs {
                                Index = TextractorFun_Index_List[data.MisakaHookCode],
                                Data = data
                            };
                        }
                        else {
                            TextractorFun_Re_Index_List.Add(data.MisakaHookCode, listIndex_Re);
                            reSelectArgs = new HookSelectRecvEventArgs {
                                Index = TextractorFun_Index_List[data.MisakaHookCode],
                                Data = data
                            };
                            listIndex_Re++;
                        }
                    }

                    //文本去重窗口处理&游戏翻译窗口处理
                    if (hookCodeList.Count != 0 && hookCodeList.Contains(data.HookCode)
                        && (misakaCodeList == null || misakaCodeList.Contains(data.MisakaHookCode))) {
                        solvedArgs = new SolvedDataRecvEventArgs { Data = data };
                    }
                }

                //每个事件独立 try/catch：订阅方抛异常不能影响 Textractor 输出线程
                if (selectArgs != null) {
                    lock (syncRoot) statDispatchedLines++;
                    try { HFSevent?.Invoke(this, selectArgs); }
                    catch (Exception ex) { Debug.WriteLine("[TextHookHandle] HFSevent 处理异常：" + ex); }
                }
                if (reSelectArgs != null) {
                    try { HFRSevent?.Invoke(this, reSelectArgs); }
                    catch (Exception ex) { Debug.WriteLine("[TextHookHandle] HFRSevent 处理异常：" + ex); }
                }
                if (solvedArgs != null) {
                    try { Sevent?.Invoke(this, solvedArgs); }
                    catch (Exception ex) { Debug.WriteLine("[TextHookHandle] Sevent 处理异常：" + ex); }
                }
            }
            catch (Exception ex) {
                //任何解析/派发失败都只丢弃这一行，绝不让异常逃出输出线程
                Debug.WriteLine("[TextHookHandle] 输出处理异常：" + ex);
            }
        }

        /// <summary>
        /// 卸载无关联Hook：缓解某些游戏同时进行很多Hook时造成的卡顿现象
        /// </summary>
        /// <param name="pid">欲操作的进程号（要求确保此进程号是游戏主进程且先对此进程号Attach）</param>
        /// <param name="UsedHookAddress">正在使用中的HookAddress列表，将卸载掉不存在于这个列表中的其他Hook</param>
        public async Task DetachUnrelatedHooks(int pid, List<string> UsedHookAddress) {
            List<string> misakaCodes;
            List<string> usedAddresses;
            lock (syncRoot) {
                //取快照：后续 await 期间输出线程仍会改动字典，不能直接迭代活集合
                misakaCodes = TextractorFun_Index_List.Keys.ToList();
                usedAddresses = UsedHookAddress == null ? new List<string>() : new List<string>(UsedHookAddress);
            }

            foreach (string misakaCode in misakaCodes) {
                string addr = GetHookAddressByMisakaCode(misakaCode);
                if (addr == null)
                    continue;
                if (usedAddresses.Contains(addr) == false) {
                    await DetachProcessByHookAddress(pid, addr).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 通过MisakaCode提取HookAddress
        /// </summary>
        /// <param name="MisakaCode"></param>
        /// <returns></returns>
        public string GetHookAddressByMisakaCode(string MisakaCode) {
            return GetMiddleString(MisakaCode, "【", ":", 0);
        }

        /// <summary>
        /// 记录Textractor的历史输出记录
        /// </summary>
        /// <param name="output"></param>
        public void AddTextractorHistory(string output) {
            lock (syncRoot) {
                if (textractorOutPutHistory.Count >= 1000) {
                    textractorOutPutHistory.Dequeue();
                }
                textractorOutPutHistory.Enqueue(output);
            }
        }

        /// <summary>
        /// 取出文本中间一部分
        /// </summary>
        /// <param name="Text">整个文本</param>
        /// <param name="front">前面的文本</param>
        /// <param name="back">后面的文本</param>
        /// <param name="location">起始搜寻位置</param>
        /// <returns></returns>
        private string GetMiddleString(string Text, string front, string back, int location) {

            if (Text == null || front == "" || back == "") {
                return null;
            }

            int locA = Text.IndexOf(front, location);
            if (locA < 0)
                return null;
            int locB = Text.IndexOf(back, locA + 1);
            if (locB < 0) {
                return null;
            }
            else {
                locA = locA + front.Length;
                locB = locB - locA;
                if (locB < 0) {
                    return null;
                }
                return Text.Substring(locA, locB);
            }
        }

        /// <summary>
        /// 智能处理来自Textrator的输出并返回一个TextHookData用于下一步处理(TextHookData可为空)
        /// 具体的含义参见TextHookData定义
        /// </summary>
        /// <param name="OutputText">来自Textrator的输出</param>
        /// <returns></returns>
        private TextHookData DealTextratorOutput(string OutputText) {
            if (string.IsNullOrEmpty(OutputText)) {
                return null;
            }

            string Info = GetMiddleString(OutputText, "[", "]", 0);
            if (Info == null) {
                return null;
            }

            string[] Infores = Info.Split(':');

            if (Infores.Length >= 7) {
                //Textractor 的进程ID字段是十六进制；畸形输出（非十六进制）时直接丢弃这一行
                if (!int.TryParse(Infores[1], System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out int gamePid)) {
                    return null;
                }

                TextHookData thd = new TextHookData();

                string content = OutputText.Replace("[" + Info + "] ", "");//删除信息头部分

                thd.GamePID = gamePid; //游戏/本体进程ID（为0一般代表Textrator本体进程ID）

                thd.HookFunc = Infores[5]; //方法名：Textrator注入游戏进程获得文本时的方法名（为 Console 时代表Textrator本体控制台输出；为 Clipboard 时代表从剪贴板获取的文本）

                thd.HookCode = Infores[6]; //特殊码：Textrator注入游戏进程获得文本时的方法的特殊码，是一个唯一值，可用于判断

                thd.Data = content; //实际获取到的内容

                thd.HookAddress = Infores[2]; //Hook入口地址：可用于以后卸载Hook

                thd.MisakaHookCode = "【" + Infores[2] + ":" + Infores[3] + ":" + Infores[4] + "】"; //【值1:值2:值3】见上方格式说明


                return thd;
            }
            else {
                return null;
            }

        }


        /// <summary>
        /// 让系统自动注入用户设定好的特殊码，没有就不注入
        /// </summary>
        public async Task Auto_AddHookToGame() {
            if (!string.IsNullOrEmpty(HookCode_Custom) && HookCode_Custom != "NULL") {
                await AttachProcessByHookCode(GamePID, HookCode_Custom).ConfigureAwait(false);
            }
        }


        /// <summary>
        /// 添加剪切板监视
        /// </summary>
        public void AddClipBoardThread() {
            cm = new ClipboardMonitor(cm_ClipboardUpdate);
        }

        /// <summary>
        /// 剪贴板更新事件
        /// </summary>
        /// <param name="ClipboardText"></param>
        private void cm_ClipboardUpdate(string ClipboardText) {
            if (pause || closing) // 暂停/关闭时什么也不做
                return;
            try {
                SolvedDataRecvEventArgs e = new SolvedDataRecvEventArgs {
                    Data = new TextHookData() {
                        GamePID = -1,
                        HookAddress = "0",
                        HookFunc = "Clipboard",
                        HookCode = "HB0@0",
                        MisakaHookCode = "【0:-1:-1】",
                        Data = ClipboardText
                    }
                };
                Sevent?.Invoke(this, e);
            }
            catch (Exception ex) {
                Debug.WriteLine("[TextHookHandle] 剪贴板事件处理异常：" + ex);
            }
        }


        /// <summary>
        /// 这个方法用于翻译窗口关闭或者导航窗口关闭时调用，进行TextractorCLI的全方法卸载和关闭，否则会出现无法hook其他游戏的情况
        /// 注意：本方法为 async Task，调用方（WPF Closing 事件）应同步等待其完成，
        /// 否则 Textractor 进程可能残留并占住游戏注入，导致「下次无法 hook 其他游戏」。
        /// </summary>
        public async Task StopHook() {
            await CloseTextractor().ConfigureAwait(false);

            if (cm != null) {
                //取消注册剪贴板监听
                try { cm.cn.UnregisterClipboardViewer(); }
                catch (Exception ex) { Debug.WriteLine("[TextHookHandle] 注销剪贴板监听异常：" + ex); }
                cm = null;
            }
        }
    }
}
