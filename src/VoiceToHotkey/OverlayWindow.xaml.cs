using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VoiceToHotkey.Models;
using VoiceToHotkey.Services;

namespace VoiceToHotkey;

public partial class OverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const int VK_CONTROL = 0x11;

    private static readonly SolidColorBrush NormalRingBrush = new((Color)ColorConverter.ConvertFromString("#C89B3C"));
    private static readonly SolidColorBrush CtrlReadyRingBrush = new((Color)ColorConverter.ConvertFromString("#FDE68A"));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly DispatcherTimer _toastHideTimer;
    private readonly DispatcherTimer _ctrlWatchdogTimer;
    private bool _isClickThrough = true;
    private bool _isCtrlHeld;
    private bool _isDraggingOrb;
    private nint _hwnd;

    public event Action<double, double>? PositionChanged;

    public OverlayWindow()
    {
        InitializeComponent();

        _toastHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1550)
        };
        _toastHideTimer.Tick += ToastHideTimer_Tick;

        _ctrlWatchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(85)
        };
        _ctrlWatchdogTimer.Tick += (_, _) =>
        {
            bool ctrlNow = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
            SetCtrlModifierHeld(ctrlNow);
        };

        SourceInitialized += OverlayWindow_SourceInitialized;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                bool ctrlNow = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                SetCtrlModifierHeld(ctrlNow);
                _ctrlWatchdogTimer.Start();
            }
            else
            {
                _ctrlWatchdogTimer.Stop();
            }
        };
        Closed += (_, _) => _ctrlWatchdogTimer.Stop();
    }

    private void OverlayWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowStyles();
    }

    public void ApplyPosition(double left, double top)
    {
        double screenLeft = SystemParameters.VirtualScreenLeft;
        double screenTop = SystemParameters.VirtualScreenTop;
        double screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        double screenBottom = screenTop + SystemParameters.VirtualScreenHeight;

        if (left < 0 || top < 0 || double.IsNaN(left) || double.IsNaN(top))
        {
            var area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left + 20, area.Right - 280);
            Top = area.Top + 42;
            return;
        }

        Left = Math.Clamp(left, screenLeft, Math.Max(screenLeft, screenRight - 90));
        Top = Math.Clamp(top, screenTop, Math.Max(screenTop, screenBottom - 80));
    }

    public static bool ShouldEnableWin32ClickThrough(bool isLockedClickThrough, bool isCtrlHeld, bool isDraggingOrb) =>
        isLockedClickThrough && !isCtrlHeld && !isDraggingOrb;

    public void SetClickThrough(bool clickThrough)
    {
        _isClickThrough = clickThrough;
        UpdateDragAffordance();
        ApplyWindowStyles();
    }

    public void SetCtrlModifierHeld(bool ctrlHeld)
    {
        if (_isCtrlHeld == ctrlHeld)
            return;

        _isCtrlHeld = ctrlHeld;
        UpdateDragAffordance();
        ApplyWindowStyles();
    }

    private void UpdateDragAffordance()
    {
        // Keep the floating badge hidden while Ctrl is held in-game to avoid shifting the orb layout.
        UnlockBadge.Visibility = _isClickThrough ? Visibility.Collapsed : Visibility.Visible;

        bool canDragNow = !_isClickThrough || _isCtrlHeld || _isDraggingOrb;
        MiniOrbHitGrid.Cursor = canDragNow ? Cursors.SizeAll : Cursors.Arrow;

        bool highlightCtrlReady = _isClickThrough && (_isCtrlHeld || _isDraggingOrb);
        MiniOuterRing.Stroke = highlightCtrlReady ? CtrlReadyRingBrush : NormalRingBrush;
        MiniOuterRing.StrokeThickness = highlightCtrlReady ? 2.2 : 1.2;
    }

    private void ApplyWindowStyles()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (ShouldEnableWin32ClickThrough(_isClickThrough, _isCtrlHeld, _isDraggingOrb))
            exStyle |= WS_EX_TRANSPARENT;
        else
            exStyle &= ~WS_EX_TRANSPARENT;

        _ = SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new nint(exStyle));
    }

    public void UpdateState(TrayVisualState state, CommandLanguage activeLang)
    {
        string langTag = activeLang == CommandLanguage.English ? "EN" : "ES";
        MiniLangText.Text = state == TrayVisualState.Muted ? "🔇" : langTag;

        switch (state)
        {
            case TrayVisualState.Muted:
                SetMiniPalette("#FEE2E2", "#DC2626", "#2A0608", "#EF4444");
                break;
            case TrayVisualState.PushToTalkActive:
                SetMiniPalette("#FEF9C3", "#22C55E", "#052E16", "#34D399");
                break;
            case TrayVisualState.PushToTalkReady:
                SetMiniPalette("#EFF6FF", "#2563EB", "#061229", "#3B82F6");
                break;
            default:
                SetMiniPalette("#ECFDF5", "#10B981", "#021C15", "#10B981");
                break;
        }
    }

    private void SetMiniPalette(string centerHex, string midHex, string edgeHex, string glowHex)
    {
        MiniCenterStop.Color = (Color)ColorConverter.ConvertFromString(centerHex);
        MiniMidStop.Color = (Color)ColorConverter.ConvertFromString(midHex);
        MiniEdgeStop.Color = (Color)ColorConverter.ConvertFromString(edgeHex);
        MiniOrbGlow.Color = (Color)ColorConverter.ConvertFromString(glowHex);
    }

    public void UpdateAudioLevel(double normalizedLevel)
    {
        if (!IsVisible)
            return;

        double clamped = Math.Clamp(normalizedLevel, 0.0, 1.0);
        double scale = 0.68 + (clamped * 0.56);
        MiniOrbScale.ScaleX = scale;
        MiniOrbScale.ScaleY = scale;
        MiniOrbGlow.BlurRadius = 12.0 + (clamped * 16.0);
    }

    public void ShowCommandToast(string phrase, string keystrokeDisplay)
    {
        ToastPhraseText.Text = phrase;
        ToastActionText.Text = keystrokeDisplay;

        ToastBanner.BeginAnimation(OpacityProperty, null);
        ToastBanner.Visibility = Visibility.Visible;
        ToastBanner.Opacity = 1.0;

        _toastHideTimer.Stop();
        _toastHideTimer.Start();
    }

    private void ToastHideTimer_Tick(object? sender, EventArgs e)
    {
        _toastHideTimer.Stop();

        var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(260));
        fade.Completed += (_, _) =>
        {
            if (!_toastHideTimer.IsEnabled)
                ToastBanner.Visibility = Visibility.Collapsed;
        };
        ToastBanner.BeginAnimation(OpacityProperty, fade);
    }

    private void RootDragSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        bool ctrlDownNow = _isCtrlHeld
                           || (Keyboard.Modifiers & ModifierKeys.Control) != 0
                           || (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;

        if (_isClickThrough && !ctrlDownNow)
            return;

        _isDraggingOrb = true;
        UpdateDragAffordance();
        ApplyWindowStyles();

        try
        {
            DragMove();
            PositionChanged?.Invoke(Left, Top);
        }
        catch
        {
            // Ignore drag release edge case
        }
        finally
        {
            _isDraggingOrb = false;
            _isCtrlHeld = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
            UpdateDragAffordance();
            ApplyWindowStyles();
        }
    }
}
