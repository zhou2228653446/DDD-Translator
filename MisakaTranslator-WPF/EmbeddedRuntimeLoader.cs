using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MisakaTranslator_WPF
{
    /// <summary>
    /// 单文件运行时依赖加载器：
    /// 1) 在内存中解压加载内嵌的托管 DLL（同时自动完成版本重定向，无需 .exe.config）；
    /// 2) 按需将当前架构的原生 DLL 与辅助进程释放到 LocalAppData 缓存目录，避免污染用户目录。
    /// 注意：本类仅允许依赖 .NET Framework BCL，禁止静态引用任何第三方程序集。
    /// </summary>
    internal static class EmbeddedRuntimeLoader
    {
        private const string DllPrefix = "DDD.Embedded.Dll.";
        private const string NativePrefixX64 = "DDD.Embedded.Native.x64.";
        private const string NativePrefixX86 = "DDD.Embedded.Native.x86.";
        private const string ToolPrefix = "DDD.Embedded.Tool.";
        private const string ModelPrefix = "DDD.Embedded.Model.";
        private const string GzSuffix = ".gz";

        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<string, Assembly> LoadedAssemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        private static Assembly _selfAssembly;
        private static HashSet<string> _resourceNames;
        private static bool _resolverRegistered;
        private static bool _nativePrepared;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static void RegisterAssemblyResolver()
        {
            if (_resolverRegistered) return;
            _resolverRegistered = true;

            // 与原 App.config 等价：避免 HandyControl 窗口 Chrome 在部分系统触发 TargetInvocationException
            try
            {
                AppContext.SetSwitch("Switch.System.Windows.Interop.MouseInput.OptOutOfMoveToChromedWindowFix", true);
                AppContext.SetSwitch("Switch.System.Windows.Interop.MouseInput.DoNotOptOutOfMoveToChromedWindowFix", true);
            }
            catch
            {
                // Ignore if switch unsupported
            }

            _selfAssembly = Assembly.GetExecutingAssembly();
            _resourceNames = new HashSet<string>(_selfAssembly.GetManifestResourceNames(), StringComparer.OrdinalIgnoreCase);
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        public static void PrepareNativeAssets()
        {
            if (_nativePrepared) return;
            _nativePrepared = true;

            if (_selfAssembly == null)
                RegisterAssemblyResolver();

            try
            {
                string verTag = _selfAssembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12);
                string rootDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DDDTranslator",
                    "runtime",
                    verTag);

                string archPrefix = Environment.Is64BitProcess ? NativePrefixX64 : NativePrefixX86;
                string archDir = Path.Combine(rootDir, Environment.Is64BitProcess ? "x64" : "x86");
                Directory.CreateDirectory(archDir);

                string modelDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DDDTranslator",
                    "ocr_models",
                    "ppocrv4");
                bool hasEmbeddedModels = false;

                bool hasNative = false;
                foreach (string resName in _resourceNames)
                {
                    if (resName.StartsWith(archPrefix, StringComparison.OrdinalIgnoreCase) &&
                        resName.EndsWith(GzSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        string fileName = resName.Substring(archPrefix.Length, resName.Length - archPrefix.Length - GzSuffix.Length);
                        string targetPath = Path.Combine(archDir, fileName);
                        ExtractIfNeeded(resName, targetPath);
                        hasNative = true;
                    }
                    else if (resName.StartsWith(ToolPrefix, StringComparison.OrdinalIgnoreCase) &&
                             resName.EndsWith(GzSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        string fileName = resName.Substring(ToolPrefix.Length, resName.Length - ToolPrefix.Length - GzSuffix.Length);
                        string targetPath = Path.Combine(rootDir, fileName);
                        ExtractIfNeeded(resName, targetPath);
                        if (string.Equals(fileName, "KeyboardMouseMonitor.exe", StringComparison.OrdinalIgnoreCase))
                            AppDomain.CurrentDomain.SetData("KeyboardMouseMonitorPath", targetPath);
                    }
                    else if (resName.StartsWith(ModelPrefix, StringComparison.OrdinalIgnoreCase) &&
                             resName.EndsWith(GzSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(modelDir);
                        string fileName = resName.Substring(ModelPrefix.Length, resName.Length - ModelPrefix.Length - GzSuffix.Length);
                        string targetPath = Path.Combine(modelDir, fileName);
                        ExtractIfNeeded(resName, targetPath);
                        hasEmbeddedModels = true;
                    }
                }
                if (hasEmbeddedModels)
                    AppDomain.CurrentDomain.SetData("RapidOcrModelDir", modelDir);

                if (hasNative)
                {
                    SetDllDirectory(archDir);
                    string curPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                    if (curPath.IndexOf(archDir, StringComparison.OrdinalIgnoreCase) < 0)
                        Environment.SetEnvironmentVariable("PATH", archDir + ";" + curPath);

                    // 预加载常用原生依赖，确保即使同目录无 runtimes / x64 文件夹也能直接命中
                    TryPreload(Path.Combine(archDir, "e_sqlite3.dll"));
                    TryPreload(Path.Combine(archDir, "leptonica-1.82.0.dll"));
                    TryPreload(Path.Combine(archDir, "tesseract52.dll"));
                    TryPreload(Path.Combine(archDir, "onnxruntime.dll"));
                }
            }
            catch
            {
                // 若磁盘受限且当前目录原本自带完整 DLL，仍允许降级走默认探测
            }
        }

        private static void TryPreload(string fullPath)
        {
            try
            {
                if (File.Exists(fullPath))
                    LoadLibrary(fullPath);
            }
            catch
            {
                // Ignore preload failure
            }
        }

        private static void ExtractIfNeeded(string resourceName, string targetPath)
        {
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                return;

            using var s = _selfAssembly.GetManifestResourceStream(resourceName);
            if (s == null) return;

            byte[] bytes = DecompressGzip(s);
            string tmpPath = targetPath + ".tmp";
            File.WriteAllBytes(tmpPath, bytes);
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            File.Move(tmpPath, targetPath);
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(args.Name))
                return null;

            string shortName;
            try
            {
                shortName = new AssemblyName(args.Name).Name;
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrEmpty(shortName))
                return null;

            lock (SyncRoot)
            {
                if (LoadedAssemblies.TryGetValue(shortName, out var cached))
                    return cached;

                foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var loadedName = loaded.GetName().Name;
                    if (string.Equals(loadedName, shortName, StringComparison.OrdinalIgnoreCase))
                    {
                        LoadedAssemblies[shortName] = loaded;
                        return loaded;
                    }
                }

                string resName = DllPrefix + shortName + GzSuffix;
                if (_resourceNames == null || !_resourceNames.Contains(resName))
                    return null;

                using var stream = _selfAssembly.GetManifestResourceStream(resName);
                if (stream == null)
                    return null;

                byte[] rawBytes = DecompressGzip(stream);
                var asm = Assembly.Load(rawBytes);
                LoadedAssemblies[shortName] = asm;
                return asm;
            }
        }

        private static byte[] DecompressGzip(Stream compressedStream)
        {
            using var gz = new GZipStream(compressedStream, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            return ms.ToArray();
        }
    }
}
