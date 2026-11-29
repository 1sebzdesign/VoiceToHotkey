using System.Diagnostics;
using System.Runtime.InteropServices;
using VoiceToHotkey.Models;

namespace VoiceToHotkey.Services;

public sealed class GlobalInputHookService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;

    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_SHIFT = 0x10;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private delegate nint LowLevelHookProc(int nCode, nint wParam, nint lParam);

    // Keep delegates alive for the lifetime of the service so GC never collects native callbacks
    private readonly LowLevelHookProc _keyboardProc;
    private readonly LowLevelHookProc _mouseProc;

    private nint _keyboardHookId;
    private nint _mouseHookId;
    private bool _muteKeyDownLatch;
    private bool _pttActive;
    private bool _ctrlPressed;

    public HotKeyBinding MuteToggleBinding { get; set; } = new();
    public HotKeyBinding PushToTalkBinding { get; set; } = new();

    /// <summary>
    /// Temporarily suspends hotkey triggers while the user is recording a new key in the UI.
    /// </summary>
    public bool IsSuspended { get; set; }

    public bool IsPushToTalkPressed => _pttActive;

    public event Action? MuteToggleTriggered;
    public event Action<bool>? PushToTalkStateChanged;
    public event Action<bool>? CtrlModifierStateChanged;

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int ptX;
        public int ptY;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    public GlobalInputHookService()
    {
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public void InstallHooks()
    {
        if (_keyboardHookId != 0)
            return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        nint moduleHandle = GetModuleHandle(curModule?.ModuleName);

        _keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, moduleHandle, 0);
        _mouseHookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, moduleHandle, 0);
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;

            if (isDown || isUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                if (info.vkCode is VK_CONTROL or VK_LCONTROL or VK_RCONTROL)
                {
                    bool otherCtrlDown = info.vkCode == VK_LCONTROL
                        ? IsVirtKeyDown(VK_RCONTROL)
                        : info.vkCode == VK_RCONTROL
                            ? IsVirtKeyDown(VK_LCONTROL)
                            : false;
                    bool nowCtrl = isDown || otherCtrlDown;
                    if (nowCtrl != _ctrlPressed)
                    {
                        _ctrlPressed = nowCtrl;
                        CtrlModifierStateChanged?.Invoke(nowCtrl);
                    }
                }

                if (!IsSuspended)
                {
                    // Check Mute Toggle
                    if (MuteToggleBinding.InputType == TriggerInputType.Keyboard && !MuteToggleBinding.IsEmpty)
                    {
                        if (MatchesKeyboardBinding(MuteToggleBinding, info.vkCode, info.scanCode, checkModifiers: isDown))
                        {
                            if (isDown && !_muteKeyDownLatch)
                            {
                                _muteKeyDownLatch = true;
                                MuteToggleTriggered?.Invoke();
                            }
                            else if (isUp)
                            {
                                _muteKeyDownLatch = false;
                            }
                        }
                    }

                    // Check Push-To-Talk
                    if (PushToTalkBinding.InputType == TriggerInputType.Keyboard && !PushToTalkBinding.IsEmpty)
                    {
                        if (MatchesKeyboardBinding(PushToTalkBinding, info.vkCode, info.scanCode, checkModifiers: isDown))
                        {
                            SetPttState(isDown);
                        }
                    }
                }
            }
        }

        return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && !IsSuspended)
        {
            int msg = (int)wParam;
            int button = 0;
            bool isDown = false;
            bool isUp = false;

            if (msg is WM_MBUTTONDOWN or WM_MBUTTONUP)
            {
                button = 3;
                isDown = msg == WM_MBUTTONDOWN;
                isUp = msg == WM_MBUTTONUP;
            }
            else if (msg is WM_XBUTTONDOWN or WM_XBUTTONUP)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                ushort xBtn = (ushort)((info.mouseData >> 16) & 0xFFFF);
                button = xBtn == 1 ? 4 : xBtn == 2 ? 5 : 0;
                isDown = msg == WM_XBUTTONDOWN;
                isUp = msg == WM_XBUTTONUP;
            }

            if (button != 0)
            {
                if (MuteToggleBinding.InputType == TriggerInputType.Mouse
                    && MuteToggleBinding.MouseButton == button
                    && (!isDown || ModifiersMatch(MuteToggleBinding)))
                {
                    if (isDown && !_muteKeyDownLatch)
                    {
                        _muteKeyDownLatch = true;
                        MuteToggleTriggered?.Invoke();
                    }
                    else if (isUp)
                    {
                        _muteKeyDownLatch = false;
                    }
                }

                if (PushToTalkBinding.InputType == TriggerInputType.Mouse
                    && PushToTalkBinding.MouseButton == button)
                {
                    if (isDown && ModifiersMatch(PushToTalkBinding))
                        SetPttState(true);
                    else if (isUp)
                        SetPttState(false);
                }
            }
        }

        return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private static bool MatchesKeyboardBinding(HotKeyBinding binding, uint vkCode, uint scanCode, bool checkModifiers)
    {
        bool primaryMatches = (binding.VirtualKey != 0 && binding.VirtualKey == (int)vkCode)
                              || (binding.ScanCode != 0 && binding.ScanCode == (ushort)(scanCode & 0xFF));

        if (!primaryMatches)
            return false;

        return !checkModifiers || ModifiersMatch(binding);
    }

    private static bool ModifiersMatch(HotKeyBinding binding)
    {
        if (binding.Ctrl != IsVirtKeyDown(VK_CONTROL)) return false;
        if (binding.Shift != IsVirtKeyDown(VK_SHIFT)) return false;
        if (binding.Alt != IsVirtKeyDown(VK_MENU)) return false;
        if (binding.Win != (IsVirtKeyDown(VK_LWIN) || IsVirtKeyDown(VK_RWIN))) return false;
        return true;
    }

    private static bool IsVirtKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private void SetPttState(bool active)
    {
        if (_pttActive == active)
            return;

        _pttActive = active;
        PushToTalkStateChanged?.Invoke(active);
    }

    public void Dispose()
    {
        if (_keyboardHookId != 0)
        {
            UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = 0;
        }

        if (_mouseHookId != 0)
        {
            UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = 0;
        }
    }
}
