# 「记住 OCR 区域」实施方案

> 目标：OCR 游戏配置一次（框选区域 + 语言 + 预处理 + 热键），之后从游戏库一键启动自动还原；
> 窗口**移动**免疫（窗口相对坐标），窗口**缩放**按比例还原 + 边界钳制，绝不崩。
>
> 撰写日期：2026-09-10 · 基于当前 master（2549bcd）

---

## 0. 事实校正（相对此前讨论）

| 此前说法 | 实际情况（已核实） |
|---|---|
| 「数据库里 transmode 存了 2，一键启动被硬编码成 1」 | OCR 向导在 `ChooseHandleFuncPage.xaml.cs:170` **强制 `Common.GameID = -1`**，OCR 从未落库。`:229` 的 `Common.transMode = 1` 与现状数据一致，并非运行中的 bug |
| 「热键与延时已配置」 | `ChooseHotKeyPage.xaml.cs:95` 注释「存入数据库」为空实现，**热键/延时也没落库** |

因此本方案 = 补整条 OCR 持久化链路 + 缩放自适应 + 防崩加固，共 **7 个文件改动 + 1 个新文件**。

---

## 1. 设计决策（为什么这么做）

| 决策 | 理由 |
|---|---|
| OCR 档案放**独立表 `ocr_profile`**，不动 `game_library` 列 | `GetAllGameLibrary`/`GetGameInfoByID` 用**固定 13 列**下标读数（`gameI[4]`…），加列会牵连所有下标；分表零侵入 |
| 存**像素矩形 + 基准尺寸**，运行时按比例还原 | 直接存比例丢失精度；存像素 + 基准可在任何缩放下无损还原，且能检测「变化超阈值 → 建议重框」 |
| 截图基准从**窗口 DC 换成客户区 DC** | 现用 `GetWindowDC`+`GetWindowRect`，含 Win10/11 不可见边框+阴影（±7px 固定像素）。窗口缩放时这 7px 不按比例变，会产生边缘误差。客户区（`GetClientRect`+`GetDC`）语义干净 |
| **只对窗口模式做持久化**；全屏模式维持现状 | 全屏模式没有窗口句柄 → 没有 PID → 没有游戏档案可挂。向导对全屏用户照常可用（仅不持久化），完全向后兼容 |
| `Bitmap.Clone` 前先 **Intersect 钳制** | GDI+ 越界抛 `OutOfMemoryException`（历史雷：漫画翻译已有同型防御代码）。钳制后理论上不再越界，try/catch 只作双保险 |

---

## 2. 改动总览

| # | 文件 | 改动 | 性质 |
|---|---|---|---|
| 1 | `SQLHelperLibrary/OCRProfileHelper.cs` | **新建**：ocr_profile 表 + Save/Get/Delete | 新增 |
| 2 | `SQLHelperLibrary/GameLibraryHelper.cs` | `GetAllGameLibrary` 过滤条件放行 OCR 行 | 3 行 |
| 3 | `OCRLibrary/ScreenCapture.cs` | 客户区截图 + 尺寸查询 + Clone 钳制 | 加固 |
| 4 | `OCRLibrary/OCREngine.cs` | 暴露区域/模式读取器（2 个方法） | 2 行 |
| 5 | `MisakaTranslator-WPF/Common.cs` | 会话暂存字段（向导页间传递） | 2 行 |
| 6 | `GuidePages/OCR/ChooseOCRAreaPage.xaml.cs` | 记录基准尺寸；PID→路径→建档 | ~20 行 |
| 7 | `GuidePages/OCR/ChooseHandleFuncPage.xaml.cs`、`ChooseHotKeyPage.xaml.cs`、`GuidePages/ChooseLanguagePage.xaml.cs` | 去掉强制 -1；各页填档案；末页落库 | ~15 行 |
| 8 | `MisakaTranslator-WPF/MainWindow.xaml.cs` | `StartTranslateByGid` 补 OCR 分支 | ~60 行 |

建议拆 3 个 commit：① OCRLibrary 加固（独立可回滚）② SQLHelperLibrary 档案表 ③ 向导落库 + 一键启动分支。

