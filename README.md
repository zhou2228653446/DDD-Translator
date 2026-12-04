<h1 align="center">
  DDD截图·翻译助手 (DDD Translator)
</h1>

<p align="center">
  <b>集成专业截图贴图、取色标注、OCR 原图译文回填、大模型/多引擎实时翻译与游戏 Hook 的 Windows 桌面工具</b>
  <br>
  <b>单文件绿色便携（~36.9 MB，内置离线高精度 OCR） | .NET Framework 4.7.2 | GPL-3.0</b>
</p>

<p align="center">
  <a href="/README.md">中文</a> •
  <a href="/README_EN.md">English</a>
</p>

> 本项目基于开源项目 [hanmin0822/MisakaTranslator](https://github.com/hanmin0822/MisakaTranslator) 深度重构与持续演进（原上游已停更），定位升级为集**日常效率截图贴图**与**跨语言实时翻译 / 原图译文回填**于一体的 Windows 桌面助手。

---

## 核心特性

### 1. 专业截图、标注与取色
* **智能窗口与 UI 节点捕捉**：自动识别桌面窗口与 UI 元素层级，滚轮一键切换父/子容器探测深度。
* **完整标注工具链**：支持矩形、椭圆、箭头、画笔、马克笔（Highlighter）、马赛克、高斯模糊、文字、序号步进标记，支持撤销/重做及二次选中、拖拽移动、样式修改、`Ctrl+拖拽` 复制与 `Delete` 删除。
* **高级选区操控**：支持圆角透明截图（保留真实 Alpha 通道）、历史选区回放（`,` / `.` 或 `<` / `>`）、比例锁定（`A` 切换自由 / `1:1` / `16:9` / `4:3`，`Shift` 拖拽正方形）、手工输入像素宽高（点击尺寸徽章或 `F2`）、原地刷新截取（`F5` / `Ctrl+F5` 延迟 3 秒）。
* **像素级取色与解码**：实时十字放大镜吸管取色；自动识别并解码截图内的二维码与条形码（基于 ZXing.Net）。
* **便捷导出与防误触**：支持真透明 PNG 与文件对象复制（`Ctrl+Alt+C` FileDrop）；支持配置全屏/游戏忽略进程名单，避免游戏内误触全局热键。

### 2. 贴图与多贴图协同
* **桌面置顶贴图（PinWindow）**：支持自由缩放、透明度调节、局部裁剪、缩略图折叠/展开（`M`）以及 `White` / `Transparent` / `Checker`（棋盘格）/ `Dark` 四种查看底色。
* **多贴图编排**：支持 `Ctrl+Click` 多选、`Ctrl+A` 全选，同步联动平移、左对齐/顶对齐、水平均匀分布、网格平铺、批量透明度与批量关闭，以及 `H` 键 Solo 独奏模式（隐藏其他贴图与无损恢复）。

### 3. 微信同款本地提字、OCR 回填与漫画辅助
* **微信同款看图局部划词提字（纯离线）**：截图点「提字 (`E`)」或贴图按 `E` 即可直接在图上用鼠标**按字精准拖拽划选**局部文字、`Ctrl+C` 仅复制选中片段；内置 **PP-OCRv4 Mobile ONNX** 离线引擎（与 ONNX Runtime 打包进单文件，完全免模型下载、零联网、不走大模型），也可兼容 **Windows OCR** / **TesseractOCR**。
* **智能原图回填（Backfill）**：结合采样背景色修补、区域背景重绘、字体大小与对齐方式自适应拟合，将译文自然回填至原图对应位置并直接贴图对照。
* **漫画翻译阅读**：支持键盘翻页、右开本模式、`Ctrl+滚轮` 缩放、页码指示、预加载缓存与阅读位置记忆。

### 4. 大模型（LLM）与传统多引擎翻译
* **多大模型接入**：内置 LLM 服务架构（支持 OpenAI 兼容接口与 Anthropic 接口、多 Profile 管理、流式响应与模型目录配置）。
* **丰富传统引擎与游戏 Hook**：兼容原有各类在线/离线翻译引擎、MeCab 分词词典、Textractor 游戏文本 Hook 抓取、SQL 参数化游戏库与可配置文本修复/语音朗读（TTS）。

### 5. 单文件绿色打包
* 基于 `net472` 采用嵌入式压缩资源与启动期动态加载方案（[EmbeddedRuntimeLoader.cs](MisakaTranslator-WPF/EmbeddedRuntimeLoader.cs)），将托管依赖、原生运行库（含 `onnxruntime.dll`）与 **PP-OCRv4 离线模型**一并打入单个 `DDD截图·翻译助手.exe`（约 36.9 MB），在安装有 .NET Framework 4.7.2+ 的 Windows 10/11 上拷贝单文件即完全断网开箱即用。

---

## 从源码构建

* **运行库 / SDK**：需要 .NET SDK 搭配 `.NET Framework 4.7.2` 开发包（Windows）。
* **编译与打包 Release 单文件**：

```powershell
dotnet build MisakaTranslator-WPF/MisakaTranslator-WPF.csproj -c Release -f net472
```

* 编译完成后，单一可执行文件会输出到 `MisakaTranslator-WPF/bin/Release/net472/publish/DDD截图·翻译助手.exe`。
* 如需使用离线 **TesseractOCR**，请将对应 `.traineddata` 语言包放在可执行文件同级的 `tessdata/` 目录；如需自定义 Python 修复插件，请保留同级 `textRepairPlugins/` 目录。

---

## 致谢与上游项目

本项目继承自 **MisakaTranslator**（GPL-3.0），感谢原项目作者与所有贡献者，以及以下开源组件：

* [hanmin0822/MisakaTranslator](https://github.com/hanmin0822/MisakaTranslator)
* [HandyOrg/HandyControl](https://github.com/HandyOrg/HandyControl) · [micjahn/ZXing.Net](https://github.com/micjahn/ZXing.Net) · [aloneguid/config](https://github.com/aloneguid/config)
* [Artikash/Textractor](https://github.com/Artikash/Textractor) · [lgztx96/texthost](https://github.com/lgztx96/texthost)
* [charlesw/tesseract](https://github.com/charlesw/tesseract/) · [kekyo/MeCab.DotNet](https://github.com/kekyo/MeCab.DotNet)
