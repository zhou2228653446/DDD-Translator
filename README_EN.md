<h1 align="center">
  DDD Translator (DDD截图·翻译助手)
</h1>

<p align="center">
  <b>All-in-One Windows Screenshot, Pinning, Annotation, OCR Image Backfill, LLM & Real-time Translation Utility</b>
  <br>
  <b>Single-File Portable (~36.9 MB, Built-in Offline PP-OCRv4) | .NET Framework 4.7.2 | GPL-3.0</b>
</p>

<p align="center">
  <a href="/README.md">中文</a> •
  <a href="/README_EN.md">English</a>
</p>

> Deeply refactored and extended from [hanmin0822/MisakaTranslator](https://github.com/hanmin0822/MisakaTranslator) (upstream archived, GPL-3.0), evolving into a lightweight desktop utility combining pro-grade screen capture/pinning with OCR image backfill and LLM/multi-engine translation.

---

## Key Features

### 1. Pro Screenshot, Annotation & Color Picker
* **Window & UI Hierarchy Snapping**: Automatically detects desktop windows and UI automation bounds; scroll wheel switches container depth.
* **Complete Annotation Suite**: Rectangle, Ellipse, Arrow, Freehand Pen, Highlighter, Mosaic, Gaussian Blur, Text, and Step Counter with Undo/Redo, secondary selection/moving/restyling, `Ctrl+Drag` duplication, and `Delete`.
* **Precision Capture Controls**: True-alpha rounded-corner capture, snip selection history replay (`,` / `.` or `<` / `>`), aspect ratio lock (`A` to cycle Free / `1:1` / `16:9` / `4:3`, or hold `Shift`), manual pixel W×H input (`F2` or click size badge), and instant/3s-delayed in-place refresh (`F5` / `Ctrl+F5`).
* **Pixel Magnifier & Barcode Decoding**: Live pixel color picker and automatic QR/barcode decoding via `ZXing.Net`.
* **Workflow Friendly**: Real-transparent PNG & `FileDrop` clipboard export (`Ctrl+Alt+C`), plus foreground process ignore list for fullscreen apps/games.

### 2. Sticky Pins & Multi-Pin Synergy
* **PinWindow**: Free zoom, opacity control, in-pin cropping, thumbnail collapse (`M`), and `White` / `Transparent` / `Checker` / `Dark` canvas backgrounds.
* **Group Coordination**: `Ctrl+Click` multi-select, `Ctrl+A` select all, synchronized multi-pin dragging, batch align left/top, distribute horizontally, tile in grid, batch opacity/close, and `H` Solo mode with lossless restore.

### 3. WeChat-Style Local Text Selection, In-Image Backfill & Comic Mode
* **Character-Level Mouse Text Selection (100% Offline)**: Press `E` or click **提字** on capture/pin to drag-select exact substrings directly on top of the image without invoking any LLM; powered by embedded **PP-OCRv4 Mobile ONNX** via ONNX Runtime, plus **Windows OCR** & **TesseractOCR** support.
* **Smart Translation Backfill**: Samples local background colors and adapts typography/alignment to seamlessly render translated text back onto screenshots.
* **Comic Reader Enhancements**: Keyboard navigation, right-to-left binding mode, `Ctrl+Wheel` zoom, page indicator, preloading cache, and reading progress memory.

### 4. LLM & Multi-Engine Translation + Game Hook
* **LLM Providers**: Supports OpenAI-compatible and Anthropic APIs with profile management, streaming responses, and model catalog presets.
* **Legacy Engines & Game Hook**: Retains classic online/offline translators, MeCab dictionary lookup, Textractor text hooking, parameterized SQLite game library, Python text repair plugins, and TTS.

### 5. Single-File Portable Distribution
* Bundles managed assemblies, architecture-specific native DLLs (including `onnxruntime.dll`), `KeyboardMouseMonitor.exe`, and **PP-OCRv4 ONNX models** as compressed embedded resources ([EmbeddedRuntimeLoader.cs](MisakaTranslator-WPF/EmbeddedRuntimeLoader.cs)), producing a zero-dependency ~36.9 MB `DDD截图·翻译助手.exe` targeting Windows 10/11 with `.NET Framework 4.7.2+`.

---

## Build from Source

```powershell
dotnet build MisakaTranslator-WPF/MisakaTranslator-WPF.csproj -c Release -f net472
```

Output single-file binary: `MisakaTranslator-WPF/bin/Release/net472/publish/DDD截图·翻译助手.exe`.

For optional offline Tesseract OCR or custom Python repair scripts, place `tessdata/` and/or `textRepairPlugins/` next to the `.exe`.

---

## Credits & License

Licensed under **GPL-3.0**, built upon [hanmin0822/MisakaTranslator](https://github.com/hanmin0822/MisakaTranslator) and open-source libraries including `HandyControl`, `ZXing.Net`, `Config.Net`, `Textractor`, `tesseract`, and `MeCab.DotNet`.