---

## 3. 具体代码

### 3.1 新建 `SQLHelperLibrary/OCRProfileHelper.cs`

```csharp
using System;

namespace SQLHelperLibrary
{
    /// <summary>
    /// 单个游戏的 OCR 档案。与 game_library 分表，避免影响既有 13 列读取。
    /// </summary>
    public class OCRProfile
    {
        public int GameID;
        public int BaseW;      // 框选时的基准宽（客户区或全屏）
        public int BaseH;      // 框选时的基准高
        public int X, Y, W, H; // 框选矩形（基准坐标系下的像素值）
        public bool IsAllWin;  // 恒为 false（全屏模式不持久化），保留字段便于将来扩展
        public string ImgProc; // ImageProcFunc 处理方法键，如 ImgFunc_OTSU
        public string Lang;    // OCR 源语言，如 jpn / eng
        public string HotKey;  // 序列化："K:70"=键盘F键 / "M:L"=鼠标左键 / "M:R"=鼠标右键
        public int Delay;      // OCR 延时（毫秒）
    }

    public static class OCRProfileHelper
    {
        private static SQLHelper Sql => GameLibraryHelper.sqlHelper; // 复用连接，触发其建表

        static OCRProfileHelper()
        {
            Sql.ExecuteSql(
                "CREATE TABLE IF NOT EXISTS ocr_profile(" +
                "gameid INTEGER PRIMARY KEY," +
                "base_w INTEGER, base_h INTEGER," +
                "area_x INTEGER, area_y INTEGER, area_w INTEGER, area_h INTEGER," +
                "isallwin INTEGER," +
                "imgproc TEXT, lang TEXT," +
                "hotkey TEXT, delay INTEGER);");
        }

        /// <summary>整行覆盖保存。所有文本值来自固定字典/枚举序列化，无注入面。</summary>
        public static void Save(OCRProfile p)
        {
            if (p == null || p.GameID <= 0) return;
            Sql.ExecuteSql(
                "INSERT OR REPLACE INTO ocr_profile VALUES(" +
                $"{p.GameID},{p.BaseW},{p.BaseH},{p.X},{p.Y},{p.W},{p.H}," +
                $"{(p.IsAllWin ? 1 : 0)},'{p.ImgProc}','{p.Lang}','{p.HotKey}',{p.Delay});");
        }

        /// <summary>读取档案；无记录或表错误返回 null。</summary>
        public static OCRProfile Get(int gameID)
        {
            var ls = Sql.ExecuteReader_OneLine(
                "SELECT base_w,base_h,area_x,area_y,area_w,area_h,isallwin,imgproc,lang,hotkey,delay " +
                $"FROM ocr_profile WHERE gameid = {gameID};", 11);

            if (ls == null || ls.Count == 0) return null;

            return new OCRProfile
            {
                GameID  = gameID,
                BaseW   = int.Parse(ls[0]),
                BaseH   = int.Parse(ls[1]),
                X       = int.Parse(ls[2]),
                Y       = int.Parse(ls[3]),
                W       = int.Parse(ls[4]),
                H       = int.Parse(ls[5]),
                IsAllWin= ls[6] == "1",
                ImgProc = ls[7],
                Lang    = ls[8],
                HotKey  = ls[9],
                Delay   = int.Parse(ls[10])
            };
        }

        public static bool Delete(int gameID) =>
            Sql.ExecuteSql($"DELETE FROM ocr_profile WHERE gameid = {gameID};") != -1;
    }
}
```

> 注意：`Sql` 属性指向 `GameLibraryHelper.sqlHelper`（同一个 MisakaGameLibrary.sqlite）。通过属性而非字段初始化引用，可保证首次访问时 `GameLibraryHelper` 的静态构造器先建好 `game_library`。

### 3.2 `SQLHelperLibrary/GameLibraryHelper.cs` — 放行 OCR 行

`GetAllGameLibrary` 中 `foreach` 开头的过滤（现第 149 行）改为：

