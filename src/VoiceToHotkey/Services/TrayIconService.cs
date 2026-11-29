using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using VoiceToHotkey.Models;

namespace VoiceToHotkey.Services;

public enum TrayVisualState
{
    Idle,
    Listening,
    Muted,
    PushToTalkReady,
    PushToTalkActive
}

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _muteMenuItem;
    private readonly ToolStripMenuItem _overlayMenuItem;
    private readonly ToolStripMenuItem _spanishLangMenuItem;
    private readonly ToolStripMenuItem _englishLangMenuItem;
    private readonly ToolStripMenuItem _continuousMenuItem;
    private readonly ToolStripMenuItem _pttMenuItem;
    private readonly Bitmap? _grimoireBaseBitmap;
    private Icon? _currentIcon;

    public event Action? OpenRequested;
    public event Action? ToggleMuteRequested;
    public event Action? ToggleOverlayRequested;
    public event Action<CommandLanguage>? LanguageChangeRequested;
    public event Action<ListeningMode>? ModeChangeRequested;
    public event Action? SupportRequested;
    public event Action? ExitRequested;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Abrir VoiceToHotkey");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _muteMenuItem = new ToolStripMenuItem("Mutear / Desmutear");
        _muteMenuItem.Click += (_, _) => ToggleMuteRequested?.Invoke();

        _overlayMenuItem = new ToolStripMenuItem("Mostrar / Ocultar Mini-Orbe Overlay");
        _overlayMenuItem.Click += (_, _) => ToggleOverlayRequested?.Invoke();

        _spanishLangMenuItem = new ToolStripMenuItem("Idioma: Español (ES)");
        _spanishLangMenuItem.Click += (_, _) => LanguageChangeRequested?.Invoke(CommandLanguage.Spanish);

        _englishLangMenuItem = new ToolStripMenuItem("Idioma: Inglés (EN)");
        _englishLangMenuItem.Click += (_, _) => LanguageChangeRequested?.Invoke(CommandLanguage.English);

        _continuousMenuItem = new ToolStripMenuItem("Modo Escucha Continua");
        _continuousMenuItem.Click += (_, _) => ModeChangeRequested?.Invoke(ListeningMode.Continuous);

        _pttMenuItem = new ToolStripMenuItem("Modo Push-to-Talk");
        _pttMenuItem.Click += (_, _) => ModeChangeRequested?.Invoke(ListeningMode.PushToTalk);

        var kofiItem = new ToolStripMenuItem("☕ Apoyar en Ko-fi...");
        kofiItem.Click += (_, _) => SupportRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Salir completamente");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_muteMenuItem);
        menu.Items.Add(_overlayMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_spanishLangMenuItem);
        menu.Items.Add(_englishLangMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_continuousMenuItem);
        menu.Items.Add(_pttMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(kofiItem);
        menu.Items.Add(exitItem);

        _grimoireBaseBitmap = TryLoadGrimoireBitmap();
        _currentIcon = CreateDynamicBadgeIcon(Color.FromArgb(16, 185, 129));

        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "VoiceToHotkey — Iniciando",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void UpdateState(TrayVisualState state, ListeningMode mode, bool isMuted, CommandLanguage activeLanguage = CommandLanguage.Spanish, bool isOverlayVisible = false)
    {
        _spanishLangMenuItem.Checked = activeLanguage == CommandLanguage.Spanish;
        _englishLangMenuItem.Checked = activeLanguage == CommandLanguage.English;
        _continuousMenuItem.Checked = mode == ListeningMode.Continuous;
        _pttMenuItem.Checked = mode == ListeningMode.PushToTalk;
        _muteMenuItem.Text = isMuted ? "Reactivar Micrófono (Unmute)" : "Mutear Micrófono";
        _overlayMenuItem.Checked = isOverlayVisible;
        string langTag = activeLanguage == CommandLanguage.English ? "EN" : "ES";

        var (color, tooltip) = state switch
        {
            TrayVisualState.Listening => (Color.FromArgb(16, 185, 129), $"VoiceToHotkey [{langTag}] — Escuchando"),
            TrayVisualState.Muted => (Color.FromArgb(239, 68, 68), $"VoiceToHotkey [{langTag}] — MUTEADO"),
            TrayVisualState.PushToTalkReady => (Color.FromArgb(59, 130, 246), $"VoiceToHotkey [{langTag}] — PTT en espera"),
            TrayVisualState.PushToTalkActive => (Color.FromArgb(34, 197, 94), $"VoiceToHotkey [{langTag}] — PTT ACTIVO"),
            _ => (Color.FromArgb(100, 116, 139), "VoiceToHotkey — En espera")
        };

        var oldIcon = _currentIcon;
        _currentIcon = CreateDynamicBadgeIcon(color);
        _notifyIcon.Icon = _currentIcon;
        _notifyIcon.Text = tooltip;
        oldIcon?.Dispose();
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(2000, title, message, ToolTipIcon.Info);
    }

    private Icon CreateDynamicBadgeIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            if (_grimoireBaseBitmap is not null)
            {
                g.DrawImage(_grimoireBaseBitmap, 0, 0, 32, 32);

                // Status gem badge on bottom-right corner
                using var outerShadow = new SolidBrush(Color.FromArgb(230, 10, 12, 16));
                g.FillEllipse(outerShadow, 18.5f, 18.5f, 13f, 13f);

                using var gemBrush = new SolidBrush(accent);
                g.FillEllipse(gemBrush, 20f, 20f, 10f, 10f);

                using var rimPen = new Pen(Color.FromArgb(220, 220, 175, 100), 1.1f);
                g.DrawEllipse(rimPen, 20f, 20f, 10f, 10f);
            }
            else
            {
                using var bgBrush = new SolidBrush(Color.FromArgb(24, 28, 38));
                g.FillEllipse(bgBrush, 1, 1, 30, 30);

                using var ringPen = new Pen(accent, 3f);
                g.DrawEllipse(ringPen, 2.5f, 2.5f, 27f, 27f);

                using var micBrush = new SolidBrush(accent);
                g.FillRectangle(micBrush, 13, 8, 6, 10);
                g.FillEllipse(micBrush, 13, 6, 6, 5);
                g.FillEllipse(micBrush, 13, 15, 6, 5);

                using var standPen = new Pen(Color.White, 2f);
                g.DrawArc(standPen, 10, 11, 12, 11, 0, 180);
                g.DrawLine(standPen, 16, 22, 16, 25);
                g.DrawLine(standPen, 12, 25, 20, 25);
            }
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Bitmap? TryLoadGrimoireBitmap()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app_icon.png", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is null)
                return null;

            using var stream = streamInfo.Stream;
            using var loaded = new Bitmap(stream);
            return new Bitmap(loaded);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
        _grimoireBaseBitmap?.Dispose();
    }
}
