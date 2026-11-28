using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace MisakaTranslator_WPF
{
    static internal class Program
    {
        private const string InstanceMutexName = @"Local\MisakaTranslator_SingleInstance_Mutex";
        private const string WakeEventName = @"Local\MisakaTranslator_WakeMainWindow_Event";

        static unsafe bool IsElevated()
        {
            HANDLE hToken = HANDLE.Null;
            TOKEN_ELEVATION tokenType = new()
            {
                TokenIsElevated = 0
            };
            if (PInvoke.OpenProcessToken((HANDLE)Process.GetCurrentProcess().Handle, TOKEN_ACCESS_MASK.TOKEN_ALL_ACCESS, &hToken))
            {
                PInvoke.GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenElevation, &tokenType, (uint)Marshal.SizeOf(tokenType), out var _);
                PInvoke.CloseHandle(hToken);
            }
            return (BOOL)(int)tokenType.TokenIsElevated;
        }

        static unsafe bool CanElevate()
        {
            HANDLE hToken = HANDLE.Null;
            TOKEN_ELEVATION_TYPE tokenType = 0;
            if (PInvoke.OpenProcessToken((HANDLE)Process.GetCurrentProcess().Handle, TOKEN_ACCESS_MASK.TOKEN_ALL_ACCESS, &hToken))
            {
                PInvoke.GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenElevationType, &tokenType, sizeof(TOKEN_ELEVATION_TYPE), out var _);
                PInvoke.CloseHandle(hToken);
            }
            return tokenType == TOKEN_ELEVATION_TYPE.TokenElevationTypeLimited;
        }

        static bool RunElevate()
        {
            ProcessStartInfo elevationInfo = new()
            {
                FileName = Process.GetCurrentProcess().MainModule?.FileName ?? Process.GetCurrentProcess().ProcessName,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.CurrentDirectory
            };
            try
            {
                Process.Start(elevationInfo);
                Environment.Exit(0);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool SignalExistingInstance()
        {
            try
            {
                if (Mutex.TryOpenExisting(InstanceMutexName, MutexRights.Synchronize, out var existing))
                {
                    existing.Dispose();
                    WakeExistingInstance();
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                WakeExistingInstance();
                return true;
            }
            catch
            {
                // No existing mutex
            }
            return false;
        }

        private static void WakeExistingInstance()
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(WakeEventName, EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize);
                ev.Set();
            }
            catch
            {
                // Ignore if event isn't ready yet
            }
        }

        private static MutexSecurity CreateSharedMutexSecurity()
        {
            var sec = new MutexSecurity();
            var userSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            sec.AddAccessRule(new MutexAccessRule(userSid, MutexRights.FullControl, AccessControlType.Allow));
            return sec;
        }

        private static EventWaitHandleSecurity CreateSharedEventSecurity()
        {
            var sec = new EventWaitHandleSecurity();
            var userSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            sec.AddAccessRule(new EventWaitHandleAccessRule(userSid, EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize, AccessControlType.Allow));
            return sec;
        }

        [STAThread]
        static void Main()
        {
            EmbeddedRuntimeLoader.RegisterAssemblyResolver();

            string exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exePath))
                Environment.CurrentDirectory = Path.GetDirectoryName(exePath);

            // 若已有实例在运行，直接唤醒主界面并退出（不弹出 UAC 提示）
            if (SignalExistingInstance())
                return;

            if (CanElevate())
            {
                RunElevate();
            }

            using var instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew, CreateSharedMutexSecurity());
            if (!createdNew)
            {
                WakeExistingInstance();
                return;
            }

            EmbeddedRuntimeLoader.PrepareNativeAssets();
            RunApplication();
            GC.KeepAlive(instanceMutex);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunApplication()
        {
            using var wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName, out _, CreateSharedEventSecurity());
            var listener = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        wakeEvent.WaitOne();
                        var app = Application.Current;
                        app?.Dispatcher?.BeginInvoke((Action)(() =>
                        {
                            MainWindow.Instance?.ShowMainWindow();
                        }));
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch
                    {
                        // Ignore transient dispatch error
                    }
                }
            })
            {
                IsBackground = true,
                Name = "SingleInstanceWakeListener"
            };
            listener.Start();

            App.Main();
        }
    }
}