```csharp
bool isOCR = gameI[3] == "2";

// Hook 游戏：必须完整走完导航；OCR 游戏：只要有语言即可显示
if (!isOCR && (gameI[4] == "" || gameI[5] == "" || gameI[6] == "" ||
               gameI[9] == "" || gameI[10] == "" || gameI[11] == ""))
    continue;
if (isOCR && (gameI[4] == "" || gameI[5] == ""))
    continue;
```

不改列结构、不改 13 列读取，`GetGameInfoByID` 一行不动。

### 3.3 `OCRLibrary/ScreenCapture.cs` — 客户区截图 + 防崩

在类内新增两个方法：

```csharp
/// <summary>
/// 取窗口客户区尺寸（不含标题栏与 DWM 不可见边框）。
/// </summary>
public static System.Drawing.Size GetClientSize(IntPtr handle)
{
    if (PInvoke.GetClientRect((HWND)handle, out RECT rc))
    {
        int w = rc.right - rc.left;
        int h = rc.bottom - rc.top;
        if (w > 0 && h > 0)
            return new System.Drawing.Size(w, h);
    }
    return System.Drawing.Size.Empty;
}

/// <summary>
/// 截取窗口客户区（GetDC 的 DC 原点即客户区左上角，无 DWM 边框污染）。
/// </summary>
public static Bitmap GetWindowClientCapture(IntPtr handle)
{
    HDC hdcSrc = PInvoke.GetDC((HWND)handle);
    if (hdcSrc == HDC.Null) return null;

    PInvoke.GetClientRect((HWND)handle, out RECT rc);
    int width = rc.right - rc.left;
    int height = rc.bottom - rc.top;
    if (width <= 0 || height <= 0) { PInvoke.ReleaseDC((HWND)handle, hdcSrc); return null; }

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
```

再把 `GetWindowRectCapture` 换成防崩版（**所有调用方零改动**）：

```csharp
public static Bitmap GetWindowRectCapture(IntPtr handle, Rectangle rec, bool isAllWin)
{
    if (rec.Width == 0 || rec.Height == 0)
        return null;

    using (Bitmap img = isAllWin ? GetAllWindow() : GetWindowCapture(handle))
    {
        // 钳制到图像边界：窗口缩小后旧区域越界时，GDI+ 的 Clone 会抛
        // OutOfMemoryException（实为参数越界），这里先收缩矩形。
        rec.Intersect(new Rectangle(0, 0, img.Width, img.Height));
        if (rec.Width <= 0 || rec.Height <= 0)
            return null;
        try { return img.Clone(rec, img.PixelFormat); }
        catch (System.OutOfMemoryException) { return null; } // 双保险
    }
}
```

> 若想最小化 diff（不推荐）：可保留 `GetWindowCapture`，但基准尺寸须改用 `GetWindowRect` 的宽高，并在文档记录「DWM 边框 ±7px 不随比例缩放」的已知误差。

### 3.4 `OCRLibrary/OCREngine.cs` — 暴露读取器

```csharp
/// <summary>当前 OCR 区域（供向导落库读取）。</summary>
public Rectangle GetOCRArea() => OCRArea;

/// <summary>当前是否全屏截图模式。</summary>
public bool GetIsAllWin() => isAllWin;
```

### 3.5 `MisakaTranslator-WPF/Common.cs` — 会话暂存

```csharp
public static SQLHelperLibrary.OCRProfile PendingOCRProfile; // OCR 向导页间累积的档案，末页落库
```

### 3.6 `GuidePages/OCR/ChooseOCRAreaPage.xaml.cs` — 建档起点

`ConfirmBtn_Click` 整体替换（原 144-154 行）：

