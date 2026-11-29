using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Input;
using VoiceToHotkey.Models;

namespace VoiceToHotkey.Services;

public sealed class KeystrokeService
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private const ushort SC_LCTRL = 0x1D;
    private const ushort SC_LSHIFT = 0x2A;
    private const ushort SC_LALT = 0x38;
    private const ushort SC_LWIN = 0x5B;

    private const uint MAPVK_VK_TO_VSC_EX = 4;

    private readonly ConcurrentDictionary<Guid, HotKeyBinding> _heldBindings = new();
    private readonly object _macroLock = new();
    private CancellationTokenSource? _macroCts;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, NativeInput[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeInput
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;

        [FieldOffset(0)]
        public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    public static bool IsRunningAsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task ExecuteCommandKeystrokeAsync(VoiceCommandEntry command)
    {
        if (!command.HasValidAction)
            return;

        if (command.MacroSteps.Count > 0)
        {
            await ExecuteMacroSequenceAsync(command.MacroSteps).ConfigureAwait(false);
            return;
        }

        if (command.ActionMode == KeyActionMode.ToggleHold)
        {
            if (_heldBindings.TryRemove(command.Id, out var held))
            {
                SendBindingState(held, keyUp: true);
                command.IsCurrentlyHeld = false;
            }
            else
            {
                var clone = command.Keystroke.Clone();
                _heldBindings[command.Id] = clone;
                SendBindingState(clone, keyUp: false);
                command.IsCurrentlyHeld = true;
            }
            return;
        }

        await PressAndReleaseAsync(command.Keystroke, command.HoldDurationMs).ConfigureAwait(false);
    }

    private async Task ExecuteMacroSequenceAsync(IReadOnlyList<MacroStep> steps)
    {
        var validSteps = steps
            .Where(s => s.Keystroke is not null && !s.Keystroke.IsEmpty)
            .Select(s => s.Clone())
            .ToList();

        if (validSteps.Count == 0)
            return;

        CancellationTokenSource cts;
        lock (_macroLock)
        {
            _macroCts?.Cancel();
            _macroCts?.Dispose();
            cts = new CancellationTokenSource();
            _macroCts = cts;
        }

        var ct = cts.Token;
        try
        {
            for (int i = 0; i < validSteps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var step = validSteps[i];
                int effectiveHoldMs = i > 0 && step.RandomJitterPercent > 0
                    ? ComputeRandomizedDurationMs(step.HoldDurationMs, step.RandomJitterPercent, (Random.Shared.NextDouble() * 2.0) - 1.0, minMs: 10, maxMs: 5000)
                    : step.HoldDurationMs;

                await PressAndReleaseAsync(step.Keystroke, effectiveHoldMs, ct).ConfigureAwait(false);

                if (i < validSteps.Count - 1 && step.DelayAfterMs > 0)
                {
                    int effectiveDelayMs = ComputeRandomizedDurationMs(step.DelayAfterMs, step.RandomJitterPercent, (Random.Shared.NextDouble() * 2.0) - 1.0, minMs: 1, maxMs: 10000);
                    await Task.Delay(effectiveDelayMs, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly on mute, profile switch, or next macro trigger
        }
    }

    public static int ComputeRandomizedDurationMs(int baseMs, int jitterPercent, double unitSample, int minMs = 1, int maxMs = 10000)
    {
        if (baseMs <= 0)
            return 0;

        int clampedPct = Math.Clamp(jitterPercent, 0, 80);
        if (clampedPct == 0)
            return Math.Clamp(baseMs, minMs, maxMs);

        double clampedSample = Math.Clamp(unitSample, -1.0, 1.0);
        double factor = 1.0 + (clampedPct / 100.0) * clampedSample;
        return Math.Clamp((int)Math.Round(baseMs * factor), minMs, maxMs);
    }

    public async Task PressAndReleaseAsync(HotKeyBinding binding, int holdDurationMs = 55, CancellationToken ct = default)
    {
        if (binding.IsEmpty)
            return;

        var modifiers = BuildModifierInputs(binding, keyUp: false);
        try
        {
            if (modifiers.Count > 0)
            {
                DispatchInputs(modifiers);
                await Task.Delay(8, ct).ConfigureAwait(false);
            }

            var downInput = BuildPrimaryInput(binding, keyUp: false);
            DispatchInputs([downInput]);

            await Task.Delay(Math.Clamp(holdDurationMs, 10, 5000), ct).ConfigureAwait(false);

            var upInput = BuildPrimaryInput(binding, keyUp: true);
            DispatchInputs([upInput]);

            if (modifiers.Count > 0)
            {
                await Task.Delay(5, ct).ConfigureAwait(false);
                var modifiersUp = BuildModifierInputs(binding, keyUp: true);
                DispatchInputs(modifiersUp);
            }
        }
        catch (OperationCanceledException)
        {
            SendBindingState(binding, keyUp: true);
            throw;
        }
    }

    public void ReleaseAllHeldKeys()
    {
        lock (_macroLock)
        {
            _macroCts?.Cancel();
            _macroCts?.Dispose();
            _macroCts = null;
        }

        foreach (var kvp in _heldBindings.ToArray())
        {
            if (_heldBindings.TryRemove(kvp.Key, out var binding))
                SendBindingState(binding, keyUp: true);
        }
    }

    private static void SendBindingState(HotKeyBinding binding, bool keyUp)
    {
        var inputs = new List<NativeInput>(5);
        if (!keyUp)
        {
            inputs.AddRange(BuildModifierInputs(binding, keyUp: false));
            inputs.Add(BuildPrimaryInput(binding, keyUp: false));
        }
        else
        {
            inputs.Add(BuildPrimaryInput(binding, keyUp: true));
            inputs.AddRange(BuildModifierInputs(binding, keyUp: true));
        }
        DispatchInputs(inputs);
    }

    private static List<NativeInput> BuildModifierInputs(HotKeyBinding binding, bool keyUp)
    {
        var list = new List<NativeInput>(4);
        if (binding.Ctrl) list.Add(CreateScanCodeInput(SC_LCTRL, isExtended: false, keyUp));
        if (binding.Alt) list.Add(CreateScanCodeInput(SC_LALT, isExtended: false, keyUp));
        if (binding.Shift) list.Add(CreateScanCodeInput(SC_LSHIFT, isExtended: false, keyUp));
        if (binding.Win) list.Add(CreateScanCodeInput(SC_LWIN, isExtended: true, keyUp));

        if (keyUp)
            list.Reverse();

        return list;
    }

    private static NativeInput BuildPrimaryInput(HotKeyBinding binding, bool keyUp)
    {
        if (binding.InputType == TriggerInputType.Mouse)
        {
            var (flags, data) = binding.MouseButton switch
            {
                1 => (keyUp ? MOUSEEVENTF_LEFTUP : MOUSEEVENTF_LEFTDOWN, 0u),
                2 => (keyUp ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_RIGHTDOWN, 0u),
                3 => (keyUp ? MOUSEEVENTF_MIDDLEUP : MOUSEEVENTF_MIDDLEDOWN, 0u),
                4 => (keyUp ? MOUSEEVENTF_XUP : MOUSEEVENTF_XDOWN, XBUTTON1),
                5 => (keyUp ? MOUSEEVENTF_XUP : MOUSEEVENTF_XDOWN, XBUTTON2),
                _ => (0u, 0u)
            };

            return new NativeInput
            {
                Type = INPUT_MOUSE,
                Union = new InputUnion
                {
                    Mouse = new MouseInput
                    {
                        Flags = flags,
                        MouseData = data
                    }
                }
            };
        }

        return CreateScanCodeInput(binding.ScanCode, binding.IsExtended, keyUp);
    }

    public static NativeInput CreateScanCodeInput(ushort scanCode, bool isExtended, bool keyUp)
    {
        uint flags = KEYEVENTF_SCANCODE;
        if (isExtended)
            flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp)
            flags |= KEYEVENTF_KEYUP;

        return new NativeInput
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = scanCode,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = 0
                }
            }
        };
    }

    private static void DispatchInputs(IReadOnlyList<NativeInput> inputs)
    {
        if (inputs.Count == 0)
            return;

        var arr = inputs as NativeInput[] ?? inputs.ToArray();
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>());
    }

    public static HotKeyBinding CreateFromWpfKey(Key wpfKey, ModifierKeys modifiers)
    {
        var realKey = wpfKey == Key.System ? Key.LeftAlt : wpfKey;
        int vk = KeyInterop.VirtualKeyFromKey(realKey);
        var (scanCode, isExtended) = ResolveScanCodeFromVirtualKey(vk, realKey);

        bool isModifierKeyItself = realKey is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin;

        return new HotKeyBinding
        {
            InputType = TriggerInputType.Keyboard,
            VirtualKey = vk,
            ScanCode = scanCode,
            IsExtended = isExtended,
            Ctrl = !isModifierKeyItself && modifiers.HasFlag(ModifierKeys.Control),
            Shift = !isModifierKeyItself && modifiers.HasFlag(ModifierKeys.Shift),
            Alt = !isModifierKeyItself && modifiers.HasFlag(ModifierKeys.Alt),
            Win = !isModifierKeyItself && modifiers.HasFlag(ModifierKeys.Windows),
            KeyName = FormatFriendlyKeyName(realKey)
        };
    }

    public static (ushort ScanCode, bool IsExtended) ResolveScanCodeFromVirtualKey(int vk, Key? wpfKey = null)
    {
        uint raw = MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC_EX);
        ushort scan = (ushort)(raw & 0xFF);
        bool extended = ((raw >> 8) & 0xFF) is 0xE0 or 0xE1;

        if (wpfKey is Key.Insert or Key.Delete or Key.Home or Key.End
            or Key.PageUp or Key.PageDown
            or Key.Left or Key.Right or Key.Up or Key.Down
            or Key.RightCtrl or Key.RightAlt or Key.LWin or Key.RWin
            or Key.Divide or Key.PrintScreen)
        {
            extended = true;
        }

        // Fallback if OS layout did not return extended scan code
        if (scan == 0)
        {
            uint basic = MapVirtualKey((uint)vk, 0);
            scan = (ushort)(basic & 0xFF);
        }

        return (scan, extended);
    }

    public static string FormatFriendlyKeyName(Key key) => key switch
    {
        Key.Space => "Espacio",
        Key.Return => "Enter",
        Key.Escape => "Esc",
        Key.Back => "Backspace",
        Key.Tab => "Tab",
        Key.Capital => "CapsLock",
        Key.LeftShift => "LShift",
        Key.RightShift => "RShift",
        Key.LeftCtrl => "LCtrl",
        Key.RightCtrl => "RCtrl",
        Key.LeftAlt => "LAlt",
        Key.RightAlt => "RAlt",
        Key.Up => "Flecha Arriba",
        Key.Down => "Flecha Abajo",
        Key.Left => "Flecha Izq",
        Key.Right => "Flecha Der",
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => $"Num{(int)(key - Key.NumPad0)}",
        _ => key.ToString()
    };
}
