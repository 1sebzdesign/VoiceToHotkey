using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using VoiceToHotkey.Models;
using VoiceToHotkey.Services;

namespace VoiceToHotkey;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
    private enum ActiveRecorderTarget
    {
        None,
        CommandKeystroke,
        MuteHotkey,
        PttHotkey
    }

    private const string KofiUrl = "https://ko-fi.com/sebzduran";

    private readonly ConfigService _configService;
    private readonly ModelManagerService _modelManager;
    private readonly KeystrokeService _keystrokeService;
    private readonly GlobalInputHookService _globalHooks;
    private readonly VoiceRecognitionService _voiceService;
    private readonly TrayIconService _trayService;
    private readonly SoundFeedbackService _soundService;

    private AppConfig _config;
    private VoiceProfile _activeProfile;
    private readonly ObservableCollection<VoiceCommandEntry> _commandsView = [];
    private readonly ObservableCollection<MacroStep> _stagedMacroSteps = [];

    private OverlayWindow? _overlayWindow;
    private VoiceCommandEntry? _editingEntry;
    private HotKeyBinding _stagedCommandBinding = new();
    private ActiveRecorderTarget _recorderTarget = ActiveRecorderTarget.None;
    private Key _pendingLoneModifierKey = Key.None;
    private CancellationTokenSource? _learnCts;
    private long _recordingStartedTick;
    private bool _isDraggingNoiseGate;
    private bool _suppressUiEvents;
    private bool _forceExit;

    public MainWindow()
    {
        _suppressUiEvents = true;

        _configService = new ConfigService();
        _modelManager = new ModelManagerService(_configService.DataDirectory);
        _keystrokeService = new KeystrokeService();
        _globalHooks = new GlobalInputHookService();
        _voiceService = new VoiceRecognitionService();
        _trayService = new TrayIconService();
        _soundService = new SoundFeedbackService();

        _config = _configService.Load();
        _activeProfile = _config.GetOrCreateActiveProfile();

        InitializeComponent();

        CommandsGrid.ItemsSource = _commandsView;
        MacroStepsList.ItemsSource = _stagedMacroSteps;

        WireServiceEvents();
        PopulateInitialUiState();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int captionColor = 0x00130F0C; // BGR for #0C0F13 deep sanctuary obsidian
            _ = DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int)); // DWMWA_CAPTION_COLOR
        }
        catch
        {
            // Ignore on older Windows builds
        }
    }

    private void WireServiceEvents()
    {
        _globalHooks.MuteToggleTriggered += () => Dispatcher.BeginInvoke(ToggleMuteState);
        _globalHooks.PushToTalkStateChanged += active => Dispatcher.BeginInvoke(() =>
        {
            _voiceService.IsPushToTalkHeld = active;
            RefreshStatusVisuals();
        });
        _globalHooks.CtrlModifierStateChanged += ctrlHeld =>
            Dispatcher.BeginInvoke(() => _overlayWindow?.SetCtrlModifierHeld(ctrlHeld));

        _voiceService.AudioLevelChanged += level =>
            Dispatcher.BeginInvoke(() => UpdateLiveAudioVisuals(level));

        _voiceService.PartialTranscriptChanged += text =>
            Dispatcher.BeginInvoke(() => LiveTranscriptText.Text = $"Escuchado: {text}");

        _voiceService.EngineError += err =>
            Dispatcher.BeginInvoke(() => AppendLog($"⚠️ {err}"));

        _voiceService.CommandDetected += OnVoiceCommandDetected;

        _trayService.OpenRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _trayService.ToggleMuteRequested += () => Dispatcher.BeginInvoke(ToggleMuteState);
        _trayService.ToggleOverlayRequested += () => Dispatcher.BeginInvoke(ToggleOverlayState);
        _trayService.LanguageChangeRequested += lang => Dispatcher.BeginInvoke(() => SetActiveLanguage(lang));
        _trayService.ModeChangeRequested += mode => Dispatcher.BeginInvoke(() => SetListeningMode(mode));
        _trayService.SupportRequested += () => Dispatcher.BeginInvoke(OpenKofiSupportPage);
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _forceExit = true;
            Close();
        });
    }

    private void PopulateInitialUiState()
    {
        _suppressUiEvents = true;

        AdminElevateButton.Visibility = KeystrokeService.IsRunningAsAdministrator()
            ? Visibility.Collapsed
            : Visibility.Visible;

        RefreshMicrophonesList();

        ContinuousModeRadio.IsChecked = _config.Mode == ListeningMode.Continuous;
        PttModeRadio.IsChecked = _config.Mode == ListeningMode.PushToTalk;

        var activeLang = _config.ActiveListeningLanguage == CommandLanguage.English
            ? CommandLanguage.English
            : CommandLanguage.Spanish;
        _config.ActiveListeningLanguage = activeLang;

        SpanishActiveCheckBox.IsChecked = activeLang == CommandLanguage.Spanish;
        EnglishActiveCheckBox.IsChecked = activeLang == CommandLanguage.English;

        _voiceService.ActiveLanguage = activeLang;
        _voiceService.ListeningMode = _config.Mode;
        _voiceService.TriggerOnPartialResults = _config.TriggerOnPartialResults;
        _voiceService.SpanishSensitivity = _config.SpanishSensitivity;
        _voiceService.NoiseGateThreshold = _config.NoiseGateThreshold;
        _soundService.MasterVolume = _config.RpgSoundVolume;

        _globalHooks.MuteToggleBinding = _config.MuteToggleHotkey.Clone();
        _globalHooks.PushToTalkBinding = _config.PushToTalkHotkey.Clone();

        UpdateGlobalHotkeyButtonLabels();
        UpdateNoiseGateVisuals();
        UpdateOverlayControlsUi();

        PartialTriggerCheckBox.IsChecked = _config.TriggerOnPartialResults;
        SoundFeedbackCheckBox.IsChecked = _config.PlaySoundOnMuteToggle;
        MinimizeToTrayCheckBox.IsChecked = _config.MinimizeToTrayOnClose;
        SpanishSensitivitySlider.Value = Math.Clamp(_config.SpanishSensitivity, 0.20, 1.00);
        SpanishSensitivityValueText.Text = $"{(int)Math.Round(SpanishSensitivitySlider.Value * 100)}%";

        ReloadProfilesComboBox();
        LoadActiveProfileIntoGrid();
        ResetCommandEditor();

        _suppressUiEvents = false;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _globalHooks.InstallHooks();
        if (_config.OverlayEnabled && !App.IsRenderPreviewMode)
            ShowOrCreateOverlay();

        AppendLog("Aplicación iniciada. Verificando modelos de voz Español e Inglés...");
        await InitializeVoiceModelsAndStartAsync();
    }

    private async Task InitializeVoiceModelsAndStartAsync()
    {
        RetryModelsButton.Visibility = Visibility.Collapsed;

        try
        {
            if (!_modelManager.AreAllModelsInstalled())
            {
                DownloadBanner.Visibility = Visibility.Visible;
                SetBannerStatus("DESCARGANDO MODELOS...", "#1E3A8A", "#3B82F6", "#60A5FA");

                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    DownloadStatusText.Text = p.Message;
                    DownloadProgressBar.Value = p.Percentage;
                });

                await _modelManager.EnsureModelsInstalledAsync(progress);
            }

            DownloadBanner.Visibility = Visibility.Visible;
            DownloadStatusText.Text = "Cargando modelos acústicos ES + EN en memoria...";
            DownloadProgressBar.IsIndeterminate = true;

            await _voiceService.InitializeModelsAsync(_modelManager.SpanishModelPath, _modelManager.EnglishModelPath);

            DownloadProgressBar.IsIndeterminate = false;
            DownloadBanner.Visibility = Visibility.Collapsed;

            _voiceService.UpdateCommands(_commandsView);
            _voiceService.StartCapture(_config.SelectedMicrophoneName);

            UpdateDictionaryWarning();
            RefreshStatusVisuals();
            var langLabel = _config.ActiveListeningLanguage == CommandLanguage.English ? "Inglés (EN)" : "Español (ES)";
            LiveTranscriptText.Text = $"Esperando voz en {langLabel}...";
            AppendLog($"✅ Motores cargados. Escuchando exclusivamente en: {langLabel}.");
        }
        catch (Exception ex)
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadBanner.Visibility = Visibility.Visible;
            DownloadStatusText.Text = $"Error preparando modelos: {ex.Message}";
            RetryModelsButton.Visibility = Visibility.Visible;
            SetBannerStatus("ERROR DE MODELOS", "#7F1D1D", "#EF4444", "#F87171");
            AppendLog($"❌ Error inicializando modelos: {ex.Message}");
        }
    }

    private async void RetryModelsButton_Click(object sender, RoutedEventArgs e)
    {
        await InitializeVoiceModelsAndStartAsync();
    }

    private void OnVoiceCommandDetected(VoiceDetectionEvent ev)
    {
        // Fire keystroke + RPG sound immediately on thread-pool without waiting for UI dispatcher
        _soundService.PlayEffect(ev.Command.SoundEffect);

        _ = Task.Run(async () =>
        {
            try
            {
                await _keystrokeService.ExecuteCommandKeystrokeAsync(ev.Command);
            }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(() => AppendLog($"⚠️ Error enviando tecla: {ex.Message}"));
            }
        });

        Dispatcher.BeginInvoke(() =>
        {
            ev.Command.TriggerCount++;
            ev.Command.LastTriggeredAt = DateTime.Now;
            var modeTag = ev.Command.MacroSteps.Count > 0
                ? $"Combo {ev.Command.MacroSteps.Count}"
                : ev.Command.ActionMode == KeyActionMode.ToggleHold
                    ? (ev.Command.IsCurrentlyHeld ? "HOLD ON" : "HOLD OFF")
                    : $"{ev.Command.HoldDurationMs}ms";

            _overlayWindow?.ShowCommandToast(ev.MatchedPhrase, ev.Command.KeystrokeDisplay);
            LiveTranscriptText.Text = $"🎯 Detectado [{ev.DetectedLanguage}]: \"{ev.MatchedPhrase}\" → {ev.Command.KeystrokeDisplay}";
            AppendLog($"🎯 [{ev.DetectedLanguage}] \"{ev.MatchedPhrase}\"  ➔  {ev.Command.KeystrokeDisplay} ({modeTag})");
        });
    }

    private void RefreshMicrophonesList()
    {
        var mics = VoiceRecognitionService.GetAvailableMicrophones();
        MicrophoneComboBox.ItemsSource = mics;

        var selected = mics.FirstOrDefault(m =>
            string.Equals(m.Name, _config.SelectedMicrophoneName, StringComparison.OrdinalIgnoreCase))
            ?? mics[0];

        MicrophoneComboBox.SelectedItem = selected;
    }

    private void RefreshMicrophones_Click(object sender, RoutedEventArgs e)
    {
        _suppressUiEvents = true;
        RefreshMicrophonesList();
        _suppressUiEvents = false;
        AppendLog("Lista de micrófonos actualizada.");
    }

    private void MicrophoneComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || MicrophoneComboBox.SelectedItem is not MicrophoneDeviceInfo mic)
            return;

        _config.SelectedMicrophoneName = mic.WaveInIndex == -1 ? string.Empty : mic.Name;
        _configService.Save(_config);

        if (_voiceService.IsInitialized)
        {
            _voiceService.StartCapture(_config.SelectedMicrophoneName);
            RefreshStatusVisuals();
            AppendLog($"🎙️ Micrófono cambiado a: {mic.Name}");
        }
    }

    private void VoiceOrb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ToggleMuteState();

    private void MuteToggleButton_Click(object sender, RoutedEventArgs e) => ToggleMuteState();

    private void ToggleMuteState()
    {
        _voiceService.IsMuted = !_voiceService.IsMuted;
        if (_voiceService.IsMuted)
            _keystrokeService.ReleaseAllHeldKeys();

        if (_config.PlaySoundOnMuteToggle)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Console.Beep(_voiceService.IsMuted ? 340 : 660, 75);
                }
                catch
                {
                    SystemSounds.Asterisk.Play();
                }
            });
        }

        RefreshStatusVisuals();
        _overlayWindow?.ShowStatusToast(_voiceService.IsMuted);
        AppendLog(_voiceService.IsMuted ? "🔇 Micrófono MUTEADO." : "🎙️ Micrófono REACTIVADO.");
    }

    private void SpanishActiveCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        SetActiveLanguage(CommandLanguage.Spanish);
    }

    private void EnglishActiveCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        SetActiveLanguage(CommandLanguage.English);
    }

    private void SetActiveLanguage(CommandLanguage lang)
    {
        var normalized = lang == CommandLanguage.English ? CommandLanguage.English : CommandLanguage.Spanish;

        _suppressUiEvents = true;
        SpanishActiveCheckBox.IsChecked = normalized == CommandLanguage.Spanish;
        EnglishActiveCheckBox.IsChecked = normalized == CommandLanguage.English;
        _suppressUiEvents = false;

        _config.ActiveListeningLanguage = normalized;
        _voiceService.ActiveLanguage = normalized;
        _configService.Save(_config);

        var langLabel = normalized == CommandLanguage.English ? "Inglés (EN)" : "Español (ES)";
        LiveTranscriptText.Text = $"Esperando voz en {langLabel}...";
        RefreshStatusVisuals();
        AppendLog($"🌐 Idioma activo cambiado a: {langLabel} (el otro idioma queda pausado sin interferir).");
    }

    private void ListeningModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        var newMode = PttModeRadio.IsChecked == true ? ListeningMode.PushToTalk : ListeningMode.Continuous;
        SetListeningMode(newMode);
    }

    private void SetListeningMode(ListeningMode mode)
    {
        _suppressUiEvents = true;
        ContinuousModeRadio.IsChecked = mode == ListeningMode.Continuous;
        PttModeRadio.IsChecked = mode == ListeningMode.PushToTalk;
        _suppressUiEvents = false;

        _config.Mode = mode;
        _voiceService.ListeningMode = mode;
        _configService.Save(_config);

        RefreshStatusVisuals();
        AppendLog(mode == ListeningMode.Continuous
            ? "🔄 Modo cambiado a: Escucha Continua."
            : $"🔄 Modo cambiado a: Push-to-Talk (Mantén {_config.PushToTalkHotkey.DisplayText}).");
    }

    private void UpdateLiveAudioVisuals(double normalizedLevel)
    {
        double clamped = Math.Clamp(normalizedLevel, 0.0, 1.0);
        AudioEnergyFill.Width = clamped * 153.0;

        bool gatedOut = clamped < _config.NoiseGateThreshold;
        AudioEnergyFill.Background = gatedOut
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4B5563"))
            : (Brush)FindResource("AudioEnergyGradientBrush");

        double scale = 0.66 + (clamped * 0.62);
        OrbEnergyScale.ScaleX = scale;
        OrbEnergyScale.ScaleY = scale;
        OrbPulseWave.Opacity = 0.45 + (clamped * 0.55);
        OrbLightningCanvas.Opacity = 0.42 + (clamped * 0.58);
        OrbOuterGlow.BlurRadius = 20.0 + (clamped * 24.0);

        _overlayWindow?.UpdateAudioLevel(clamped);
    }

    private void NoiseGateTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingNoiseGate = true;
        NoiseGateTrackGrid.CaptureMouse();
        ApplyNoiseGateFromPoint(e.GetPosition(NoiseGateTrackGrid).X);
    }

    private void NoiseGateTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingNoiseGate)
            ApplyNoiseGateFromPoint(e.GetPosition(NoiseGateTrackGrid).X);
    }

    private void NoiseGateTrack_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingNoiseGate)
            return;

        _isDraggingNoiseGate = false;
        NoiseGateTrackGrid.ReleaseMouseCapture();
        _configService.Save(_config);
    }

    private void NoiseGateTrack_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta > 0 ? 0.02 : -0.02;
        _config.NoiseGateThreshold = Math.Round(Math.Clamp(_config.NoiseGateThreshold + step, 0.0, 0.60), 2);
        _voiceService.NoiseGateThreshold = _config.NoiseGateThreshold;
        UpdateNoiseGateVisuals();
        _configService.Save(_config);
    }

    private void ApplyNoiseGateFromPoint(double x)
    {
        double val = Math.Round(Math.Clamp(x / 153.0, 0.0, 0.60), 2);
        _config.NoiseGateThreshold = val;
        _voiceService.NoiseGateThreshold = val;
        UpdateNoiseGateVisuals();
    }

    private void UpdateNoiseGateVisuals()
    {
        double px = Math.Clamp(_config.NoiseGateThreshold, 0.0, 0.60) * 153.0;
        NoiseGateZone.Width = px;
        NoiseGateMarker.Margin = new Thickness(Math.Max(0, px - 1.5), 0, 0, 0);
        NoiseGateValueText.Text = $"| Gate: {(int)Math.Round(_config.NoiseGateThreshold * 100)}%";
    }

    private void OverlayToggleButton_Click(object sender, RoutedEventArgs e) => ToggleOverlayState();

    private void ToggleOverlayState()
    {
        _config.OverlayEnabled = !_config.OverlayEnabled;
        if (_config.OverlayEnabled)
        {
            ShowOrCreateOverlay();
            AppendLog("🔮 Mini-Orbe Overlay ACTIVADO (Click = Activar/Desactivar voz Verde/Rojo, Ctrl + Click = Mover).");
        }
        else
        {
            _overlayWindow?.Hide();
            AppendLog("🔮 Mini-Orbe Overlay ocultado.");
        }

        _configService.Save(_config);
        UpdateOverlayControlsUi();
        RefreshStatusVisuals();
    }

    private void OverlayLockButton_Click(object sender, RoutedEventArgs e)
    {
        _config.OverlayClickThrough = !_config.OverlayClickThrough;
        _overlayWindow?.SetClickThrough(_config.OverlayClickThrough);
        _configService.Save(_config);
        UpdateOverlayControlsUi();

        AppendLog(_config.OverlayClickThrough
            ? "🔒 Mini-Orbe fijado (Click = Activar/Desactivar voz Verde/Rojo, Ctrl + Click = Mover)."
            : "🔓 Mini-Orbe desbloqueado (Click = Activar/Desactivar voz Verde/Rojo, arrastre libre o Ctrl + Click = Mover).");
    }

    private void ShowOrCreateOverlay()
    {
        if (_overlayWindow is null)
        {
            _overlayWindow = new OverlayWindow();
            _overlayWindow.MuteToggleRequested += () => Dispatcher.BeginInvoke(ToggleMuteState);
            _overlayWindow.PositionChanged += (left, top) =>
            {
                _config.OverlayLeft = Math.Round(left);
                _config.OverlayTop = Math.Round(top);
                _configService.Save(_config);
            };
        }

        _overlayWindow.ApplyPosition(_config.OverlayLeft, _config.OverlayTop);
        _overlayWindow.SetClickThrough(_config.OverlayClickThrough);
        if (!_overlayWindow.IsVisible)
            _overlayWindow.Show();

        RefreshStatusVisuals();
    }

    private void UpdateOverlayControlsUi()
    {
        bool enabled = _config.OverlayEnabled;
        OverlayToggleLabel.Text = enabled ? "🔮 Overlay: ON" : "🔮 Overlay: OFF";
        OverlayLockButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        OverlayLockLabel.Text = _config.OverlayClickThrough ? "🔒 Fijo" : "🔓 Mover";
    }

    private void RefreshStatusVisuals()
    {
        MuteButtonLabel.Text = _voiceService.IsMuted ? "🔇 Desmutear" : "🎙️ Mutear";

        bool initialized = _voiceService.IsInitialized;
        if (!initialized && _overlayWindow is null && !_voiceService.IsMuted)
            return;

        var activeLang = _config.ActiveListeningLanguage == CommandLanguage.English
            ? CommandLanguage.English
            : CommandLanguage.Spanish;
        string langTag = activeLang == CommandLanguage.English ? "EN" : "ES";
        bool overlayVisible = _overlayWindow?.IsVisible == true;
        TrayVisualState trayState;

        if (_voiceService.IsMuted)
        {
            if (initialized)
                SetBannerStatus($"MUTEADO [{langTag}]", "#451215", "#EF4444", "#F87171");
            SetOrbPalette("#FEE2E2", "#DC2626", "#2A0608", "#EF4444", "#88F87171", "#AAFCA5A5");
            trayState = TrayVisualState.Muted;
        }
        else if (_config.Mode == ListeningMode.Continuous)
        {
            if (initialized)
                SetBannerStatus($"ESCUCHANDO [{langTag}]", "#092E22", "#10B981", "#34D399");
            SetOrbPalette("#ECFDF5", "#10B981", "#021C15", "#10B981", "#8834D399", "#AA6EE7B7");
            trayState = TrayVisualState.Listening;
        }
        else if (_voiceService.IsPushToTalkHeld)
        {
            if (initialized)
                SetBannerStatus($"PTT ACTIVO [{langTag}]", "#0A3A2A", "#34D399", "#6EE7B7");
            SetOrbPalette("#FEF9C3", "#22C55E", "#052E16", "#34D399", "#994ADE80", "#BBBEF264");
            trayState = TrayVisualState.PushToTalkActive;
        }
        else
        {
            if (initialized)
                SetBannerStatus($"PTT [{langTag}] ({_config.PushToTalkHotkey.DisplayText})", "#102347", "#3B82F6", "#60A5FA");
            SetOrbPalette("#EFF6FF", "#2563EB", "#061229", "#3B82F6", "#8860A5FA", "#AA93C5FD");
            trayState = TrayVisualState.PushToTalkReady;
        }

        if (initialized || _voiceService.IsMuted)
            _trayService.UpdateState(trayState, _config.Mode, _voiceService.IsMuted, activeLang, overlayVisible);
        _overlayWindow?.UpdateState(trayState, activeLang);
    }

    private void SetOrbPalette(string centerHex, string midHex, string edgeHex, string glowHex, string swirl1Hex, string swirl2Hex)
    {
        OrbCenterStop.Color = (Color)ColorConverter.ConvertFromString(centerHex);
        OrbMidStop.Color = (Color)ColorConverter.ConvertFromString(midHex);
        OrbEdgeStop.Color = (Color)ColorConverter.ConvertFromString(edgeHex);
        var glowColor = (Color)ColorConverter.ConvertFromString(glowHex);
        OrbOuterGlow.Color = glowColor;
        OrbLightningGlow.Color = glowColor;
        OrbSwirlPath1.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swirl1Hex));
        OrbSwirlPath2.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swirl2Hex));
        OrbRuneRing.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swirl2Hex));
    }

    private void SetBannerStatus(string text, string bgHex, string borderHex, string dotHex)
    {
        StatusBadgeText.Text = text;
        StatusBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex));
        StatusBadgeBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(borderHex));
        StatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex));
    }

    // ==================== PROFILES ====================

    private void ReloadProfilesComboBox()
    {
        ProfileComboBox.ItemsSource = null;
        ProfileComboBox.ItemsSource = _config.Profiles;
        ProfileComboBox.SelectedItem = _activeProfile;
    }

    private void LoadActiveProfileIntoGrid()
    {
        _commandsView.Clear();
        foreach (var cmd in _activeProfile.Commands)
            _commandsView.Add(cmd);

        GrimoireHeaderText.Text = $"Grimorio de Atajos — Perfil: {_activeProfile.Name}";
        UpdateCommandCountLabel();
        if (_voiceService.IsInitialized)
            _voiceService.UpdateCommands(_commandsView);
    }

    private void ProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || ProfileComboBox.SelectedItem is not VoiceProfile selected)
            return;

        _keystrokeService.ReleaseAllHeldKeys();
        _activeProfile = selected;
        _config.ActiveProfileName = selected.Name;
        _configService.Save(_config);

        LoadActiveProfileIntoGrid();
        ResetCommandEditor();
        AppendLog($"📂 Perfil activo: {selected.Name}");
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        int n = _config.Profiles.Count + 1;
        string name = $"Perfil Gaming {n}";
        while (_config.Profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            name = $"Perfil Gaming {++n}";

        var profile = new VoiceProfile { Name = name };
        _config.Profiles.Add(profile);
        _activeProfile = profile;
        _config.ActiveProfileName = profile.Name;
        _configService.Save(_config);

        _suppressUiEvents = true;
        ReloadProfilesComboBox();
        _suppressUiEvents = false;

        LoadActiveProfileIntoGrid();
        ResetCommandEditor();
        AppendLog($"✨ Creado nuevo perfil: {name}");
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_config.Profiles.Count <= 1)
        {
            MessageBox.Show(this, "Debe existir al menos un perfil activo.", "Perfiles", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"¿Eliminar el perfil '{_activeProfile.Name}' y sus comandos?",
            "Confirmar eliminación",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        _config.Profiles.Remove(_activeProfile);
        _activeProfile = _config.GetOrCreateActiveProfile();
        _configService.Save(_config);

        _suppressUiEvents = true;
        ReloadProfilesComboBox();
        _suppressUiEvents = false;

        LoadActiveProfileIntoGrid();
        ResetCommandEditor();
    }

    private void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Exportar perfil de comandos",
            Filter = "Archivo JSON (*.json)|*.json",
            FileName = $"{_activeProfile.Name.Replace(' ', '_')}.json"
        };

        if (dlg.ShowDialog(this) == true)
        {
            _configService.ExportProfile(_activeProfile, dlg.FileName);
            AppendLog($"📤 Perfil '{_activeProfile.Name}' exportado.");
        }
    }

    private void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Importar perfil de comandos",
            Filter = "Archivo JSON (*.json)|*.json"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var imported = _configService.ImportProfile(dlg.FileName);
            if (imported is null)
                return;

            string baseName = string.IsNullOrWhiteSpace(imported.Name) ? "Importado" : imported.Name;
            string uniqueName = baseName;
            int suffix = 2;
            while (_config.Profiles.Any(p => p.Name.Equals(uniqueName, StringComparison.OrdinalIgnoreCase)))
                uniqueName = $"{baseName} ({suffix++})";

            imported.Name = uniqueName;
            _config.Profiles.Add(imported);
            _activeProfile = imported;
            _config.ActiveProfileName = imported.Name;
            _configService.Save(_config);

            _suppressUiEvents = true;
            ReloadProfilesComboBox();
            _suppressUiEvents = false;

            LoadActiveProfileIntoGrid();
            AppendLog($"📥 Perfil importado: {imported.Name} ({imported.Commands.Count} comandos).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo importar el perfil: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================== COMMANDS CRUD & EDITOR ====================

    private void CommandsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CommandsGrid.SelectedItem is not VoiceCommandEntry entry)
            return;

        LoadEntryIntoEditor(entry);
    }

    private void LoadEntryIntoEditor(VoiceCommandEntry entry)
    {
        _editingEntry = entry;
        EditorTitleText.Text = "Altar de Edición — Modificar";
        SaveCommandButton.Content = "✦ Actualizar Comando";

        SpanishPhrasesInput.Text = entry.SpanishPhrases;
        EnglishPhrasesInput.Text = entry.EnglishPhrases;
        SelectComboItemByTag(ActionModeComboBox, entry.ActionMode.ToString());
        SelectComboItemByTag(RpgSoundComboBox, entry.SoundEffect.ToString());

        _stagedCommandBinding = entry.Keystroke.Clone();
        _stagedMacroSteps.Clear();
        foreach (var step in entry.MacroSteps)
            _stagedMacroSteps.Add(step.Clone());

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        if (entry.MacroSteps.Count > 0)
        {
            MacroStepDelayInput.Text = entry.MacroSteps[0].DelayAfterMs.ToString();
            MacroStepJitterInput.Text = entry.MacroSteps[0].RandomJitterPercent.ToString();
        }
        else
        {
            MacroStepDelayInput.Text = "80";
            MacroStepJitterInput.Text = "20";
        }
        _suppressUiEvents = prevSuppress;

        RefreshMacroStepsUi();
        UpdateStagedCommandKeyLabel();

        HoldDurationInput.Text = entry.HoldDurationMs.ToString();
        CooldownInput.Text = entry.CooldownMs.ToString();
        UpdateDictionaryWarning();
    }

    private void ResetCommandEditor()
    {
        _editingEntry = null;
        CommandsGrid.SelectedItem = null;
        EditorTitleText.Text = "Altar de Edición";
        SaveCommandButton.Content = "✦ Forjar Comando";

        SpanishPhrasesInput.Text = string.Empty;
        EnglishPhrasesInput.Text = string.Empty;
        SelectComboItemByTag(ActionModeComboBox, KeyActionMode.PressAndRelease.ToString());
        SelectComboItemByTag(RpgSoundComboBox, RpgSoundEffect.None.ToString());

        _stagedCommandBinding = new HotKeyBinding();
        _stagedMacroSteps.Clear();

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        MacroStepDelayInput.Text = "80";
        MacroStepJitterInput.Text = "20";
        _suppressUiEvents = prevSuppress;

        RefreshMacroStepsUi();
        UpdateStagedCommandKeyLabel();

        HoldDurationInput.Text = "55";
        CooldownInput.Text = "450";
        DictionaryWarningText.Visibility = Visibility.Collapsed;
    }

    private void ClearEditor_Click(object sender, RoutedEventArgs e) => ResetCommandEditor();

    private void PreviewSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        var effect = ParseComboTag(RpgSoundComboBox, RpgSoundEffect.None);
        if (effect == RpgSoundEffect.None)
        {
            AppendLog("ℹ️ Selecciona un Sonido RPG en el selector para previsualizarlo.");
            return;
        }
        _soundService.PlayEffect(effect);
    }

    private async void LearnSpanishBtn_Click(object sender, RoutedEventArgs e) =>
        await RunLearnAliasAsync(CommandLanguage.Spanish);

    private async void LearnEnglishBtn_Click(object sender, RoutedEventArgs e) =>
        await RunLearnAliasAsync(CommandLanguage.English);

    private async Task RunLearnAliasAsync(CommandLanguage language)
    {
        if (_learnCts is not null)
        {
            _learnCts.Cancel();
            return;
        }

        if (!_voiceService.IsInitialized || !_voiceService.IsRunning)
        {
            AppendLog("⏳ Espera a que termine de iniciar el micrófono antes de aprender pronunciación.");
            return;
        }

        _learnCts = new CancellationTokenSource();
        var activeBtn = language == CommandLanguage.Spanish ? LearnSpanishBtn : LearnEnglishBtn;
        var otherBtn = language == CommandLanguage.Spanish ? LearnEnglishBtn : LearnSpanishBtn;
        string langLabel = language == CommandLanguage.Spanish ? "ES" : "EN";

        try
        {
            activeBtn.Content = "👂 Habla...";
            otherBtn.IsEnabled = false;
            LiveTranscriptText.Text = $"🎙️ Escuchando pronunciación [{langLabel}]... di la palabra ahora";

            var learned = await _voiceService.LearnPronunciationAsync(language, _learnCts.Token);
            if (!string.IsNullOrWhiteSpace(learned))
            {
                var targetBox = language == CommandLanguage.Spanish ? SpanishPhrasesInput : EnglishPhrasesInput;
                AppendLearnedPhrase(targetBox, learned);
                LiveTranscriptText.Text = $"✨ Alias aprendido [{langLabel}]: \"{learned}\"";
                AppendLog($"✨ Alias fonético aprendido [{langLabel}]: \"{learned}\" agregado a la casilla.");
            }
            else
            {
                LiveTranscriptText.Text = "No se capturó voz clara.";
                AppendLog($"ℹ️ No se detectó voz clara al aprender alias [{langLabel}]. Intenta hablar más cerca o bajar el Noise Gate.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"⚠️ Error aprendiendo pronunciación: {ex.Message}");
        }
        finally
        {
            activeBtn.Content = "🎙️ Aprender";
            otherBtn.IsEnabled = true;
            _learnCts?.Dispose();
            _learnCts = null;
        }
    }

    private static void AppendLearnedPhrase(TextBox targetBox, string learnedPhrase)
    {
        var existing = VoiceCommandEntry.SplitAndNormalizePhrases(targetBox.Text);
        if (existing.Any(p => string.Equals(p, learnedPhrase, StringComparison.OrdinalIgnoreCase)))
            return;

        targetBox.Text = string.IsNullOrWhiteSpace(targetBox.Text)
            ? learnedPhrase
            : $"{targetBox.Text.TrimEnd(' ', ',')}, {learnedPhrase}";
    }

    private void AddMacroStepBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_stagedCommandBinding.IsEmpty)
        {
            MessageBox.Show(
                this,
                "Primero haz clic en el botón de Runa y graba una tecla o click del mouse, luego pulsa '+ Paso'.",
                "Paso de Combo vacío",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!int.TryParse(HoldDurationInput.Text, out int holdMs))
            holdMs = 55;
        if (!int.TryParse(MacroStepDelayInput.Text, out int delayMs))
            delayMs = 80;
        int jitterPct = ParseMacroJitterPercent();

        _stagedMacroSteps.Add(new MacroStep
        {
            Keystroke = _stagedCommandBinding.Clone(),
            HoldDurationMs = Math.Clamp(holdMs, 10, 5000),
            DelayAfterMs = Math.Clamp(delayMs, 0, 5000),
            RandomJitterPercent = jitterPct
        });

        _stagedCommandBinding = new HotKeyBinding();
        RefreshMacroStepsUi();
        UpdateStagedCommandKeyLabel();
    }

    private void MacroStepJitterInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || _stagedMacroSteps.Count == 0 || MacroStepsList is null)
            return;

        int jitterPct = ParseMacroJitterPercent();
        foreach (var step in _stagedMacroSteps)
            step.RandomJitterPercent = jitterPct;

        MacroStepsList.Items.Refresh();
    }

    private int ParseMacroJitterPercent()
    {
        if (MacroStepJitterInput is null || !int.TryParse(MacroStepJitterInput.Text, out int pct))
            return 0;
        return Math.Clamp(pct, 0, 80);
    }

    private void RemoveMacroStepBtn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MacroStep step)
        {
            _stagedMacroSteps.Remove(step);
            RefreshMacroStepsUi();
        }
    }

    private void ClearMacroStepsBtn_Click(object sender, RoutedEventArgs e)
    {
        _stagedMacroSteps.Clear();
        RefreshMacroStepsUi();
        UpdateStagedCommandKeyLabel();
    }

    private void RefreshMacroStepsUi()
    {
        MacroStepsPanel.Visibility = _stagedMacroSteps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveCommandButton_Click(object sender, RoutedEventArgs e)
    {
        var rawSpanish = SpanishPhrasesInput.Text.Trim();
        var rawEnglish = EnglishPhrasesInput.Text.Trim();

        if (string.IsNullOrWhiteSpace(rawSpanish) && string.IsNullOrWhiteSpace(rawEnglish))
        {
            MessageBox.Show(
                this,
                "Escribe al menos una palabra clave en la Casilla ES (Español) o en la Casilla EN (Inglés).",
                "Keyword requerida",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            SpanishPhrasesInput.Focus();
            return;
        }

        if (_stagedCommandBinding.IsEmpty && _stagedMacroSteps.Count == 0)
        {
            MessageBox.Show(this, "Haz clic en el botón de Keystroke y presiona la tecla (o arma pasos de combo) que deseas ejecutar.", "Keystroke requerido", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(HoldDurationInput.Text, out int holdMs))
            holdMs = 55;
        if (!int.TryParse(CooldownInput.Text, out int cooldownMs))
            cooldownMs = 450;

        var actionMode = ParseComboTag(ActionModeComboBox, KeyActionMode.PressAndRelease);
        var soundEffect = ParseComboTag(RpgSoundComboBox, RpgSoundEffect.None);

        var finalSteps = _stagedMacroSteps.Select(s => s.Clone()).ToList();
        HotKeyBinding finalKeystroke;
        if (finalSteps.Count > 0)
        {
            // If user recorded a trailing key without clicking +Paso, include it seamlessly at the end
            if (!_stagedCommandBinding.IsEmpty)
            {
                finalSteps.Add(new MacroStep
                {
                    Keystroke = _stagedCommandBinding.Clone(),
                    HoldDurationMs = Math.Clamp(holdMs, 10, 5000),
                    DelayAfterMs = 0,
                    RandomJitterPercent = ParseMacroJitterPercent()
                });
            }
            finalKeystroke = finalSteps[0].Keystroke.Clone();
        }
        else
        {
            finalKeystroke = _stagedCommandBinding.Clone();
        }

        if (_editingEntry is not null)
        {
            _editingEntry.SpanishPhrases = rawSpanish;
            _editingEntry.EnglishPhrases = rawEnglish;
            _editingEntry.ActionMode = actionMode;
            _editingEntry.SoundEffect = soundEffect;
            _editingEntry.Keystroke = finalKeystroke;
            _editingEntry.MacroSteps = finalSteps;
            _editingEntry.HoldDurationMs = holdMs;
            _editingEntry.CooldownMs = cooldownMs;
            _editingEntry.RefreshDisplayProperties();
            AppendLog($"✏️ Comando actualizado: \"{_editingEntry.PhrasesSummary}\" → {_editingEntry.KeystrokeDisplay}");
        }
        else
        {
            var created = new VoiceCommandEntry
            {
                IsEnabled = true,
                SpanishPhrases = rawSpanish,
                EnglishPhrases = rawEnglish,
                ActionMode = actionMode,
                SoundEffect = soundEffect,
                Keystroke = finalKeystroke,
                MacroSteps = finalSteps,
                HoldDurationMs = holdMs,
                CooldownMs = cooldownMs
            };

            _activeProfile.Commands.Add(created);
            _commandsView.Add(created);
            AppendLog($"➕ Comando agregado: \"{created.PhrasesSummary}\" → {created.KeystrokeDisplay}");
        }

        PersistAndRebuildGrammar();
        ResetCommandEditor();
    }

    private void CommandEnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        PersistAndRebuildGrammar();
    }

    private async void TestCommandRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VoiceCommandEntry entry)
            return;

        AppendLog($"⏳ Probando '{entry.KeystrokeDisplay}' en 2 segundos... cambia a la ventana/juego destino.");
        await Task.Delay(2000);
        await _keystrokeService.ExecuteCommandKeystrokeAsync(entry);
        AppendLog($"✅ Keystroke de prueba enviado: {entry.KeystrokeDisplay}");
    }

    private void DeleteCommandRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VoiceCommandEntry entry)
            return;

        _activeProfile.Commands.Remove(entry);
        _commandsView.Remove(entry);

        if (_editingEntry == entry)
            ResetCommandEditor();

        PersistAndRebuildGrammar();
        AppendLog($"🗑️ Comando eliminado: \"{entry.PhrasesSummary}\"");
    }

    private void PersistAndRebuildGrammar()
    {
        _configService.Save(_config);
        GrimoireHeaderText.Text = $"Grimorio de Atajos — Perfil: {_activeProfile.Name}";
        UpdateCommandCountLabel();
        if (_voiceService.IsInitialized)
            _voiceService.UpdateCommands(_commandsView);
    }

    private void UpdateCommandCountLabel()
    {
        int active = _commandsView.Count(c => c.IsEnabled);
        CommandCountText.Text = $"{active}/{_commandsView.Count} activos";
    }

    private void EnglishPhrasesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressUiEvents)
            UpdateDictionaryWarning();
    }

    private void UpdateDictionaryWarning()
    {
        if (_voiceService is null || DictionaryWarningText is null || EnglishPhrasesInput is null)
            return;

        if (!_voiceService.IsInitialized || string.IsNullOrWhiteSpace(EnglishPhrasesInput.Text))
        {
            DictionaryWarningText.Visibility = Visibility.Collapsed;
            return;
        }

        var unknown = _voiceService.GetUnknownEnglishWordsWarning(EnglishPhrasesInput.Text);
        if (unknown.Count == 0)
        {
            DictionaryWarningText.Visibility = Visibility.Collapsed;
        }
        else
        {
            DictionaryWarningText.Text =
                $"ℹ️ Fuera del diccionario EN: {string.Join(", ", unknown)}. En inglés usa palabras reales o cómo suenan fonéticamente.";
            DictionaryWarningText.Visibility = Visibility.Visible;
        }
    }

    // ==================== INTERACTIVE KEY & MOUSE RECORDERS ====================

    private void RecordCommandKeyBtn_Click(object sender, RoutedEventArgs e)
    {
        StartRecording(ActiveRecorderTarget.CommandKeystroke);
        RecordCommandKeyLabel.Text = "⌨️ Presiona tecla, combinación o Mouse4/5... (Esc cancela)";
        RecordCommandKeyBtn.Focus();
    }

    private void RecordMuteHotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        StartRecording(ActiveRecorderTarget.MuteHotkey);
        RecordMuteHotkeyBtn.Content = "Presiona tecla...";
        RecordMuteHotkeyBtn.Focus();
    }

    private void RecordPttHotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        StartRecording(ActiveRecorderTarget.PttHotkey);
        RecordPttHotkeyBtn.Content = "Presiona tecla/mouse...";
        RecordPttHotkeyBtn.Focus();
    }

    private void StartRecording(ActiveRecorderTarget target)
    {
        _recorderTarget = target;
        _recordingStartedTick = Environment.TickCount64;
        _pendingLoneModifierKey = Key.None;
        _globalHooks.IsSuspended = true;
    }

    private void StopRecording()
    {
        _recorderTarget = ActiveRecorderTarget.None;
        _pendingLoneModifierKey = Key.None;
        _globalHooks.IsSuspended = false;
        UpdateStagedCommandKeyLabel();
        UpdateGlobalHotkeyButtonLabels();
    }

    private void RecorderButton_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_recorderTarget != ActiveRecorderTarget.None)
            StopRecording();
    }

    private void CommandRecorder_PreviewKeyDown(object sender, KeyEventArgs e) =>
        HandleRecorderKeyDown(e, ActiveRecorderTarget.CommandKeystroke);

    private void CommandRecorder_PreviewKeyUp(object sender, KeyEventArgs e) =>
        HandleRecorderKeyUp(e, ActiveRecorderTarget.CommandKeystroke);

    private void CommandRecorder_PreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        HandleRecorderMouseDown(e, ActiveRecorderTarget.CommandKeystroke);

    private void GlobalRecorder_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recorderTarget is ActiveRecorderTarget.MuteHotkey or ActiveRecorderTarget.PttHotkey)
            HandleRecorderKeyDown(e, _recorderTarget);
    }

    private void GlobalRecorder_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_recorderTarget is ActiveRecorderTarget.MuteHotkey or ActiveRecorderTarget.PttHotkey)
            HandleRecorderKeyUp(e, _recorderTarget);
    }

    private void GlobalRecorder_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_recorderTarget is ActiveRecorderTarget.MuteHotkey or ActiveRecorderTarget.PttHotkey)
            HandleRecorderMouseDown(e, _recorderTarget);
    }

    private void HandleRecorderKeyDown(KeyEventArgs e, ActiveRecorderTarget expectedTarget)
    {
        if (_recorderTarget != expectedTarget)
            return;

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            StopRecording();
            return;
        }

        if (IsModifierOnlyKey(key))
        {
            _pendingLoneModifierKey = key;
            return;
        }

        _pendingLoneModifierKey = Key.None;
        var binding = KeystrokeService.CreateFromWpfKey(key, Keyboard.Modifiers);
        ApplyRecordedBinding(binding);
    }

    private void HandleRecorderKeyUp(KeyEventArgs e, ActiveRecorderTarget expectedTarget)
    {
        if (_recorderTarget != expectedTarget)
            return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_pendingLoneModifierKey != Key.None && key == _pendingLoneModifierKey)
        {
            e.Handled = true;
            var binding = KeystrokeService.CreateFromWpfKey(key, ModifierKeys.None);
            ApplyRecordedBinding(binding);
        }
    }

    private void HandleRecorderMouseDown(MouseButtonEventArgs e, ActiveRecorderTarget expectedTarget)
    {
        if (_recorderTarget != expectedTarget)
            return;

        // Prevent the button click that just opened recording from immediately capturing Left Click
        if ((Environment.TickCount64 - _recordingStartedTick) < 180)
            return;

        int mouseBtn = e.ChangedButton switch
        {
            MouseButton.Left when expectedTarget == ActiveRecorderTarget.CommandKeystroke => 1,
            MouseButton.Right when expectedTarget == ActiveRecorderTarget.CommandKeystroke => 2,
            MouseButton.Middle => 3,
            MouseButton.XButton1 => 4,
            MouseButton.XButton2 => 5,
            _ => 0
        };

        if (mouseBtn == 0)
            return;

        e.Handled = true;
        var mods = Keyboard.Modifiers;
        var binding = new HotKeyBinding
        {
            InputType = TriggerInputType.Mouse,
            MouseButton = mouseBtn,
            Ctrl = mods.HasFlag(ModifierKeys.Control),
            Shift = mods.HasFlag(ModifierKeys.Shift),
            Alt = mods.HasFlag(ModifierKeys.Alt),
            Win = mods.HasFlag(ModifierKeys.Windows),
            KeyName = $"Mouse{mouseBtn}"
        };

        ApplyRecordedBinding(binding);
    }

    private void ApplyRecordedBinding(HotKeyBinding binding)
    {
        var target = _recorderTarget;
        _recorderTarget = ActiveRecorderTarget.None;
        _pendingLoneModifierKey = Key.None;
        _globalHooks.IsSuspended = false;

        switch (target)
        {
            case ActiveRecorderTarget.CommandKeystroke:
                _stagedCommandBinding = binding;
                UpdateStagedCommandKeyLabel();
                break;

            case ActiveRecorderTarget.MuteHotkey:
                _config.MuteToggleHotkey = binding;
                _globalHooks.MuteToggleBinding = binding.Clone();
                _configService.Save(_config);
                UpdateGlobalHotkeyButtonLabels();
                AppendLog($"⌨️ Tecla de Mute global asignada a: {binding.DisplayText}");
                break;

            case ActiveRecorderTarget.PttHotkey:
                _config.PushToTalkHotkey = binding;
                _globalHooks.PushToTalkBinding = binding.Clone();
                _configService.Save(_config);
                UpdateGlobalHotkeyButtonLabels();
                RefreshStatusVisuals();
                AppendLog($"🎙️ Tecla Push-to-Talk asignada a: {binding.DisplayText}");
                break;
        }
    }

    private void UpdateStagedCommandKeyLabel()
    {
        if (_stagedCommandBinding.IsEmpty)
        {
            RecordCommandKeyLabel.Text = _stagedMacroSteps.Count > 0
                ? "❖ Graba siguiente tecla para +Paso (o guarda combo)..."
                : "❖ Haz clic aquí y presiona tecla o mouse...";
        }
        else if (_stagedCommandBinding.InputType == TriggerInputType.Mouse)
        {
            RecordCommandKeyLabel.Text = $"❖ {_stagedCommandBinding.DisplayText}";
        }
        else
        {
            RecordCommandKeyLabel.Text = $"❖ {_stagedCommandBinding.DisplayText}  (ScanCode: 0x{_stagedCommandBinding.ScanCode:X2})";
        }
    }

    private void UpdateGlobalHotkeyButtonLabels()
    {
        RecordMuteHotkeyBtn.Content = _config.MuteToggleHotkey.DisplayText;
        RecordPttHotkeyBtn.Content = _config.PushToTalkHotkey.DisplayText;
    }

    private static bool IsModifierOnlyKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin;

    // ==================== FOOTER, ADMIN & TRAY ====================

    private void FooterSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        _config.TriggerOnPartialResults = PartialTriggerCheckBox.IsChecked == true;
        _config.PlaySoundOnMuteToggle = SoundFeedbackCheckBox.IsChecked == true;
        _config.MinimizeToTrayOnClose = MinimizeToTrayCheckBox.IsChecked == true;

        _voiceService.TriggerOnPartialResults = _config.TriggerOnPartialResults;
        _configService.Save(_config);
    }

    private void SpanishSensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpanishSensitivityValueText is not null)
            SpanishSensitivityValueText.Text = $"{(int)Math.Round(e.NewValue * 100)}%";

        if (_suppressUiEvents || _voiceService is null)
            return;

        _config.SpanishSensitivity = Math.Round(e.NewValue, 2);
        _voiceService.SpanishSensitivity = _config.SpanishSensitivity;
        _configService.Save(_config);
    }

    private void AdminElevateButton_Click(object sender, RoutedEventArgs e)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            });
            _forceExit = true;
            Close();
        }
        catch
        {
            // User declined UAC prompt
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_forceExit && _config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _trayService.ShowBalloon("VoiceToHotkey sigue activo", "La aplicación continúa escuchando en segundo plano.");
            return;
        }

        _learnCts?.Cancel();
        _keystrokeService.ReleaseAllHeldKeys();
        _overlayWindow?.Close();
        _globalHooks.Dispose();
        _voiceService.Dispose();
        _soundService.Dispose();
        _trayService.Dispose();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => ActivityLogList.Items.Clear();

    private void KofiSupportButton_Click(object sender, RoutedEventArgs e) => OpenKofiSupportPage();

    private static void OpenKofiSupportPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(KofiUrl)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell open error
        }
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        ActivityLogList.Items.Insert(0, line);
        while (ActivityLogList.Items.Count > 80)
            ActivityLogList.Items.RemoveAt(ActivityLogList.Items.Count - 1);
    }

    private static void SelectComboItemByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static TEnum ParseComboTag<TEnum>(ComboBox combo, TEnum fallback) where TEnum : struct
    {
        if (combo.SelectedItem is ComboBoxItem item
            && Enum.TryParse<TEnum>(item.Tag?.ToString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        return fallback;
    }
}