```csharp
private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
{
    Common.isAllWindowCap = isAllWin;
    Common.OCRWinHwnd = SelectedHwnd;
    Common.ocr.SetOCRArea(SelectedHwnd, OCRArea, isAllWin);

    Common.PendingOCRProfile = null;

    // 仅窗口模式持久化：全屏模式无窗口句柄，无 PID 可挂档案
    if (!isAllWin && SelectedHwnd != IntPtr.Zero)
    {
        // 基准尺寸 = 框选时的客户区（与运行时还原基准一致）
        var client = ScreenCapture.GetClientSize(SelectedHwnd);

        uint pid = FindWindowInfo.GetProcessIDByHWND(SelectedHwnd);
        string path = ProcessHelper.FindProcessPath((int)pid, false);
        bool isx64 = false;
        if (path == "") { path = ProcessHelper.FindProcessPath((int)pid, true); isx64 = true; }

        if (path != "")
        {
            int gid = GameLibraryHelper.GetGameID(path); // 已存在则复用，否则新建（transmode 暂为 1）
            if (gid > 0)
            {
                GameLibraryHelper.sqlHelper.ExecuteSql(
                    $"UPDATE game_library SET transmode = 2, isx64 = '{isx64}' WHERE gameid = {gid};");

                Common.PendingOCRProfile = new OCRProfile
                {
                    GameID = gid,
                    BaseW = client.Width,
                    BaseH = client.Height,
                    X = OCRArea.X, Y = OCRArea.Y, W = OCRArea.Width, H = OCRArea.Height,
                    IsAllWin = false
                };
                Common.GameID = gid; // 后续页的语言/字典写入将真正生效
            }
        }
    }

    //使用路由事件机制通知窗口来完成下一步操作
    PageChangeRoutedEventArgs args = new PageChangeRoutedEventArgs(PageChange.PageChangeRoutedEvent, this);
    args.XamlPath = "GuidePages/OCR/ChooseHandleFuncPage.xaml";
    this.RaiseEvent(args);
}
```

文件头部补 using：`using SQLHelperLibrary; using TextHookLibrary;`

同时把第 129 行的截图改为客户区（与运行时基准一致）：

```csharp
img = ImageProcFunc.ImageToBitmapImage(ScreenCapture.GetWindowClientCapture(SelectedHwnd));
```

> 顺带修复了原逻辑的一个小问题：原 `ConfirmBtn` 无论何时都写 `Common.OCRWinHwnd`，但现在 `Common.GameID` 只在成功建档时才非 -1，后续页判断天然安全。

### 3.7 向导中段三页 — 各填一段

**`ChooseHandleFuncPage.xaml.cs`** — `ConfirmBtn_Click`：

```csharp
private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
{
    // 原：Common.GameID = -1;//OCR暂时还不支持保存,因此强制给值-1  ← 删除此行

    if (Common.PendingOCRProfile != null)
    {
        Common.PendingOCRProfile.ImgProc =
            ImageProcFunc.lstHandleFun[ImageProcFunclist[HandleFuncCombox.SelectedIndex]];
        Common.PendingOCRProfile.Lang =
            ImageProcFunc.lstOCRLang[Langlist[OCRLangCombox.SelectedIndex]];
    }

    PageChangeRoutedEventArgs args = new PageChangeRoutedEventArgs(PageChange.PageChangeRoutedEvent, this);
    args.XamlPath = "GuidePages/OCR/ChooseHotKeyPage.xaml";
    this.RaiseEvent(args);
}
```

**`ChooseHotKeyPage.xaml.cs`** — `ConfirmBtn_Click` 的 else 分支内（`Common.UsingOCRDelay = delay;` 之后）：

```csharp
if (Common.PendingOCRProfile != null)
{
    Common.PendingOCRProfile.HotKey = HotKey.IsMouse
        ? "M:" + (int)HotKey.MouseButton
        : "K:" + (int)HotKey.KeyCode;
    Common.PendingOCRProfile.Delay = delay;
}
```

**`ChooseLanguagePage.xaml.cs`** — `ConfirmBtn_Click` 的 `if(Common.GameID != -1)` 块内，已有两条 UPDATE 之后追加：

```csharp
// OCR 档案整体落库（区域+基准+识别配置+热键一次写入）
OCRProfileHelper.Save(Common.PendingOCRProfile);
Common.PendingOCRProfile = null;
```

> `OCRProfileHelper.Save` 自带空档案保护；Hook 流程 `PendingOCRProfile` 恒为 null，不受影响。

