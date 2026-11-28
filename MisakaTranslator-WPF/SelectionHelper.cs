#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MisakaTranslator_WPF
{
    /// <summary>
    /// 桌面划词文本捕获助手（通过模拟 Ctrl+C 并检测剪贴板序列号变化实现）。
    /// </summary>
    public static class SelectionHelper
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_MENU = 0x12; // Alt
        private const ushort VK_C = 0x43;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public static async Task<(string? Text, bool FromSelection)> TryCaptureSelectedTextAsync()
        {
            // 等待用户松开触发热键时可能按住的修饰键（Alt / Shift / Ctrl），避免发送 Ctrl+Alt+C
            for (int i = 0; i < 15; i++)
            {
                bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                if (!altDown && !shiftDown) break;
                await Task.Delay(20);
            }

            uint seqBefore = GetClipboardSequenceNumber();

            // 释放可能残留的 Alt/Shift/Ctrl，再按下 Ctrl+C
            var inputs = new[]
            {
                KeyInput(VK_MENU, true),
                KeyInput(VK_SHIFT, true),
                KeyInput(VK_CONTROL, false),
                KeyInput(VK_C, false),
                KeyInput(VK_C, true),
                KeyInput(VK_CONTROL, true)
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));

            // 最多等待 ~200ms 看目标程序是否响应 Ctrl+C 写入剪贴板
            bool changed = false;
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(20);
                if (GetClipboardSequenceNumber() != seqBefore)
                {
                    changed = true;
                    break;
                }
            }

            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    var text = System.Windows.Clipboard.GetText();
                    if (!string.IsNullOrWhiteSpace(text))
                        return (text.Trim(), changed);
                }
            }
            catch
            {
                // Clipboard locked transiently
            }

            return (null, false);
        }

        private static INPUT KeyInput(ushort vk, bool keyUp) => new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }
}