### 3.8 `MisakaTranslator-WPF/MainWindow.xaml.cs` — 一键启动 OCR 分支

`StartTranslateByGid` 中，原 228-232 行改为（**注意不再无条件 `transMode = 1`**）：

```csharp
Common.GameID = gameInfoList[gid].GameID;
Common.UsingDstLang = gameInfoList[gid].DstLang;
Common.UsingSrcLang = gameInfoList[gid].SrcLang;
Common.UsingRepairFunc = gameInfoList[gid].RepairFunc;
```

(pidList 构建逻辑 214-226 行保持不变，OCR 分支直接复用。)

在 `switch (Common.UsingRepairFunc)` 之前插入分支：

```csharp
if (gameInfoList[gid].TransMode == 2)
{
    StartTranslateByGidOCR(gameInfoList[gid], pidList);
    return;
}
Common.transMode = 1; // Hook 分支，后续原样
```

类内新增方法：

```csharp
/// <summary>
/// OCR 游戏一键启动：按档案还原区域（比例缩放 + 钳制），缺失则回落向导。
/// </summary>
private void StartTranslateByGidOCR(GameInfo game, List<Process> pidList)
{
    var profile = SQLHelperLibrary.OCRProfileHelper.Get(game.GameID);
    if (profile == null || profile.BaseW <= 0 || profile.BaseH <= 0)
    {
        new GameGuideWindow(2).Show(); // 无档案，走向导
        return;
    }

    IntPtr hwnd = IntPtr.Zero;
    foreach (var p in pidList)
        if (p.MainWindowHandle != IntPtr.Zero) { hwnd = p.MainWindowHandle; break; }
    if (hwnd == IntPtr.Zero)
    {
        HandyControl.Controls.Growl.WarningGlobal("未找到游戏窗口，请确认游戏已启动且未最小化");
        return;
    }

    // 1) 当前客户区 → 缩放系数 → 还原矩形
    var cur = ScreenCapture.GetClientSize(hwnd);
    if (cur.IsEmpty) { HandyControl.Controls.Growl.WarningGlobal("无法获取游戏窗口尺寸"); return; }

    double kx = (double)cur.Width / profile.BaseW;
    double ky = (double)cur.Height / profile.BaseH;

    var rect = new System.Drawing.Rectangle(
        (int)Math.Round(profile.X * kx), (int)Math.Round(profile.Y * ky),
        (int)Math.Round(profile.W * kx), (int)Math.Round(profile.H * ky));

    // 2) 钳制：理论上防越界崩，实际上窗宽高剧变时给出可用的小矩形
    rect.Intersect(new System.Drawing.Rectangle(0, 0, cur.Width, cur.Height));
    if (rect.Width < 10 || rect.Height < 10)
    {
        HandyControl.Controls.Growl.WarningGlobal("OCR 区域已因窗口尺寸变化失效，请重新框选");
        new GameGuideWindow(2).Show();
        return;
    }

    // 3) 变化幅度大时提示但不阻断
    if (Math.Abs(kx - 1) > 0.2 || Math.Abs(ky - 1) > 0.2)
        HandyControl.Controls.Growl.InfoGlobal("窗口尺寸与框选时差异较大，已按比例还原识别区域（建议重新框选以提高精度）");

    // 4) 初始化 OCR 引擎（与向导/全局OCR同一套判断）
    Common.ocr = OCRCommon.OCRAuto(Common.appSettings.OCRsource);
    bool ok = Common.appSettings.OCRsource switch
    {
        "TesseractOCR" or "WindowsOCR" => Common.ocr.OCR_Init("", ""),
        "BaiduOCR"      => Common.ocr.OCR_Init(Common.appSettings.BDOCR_APIKEY, Common.appSettings.BDOCR_SecretKey),
        "BaiduFanyiOCR" => Common.ocr.OCR_Init(Common.appSettings.BDappID, Common.appSettings.BDsecretKey),
        "TencentOCR"    => Common.ocr.OCR_Init(Common.appSettings.TXOSecretId, Common.appSettings.TXOSecretKey),
        "TesseractCli"  => Common.ocr.OCR_Init(Common.appSettings.TesseractCli_Path, Common.appSettings.TesseractCli_Args),
        _ => false
    };
    if (!ok)
    {
        HandyControl.Controls.Growl.ErrorGlobal("OCR 初始化失败：" + Common.ocr.GetLastError());
        return;
    }

    // 5) 还原全部会话状态
    Common.transMode = 2;
    Common.ocr.SetOCRArea(hwnd, rect, false);      // 一律窗口模式（客户区坐标）
    Common.ocr.SetOCRSourceLang(profile.Lang);
    Common.ocr.SetOCRSourceImgProc(profile.ImgProc);

    Common.UsingHotKey = ParseHotKeyString(profile.HotKey);
    Common.UsingOCRDelay = profile.Delay;

    new TranslateWindow().Show();
}

/// <summary>"K:70" / "M:L" / "M:R" → HotKeyInfo（与 ChooseHotKeyPage 的写入对称）</summary>
private static HotKeyInfo ParseHotKeyString(string s)
{
    if (string.IsNullOrEmpty(s)) return null;
    var parts = s.Split(':');
    var info = new HotKeyInfo();
    if (parts[0] == "M") { info.IsMouse = true; info.MouseButton = (System.Windows.Forms.MouseButtons)int.Parse(parts[1]); }
    else                 { info.IsMouse = false; info.KeyCode = (System.Windows.Forms.Keys)int.Parse(parts[1]); }
    return info;
}
```

> `MouseKeyboardHook_Init`（`TranslateWindow.xaml.cs:132`）在 `Common.UsingHotKey == null` 时会 NPE——这正是热键必须随档案一起恢复的原因。`ParseHotKeyString` 返回 null 时应提示用户重走向导补热键（可在 `StartTranslateByGidOCR` 里 `if (Common.UsingHotKey == null) { 提示; new GameGuideWindow(2).Show(); return; }`）。

---

## 4. 运行时还原算法（小结）

```
还原矩形 = (X·kx, Y·ky, W·kx, H·ky)，其中 kx=当前客户区宽/基准宽, ky=当前客户区高/基准高
→ Intersect(0,0,curW,curH) 钳制
→ 宽或高 < 10px → 判定失效，回落向导
→ |k-1| > 20% → 提示建议重框（不阻断）
```

窗口**移动**：k 不变，自动免疫；窗口**缩放**：等比还原；**最小化/关闭**：MainWindowHandle 为零或客户区为空 → 明确提示，绝不崩。

---

## 5. 已知限制（如实声明）

1. **DPI**：`App.manifest` 为 System DPI aware（非 PerMonitorV2），跨不同缩放率的多屏仍可能错位。本方案不解决，但客户区基准 + 比例还原已把同屏场景做对。
2. **全屏模式不持久化**：无窗口句柄可挂档案。用户勾选「全屏截取」时体验与现状完全一致。
3. **BitBlt 抓屏**：对独占全屏（exclusive fullscreen）游戏可能截到黑屏，属项目既有限制，与本次改动无关；无边框窗口化/窗口化模式正常。
4. **SQL 拼接**：沿用项目既有风格（`SQLHelper` 无参数化 API）。新增写入值全部为 int 或固定字典枚举序列化串，无用户自由文本，注入面为零；`ImgProc`/`Lang` 来自 `ImageProcFunc.lstHandleFun/lstOCRLang` 的固定键。
5. **管理员权限**：程序自启动提权（`Program.cs`），读取非提权游戏窗口的 `MainWindowHandle`/`GetClientRect` 属只读查询，UIPI 允许。

---

## 6. 测试清单（实施后状态：2026-09-10）

> 实施状态：代码已全部落地并提交（`d3902fc` / `bae9273` / `d89adb9` / `405713c`），
> `net7.0-windows10.0.22621.0` 编译零错误。
> #1–#10 为 GUI 交互场景，需在本机跑真程序人工验证（AI 无法代替点击）；
> #11 已完成；#12 已随实现完成（`DeleteGameByID` 已级联删除档案）。

| # | 场景 | 期望 | 状态 |
|---|---|---|---|
| 1 | OCR 向导（窗口模式）走完后查库 | `game_library` 出现该游戏且 `transmode=2`；`ocr_profile` 有完整 12 列记录 | ☐ 待人工 |
| 2 | 主页游戏列表 | OCR 游戏正常显示（不因 hookcode 为空被过滤），抽屉显示「OCR」 | ☐ 待人工 |
| 3 | 一键启动（窗口未动） | 区域逐像素还原，OCR 直接可用 | ☐ 待人工 |
| 4 | 一键启动前把窗口**拖到别的位置** | 结果与 #3 完全一致（相对坐标免疫） | ☐ 待人工 |
| 5 | 窗口**缩小 50%** 后一键启动 | 区域等比缩小仍罩住原文；弹「已按比例还原」提示 | ☐ 待人工 |
| 6 | 窗口**缩到极小**后一键启动 | 不崩；提示「区域已失效」并自动走向导 | ☐ 待人工 |
| 7 | 关闭游戏重开（HWND 变了）后一键启动 | 通过进程路径重新定位窗口，区域正常还原 | ☐ 待人工 |
| 8 | 向导勾选「全屏截取」 | 与现状行为一致（不落库、不持久化），无报错 | ☐ 待人工 |
| 9 | 回归：Hook 游戏一键启动 | 与改动前行为一致（`PendingOCRProfile=null`，不写 ocr_profile） | ☐ 待人工 |
| 10 | 回归：全局 OCR 热键 / 漫画翻译 | 行为不变 | ☐ 待人工 |
| 11 | `net472` 与 `net7.0-windows` 双目标各编译一次 | 零错误零新警告 | ✅ 双目标均已过：net7.0（0 错误）、net472（0 错误，4 警告均为既有 NU1701/NU1903） |
| 12 | 删除游戏（DeleteGameByID） | 级联删除 `ocr_profile` 孤儿行 | ✅ 已实现 |

### 6.1 构建环境备忘（本机沙箱踩坑，下次编译必看）

直接 `dotnet build` 在沙箱 shell 里会挂在 NuGet.targets，报
`Value cannot be null. (Parameter 'path1')`——根因是环境变量 `APPDATA` 与
`ProgramFiles(x86)` 为空。**正确打开方式**：

```bash
export APPDATA="C:\Users\Administrator\AppData\Roaming"
env "ProgramFiles(x86)=C:\Program Files (x86)" dotnet build \
  MisakaTranslator-WPF/MisakaTranslator-WPF.csproj -v q \
  -p:TargetFramework=net7.0-windows10.0.22621.0 -m:1 \
  -p:WindowsPackageType=None -p:EnableMsixTooling=false \
  -p:EnableCoreMrtTooling=false -p:RuntimeIdentifiers=win-x64
```

| 参数 | 作用 |
|---|---|
| `APPDATA` / `ProgramFiles(x86)` 环境变量 | 修复 NuGet `CalculateFolderPath` NPE |
| `-m:1` | 单节点编译，避免 Mecab/TTS 库并行时 OOM |
| `WindowsPackageType=None` + `EnableMsixTooling=false` | 跳过 MSIX 打包（PriGen 在沙箱内缺 DLL） |
| `EnableCoreMrtTooling=false` | 同上，绕 MRT 资源合并 |

另有既有警告 `NU1903`（SQLitePCLRaw.lib.e_sqlite3 2.1.4 漏洞），与本次改动无关。

---

## 7. 回滚

- 功能增量全部在**新表 + 新分支**后面：`DROP TABLE ocr_profile;` + revert 4 个 commit（`d3902fc` / `bae9273` / `d89adb9` / `405713c`）即完全回到现状，无数据迁移负担。
- 若已产生 OCR 游戏行（`transmode=2`），回滚后它们会因旧过滤条件（hookcode 为空）从列表消失，但 `GetGameID` 按路径幂等，无副作用残留。
