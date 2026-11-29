using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using VoiceToHotkey.Models;
using VoiceToHotkey.Services;
using Xunit.Abstractions;

namespace VoiceToHotkey.Tests;

public class VoiceToHotkeyCoreTests(ITestOutputHelper output)
{
    [Fact]
    public void NativeVoskLibrary_LoadsCleanlyOnX64()
    {
        Vosk.Vosk.SetLogLevel(-1);
    }

    [Fact]
    public void NativeInput_ShouldHaveExact64BitWin32Size_AndProperScanCodeFlags()
    {
        Assert.Equal(40, Marshal.SizeOf<KeystrokeService.NativeInput>());

        var down = KeystrokeService.CreateScanCodeInput(0x13, isExtended: false, keyUp: false);
        Assert.Equal(1u, down.Type);
        Assert.Equal((ushort)0x13, down.Union.Keyboard.ScanCode);
        Assert.Equal(0x0008u, down.Union.Keyboard.Flags);

        var upExtended = KeystrokeService.CreateScanCodeInput(0x48, isExtended: true, keyUp: true);
        Assert.Equal(0x0008u | 0x0001u | 0x0002u, upExtended.Union.Keyboard.Flags);
    }

    [Fact]
    public void CreateFromWpfKey_HandlesModifiers_ExtendedKeys_AndLoneModifier()
    {
        var combo = KeystrokeService.CreateFromWpfKey(Key.R, ModifierKeys.Control | ModifierKeys.Shift);
        Assert.True(combo.Ctrl);
        Assert.True(combo.Shift);
        Assert.False(combo.Alt);
        Assert.True(combo.ScanCode > 0);
        Assert.Equal("Ctrl + Shift + R", combo.DisplayText);

        var loneShift = KeystrokeService.CreateFromWpfKey(Key.LeftShift, ModifierKeys.Shift);
        Assert.False(loneShift.Shift);
        Assert.Equal("LShift", loneShift.DisplayText);

        var arrowUp = KeystrokeService.CreateFromWpfKey(Key.Up, ModifierKeys.None);
        Assert.True(arrowUp.IsExtended);
    }

    [Fact]
    public void PhraseNormalization_SeparateEsAndEnBoxes_AndDiacriticsRemoval()
    {
        var entry = new VoiceCommandEntry
        {
            SpanishPhrases = "  REGENERACIÓN , FUEGO VERDE , ATAQUE ",
            EnglishPhrases = " WRATH ; DOOM , ATTACK "
        };

        Assert.Equal(["regeneración", "fuego verde", "ataque"], entry.GetSpanishPhraseList());
        Assert.Equal(["wrath", "doom", "attack"], entry.GetEnglishPhraseList());
        Assert.Equal("ultima accion", VoiceCommandEntry.RemoveDiacritics("última acción"));
        Assert.Equal("cañon", VoiceCommandEntry.RemoveDiacritics("cañón"));
    }

    [Fact]
    public void LegacySinglePhrases_MigratesCleanlyToSeparateSpanishAndEnglishBoxes()
    {
        var legacy = new VoiceCommandEntry
        {
            Phrases = "colera, wrath",
            Language = CommandLanguage.Both
        };
        legacy.MigrateLegacyPhrasesIfNeeded();

        Assert.Equal("colera", legacy.SpanishPhrases);
        Assert.Equal("wrath", legacy.EnglishPhrases);
        Assert.Null(legacy.Phrases);
    }

    [Theory]
    [InlineData("recargar", "recargar", true)]
    [InlineData("vamos a recargar ahora", "recargar", true)]
    [InlineData("open map", "open map", true)]
    [InlineData("please open map now", "open map", true)]
    [InlineData("armar", "mar", false)]
    [InlineData("recargando", "recargar", false)]
    public void ContainsWholePhrase_RespectsWordBoundaries(string transcript, string phrase, bool expected)
    {
        Assert.Equal(expected, VoiceRecognitionService.ContainsWholePhrase(transcript, phrase));
    }

    [Fact]
    public void ConfigService_RoundTripsProfilesAndSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"VoiceToHotkeyTests_{Guid.NewGuid():N}");
        try
        {
            var svc = new ConfigService(tempDir);
            var cfg = svc.Load();

            Assert.NotEmpty(cfg.Profiles);
            Assert.Equal(ListeningMode.Continuous, cfg.Mode);

            cfg.Mode = ListeningMode.PushToTalk;
            cfg.ActiveListeningLanguage = CommandLanguage.English;
            cfg.SpanishSensitivity = 0.85;
            svc.Save(cfg);

            var reloaded = svc.Load();
            Assert.Equal(ListeningMode.PushToTalk, reloaded.Mode);
            Assert.Equal(CommandLanguage.English, reloaded.ActiveListeningLanguage);
            Assert.Equal(0.85, reloaded.SpanishSensitivity, 2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Regeneración", "regeneración", true)]
    [InlineData("regeneracion", "regeneración", true)]
    [InlineData("cólera", "colera", true)]
    [InlineData("koleda", "colera", true)]
    [InlineData("golera", "colera", true)]
    [InlineData("fuego lunar", "fuego lunar", true)]
    [InlineData("fuego luna", "fuego lunar", true)]
    [InlineData("juego lunar", "fuego lunar", true)]
    [InlineData("echiso", "hechizo", true)]
    [InlineData("kasar", "cazar", true)]
    [InlineData("yubia estelar", "lluvia estelar", true)]
    [InlineData("ekudo", "escudo", true)]
    [InlineData("contar", "cortar", false)]
    [InlineData("alma", "arma", false)]
    public void MatchesCommandPhrase_HandlesLatinAmericanSpanishAccentsWithoutFalsePositives(
        string spokenTranscript,
        string configuredPhrase,
        bool expected)
    {
        Assert.Equal(
            expected,
            VoiceRecognitionService.MatchesCommandPhrase(spokenTranscript, configuredPhrase, enableLatinSpanishPhonetics: true));
    }

    [Fact]
    public async Task MoonshineRollingWindow_DetectsRegeneracionFuegoLunarAndColera_EvenWithQuietMic()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var esDir = Path.Combine(repoRoot, "publish", "data", "models", ModelManagerService.SpanishModelFolderName);
        var enDir = Path.Combine(repoRoot, "publish", "data", "models", ModelManagerService.EnglishModelFolderName);
        var wavRegen = Path.Combine(Path.GetTempPath(), "vth_ms_regeneracion.wav");
        var wavFuego = Path.Combine(Path.GetTempPath(), "vth_ms_fuegolunar.wav");
        var wavColera = Path.Combine(Path.GetTempPath(), "vth_ms_colera.wav");

        if (!Directory.Exists(esDir) || !Directory.Exists(enDir) || !File.Exists(wavRegen))
            return;

        using var service = new VoiceRecognitionService();
        service.ActiveLanguage = CommandLanguage.Spanish;
        await service.InitializeModelsAsync(esDir, enDir);
        Assert.True(service.IsInitialized);

        service.UpdateCommands(
        [
            new VoiceCommandEntry
            {
                IsEnabled = true,
                SpanishPhrases = "regeneración",
                EnglishPhrases = "wrath",
                Keystroke = new HotKeyBinding { ScanCode = 2, KeyName = "1" }
            },
            new VoiceCommandEntry
            {
                IsEnabled = true,
                SpanishPhrases = "fuego lunar",
                EnglishPhrases = "moon fire",
                Keystroke = new HotKeyBinding { ScanCode = 3, KeyName = "2" }
            },
            new VoiceCommandEntry
            {
                IsEnabled = true,
                SpanishPhrases = "colera",
                Keystroke = new HotKeyBinding { ScanCode = 4, KeyName = "3" }
            }
        ]);

        var detected = new List<string>();
        var transcripts = new List<string>();
        service.PartialTranscriptChanged += t => transcripts.Add(t);
        service.CommandDetected += ev => detected.Add($"{ev.DetectedLanguage}:{ev.MatchedPhrase}");

        // Stream "regeneración" attenuated to 15% volume (quiet headset mic simulation!) + "fuego lunar" + "cólera"
        // Wait 400ms wall-clock between separate utterances just like a real speaker so cross-engine lockout resets naturally
        await StreamWavIn30MsChunksAsync(service, wavRegen, gainScale: 0.15f);
        await Task.Delay(400);
        await StreamWavIn30MsChunksAsync(service, wavFuego, gainScale: 1.0f);
        await Task.Delay(400);
        await StreamWavIn30MsChunksAsync(service, wavColera, gainScale: 0.25f);

        output.WriteLine($"Detected ({detected.Count}): {string.Join(", ", detected)}");

        // Crucial anti-double-trigger assertion: 3 spoken phrases MUST produce EXACTLY 3 hotkey triggers (never 4, 5, or 6!)
        Assert.Equal(3, detected.Count);
        Assert.Equal("ES:regeneración", detected[0]);
        Assert.Equal("ES:fuego lunar", detected[1]);
        Assert.Equal("ES:colera", detected[2]);
    }

    private static async Task StreamWavIn30MsChunksAsync(VoiceRecognitionService svc, string wavPath, float gainScale)
    {
        var raw = await File.ReadAllBytesAsync(wavPath);
        const int chunkBytes = 960; // 30ms @ 16kHz 16-bit mono

        // 150ms silence before utterance
        svc.FeedPcm16ChunkForTesting(new byte[4800], 4800);

        for (int offset = 44; offset < raw.Length; offset += chunkBytes)
        {
            int len = Math.Min(chunkBytes, raw.Length - offset);
            var chunk = new byte[len];
            for (int i = 0; i + 1 < len; i += 2)
            {
                short s = (short)(raw[offset + i] | (raw[offset + i + 1] << 8));
                short scaled = (short)Math.Clamp(s * gainScale, short.MinValue, short.MaxValue);
                chunk[i] = (byte)(scaled & 0xFF);
                chunk[i + 1] = (byte)((scaled >> 8) & 0xFF);
            }
            svc.FeedPcm16ChunkForTesting(chunk, len);
        }

        // 500ms trailing silence after utterance
        for (int s = 0; s < 10; s++)
            svc.FeedPcm16ChunkForTesting(new byte[960], 960);
    }

    [Fact]
    public void SoundFeedbackService_SynthesizePcm16_ProducesValidPcmForAllEffects()
    {
        Assert.Empty(SoundFeedbackService.SynthesizePcm16(RpgSoundEffect.None, 0.8));

        var effects = new[]
        {
            RpgSoundEffect.ArcaneChime,
            RpgSoundEffect.FirePulse,
            RpgSoundEffect.HealingAura,
            RpgSoundEffect.TacticalRune
        };

        foreach (var effect in effects)
        {
            var pcm = SoundFeedbackService.SynthesizePcm16(effect, 0.65);
            Assert.NotEmpty(pcm);
            Assert.Equal(0, pcm.Length % 2);
            Assert.True(pcm.Any(b => b != 0), $"Effect {effect} produced silent buffer.");
        }
    }

    [Fact]
    public void MacroSteps_AndMouseButtons_FormatDisplayAndPersistCleanly()
    {
        var cmd = new VoiceCommandEntry
        {
            SpanishPhrases = "burst combo",
            SoundEffect = RpgSoundEffect.FirePulse,
            MacroSteps =
            [
                new MacroStep
                {
                    Keystroke = KeystrokeService.CreateFromWpfKey(Key.F1, ModifierKeys.Control),
                    HoldDurationMs = 50,
                    DelayAfterMs = 90
                },
                new MacroStep
                {
                    Keystroke = new HotKeyBinding { InputType = TriggerInputType.Mouse, MouseButton = 2, KeyName = "Mouse2" },
                    HoldDurationMs = 40,
                    DelayAfterMs = 0
                }
            ]
        };

        Assert.True(cmd.HasValidAction);
        Assert.Equal("⚡ Ctrl + F1 ➔ Click Derecho", cmd.KeystrokeDisplay);
        Assert.Equal("Combo (2 pasos)", cmd.ActionModeDisplay);

        var cloned = cmd.Clone();
        Assert.Equal(RpgSoundEffect.FirePulse, cloned.SoundEffect);
        Assert.Equal(2, cloned.MacroSteps.Count);
        Assert.Equal(90, cloned.MacroSteps[0].DelayAfterMs);

        var leftClick = new HotKeyBinding { InputType = TriggerInputType.Mouse, MouseButton = 1 };
        Assert.Equal("Click Izquierdo", leftClick.DisplayText);
    }

    [Fact]
    public void AppConfig_PersistsOverlayAndNoiseGateSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vth_cfg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgSvc = new ConfigService(tempDir);
            var cfg = AppConfig.CreateDefault();
            cfg.NoiseGateThreshold = 0.22;
            cfg.RpgSoundVolume = 0.80;
            cfg.OverlayEnabled = true;
            cfg.OverlayClickThrough = false;
            cfg.OverlayLeft = 420;
            cfg.OverlayTop = 140;
            cfgSvc.Save(cfg);

            var loaded = cfgSvc.Load();
            Assert.Equal(0.22, loaded.NoiseGateThreshold, 3);
            Assert.Equal(0.80, loaded.RpgSoundVolume, 3);
            Assert.True(loaded.OverlayEnabled);
            Assert.False(loaded.OverlayClickThrough);
            Assert.Equal(420, loaded.OverlayLeft);
            Assert.Equal(140, loaded.OverlayTop);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task NoiseGateThreshold_ClampsProperly_AndBlocksLowLevelSpeechWhenRaisedHigh()
    {
        using var service = new VoiceRecognitionService();
        service.NoiseGateThreshold = 0.95;
        Assert.Equal(0.60, service.NoiseGateThreshold, 3);
        service.NoiseGateThreshold = -0.20;
        Assert.Equal(0.0, service.NoiseGateThreshold, 3);

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var esDir = Path.Combine(repoRoot, "publish", "data", "models", ModelManagerService.SpanishModelFolderName);
        var enDir = Path.Combine(repoRoot, "publish", "data", "models", ModelManagerService.EnglishModelFolderName);
        var wavColera = Path.Combine(Path.GetTempPath(), "vth_ms_colera.wav");
        if (!Directory.Exists(esDir) || !Directory.Exists(enDir) || !File.Exists(wavColera))
            return;

        service.ActiveLanguage = CommandLanguage.Spanish;
        await service.InitializeModelsAsync(esDir, enDir);
        service.UpdateCommands(
        [
            new VoiceCommandEntry
            {
                IsEnabled = true,
                SpanishPhrases = "colera",
                Keystroke = new HotKeyBinding { ScanCode = 4, KeyName = "3" }
            }
        ]);

        var detected = new List<string>();
        service.CommandDetected += ev => detected.Add(ev.MatchedPhrase);

        // Set NoiseGate high (0.55) while streaming quiet speech (~15% gain) -> must NOT trigger
        service.NoiseGateThreshold = 0.55;
        await StreamWavIn30MsChunksAsync(service, wavColera, gainScale: 0.12f);
        Assert.Empty(detected);

        // Lower NoiseGate to 0.05 -> quiet speech passes gate cleanly and triggers once
        await Task.Delay(420);
        service.NoiseGateThreshold = 0.05;
        await StreamWavIn30MsChunksAsync(service, wavColera, gainScale: 0.25f);
        Assert.Single(detected);
    }

    [Fact]
    public void OverlayPointerAction_ClickTogglesMute_AndCtrlOrUnlockedMoveDragsOrb()
    {
        // Locked (Fijo) normal click -> toggles Voice Detection ON/OFF (Green/Red)
        Assert.Equal(
            OrbPointerAction.ToggleMute,
            OverlayWindow.ResolveOrbPointerAction(isPositionLocked: true, isCtrlHeld: false, exceededDragThreshold: false));

        // Locked (Fijo) with Ctrl + Click -> drags the Mini-Orb immediately
        Assert.Equal(
            OrbPointerAction.StartDrag,
            OverlayWindow.ResolveOrbPointerAction(isPositionLocked: true, isCtrlHeld: true, exceededDragThreshold: false));

        // Unlocked (Mover) short click -> toggles Mute without unintended move
        Assert.Equal(
            OrbPointerAction.ToggleMute,
            OverlayWindow.ResolveOrbPointerAction(isPositionLocked: false, isCtrlHeld: false, exceededDragThreshold: false));

        // Unlocked (Mover) click + move past threshold -> drags cleanly
        Assert.Equal(
            OrbPointerAction.StartDrag,
            OverlayWindow.ResolveOrbPointerAction(isPositionLocked: false, isCtrlHeld: false, exceededDragThreshold: true));
    }

    [Fact]
    public void ComputeRandomizedDurationMs_AppliesPercentageJitterWithinBounds_AndFormatsDisplay()
    {
        // Zero jitter returns exact clamped base value regardless of random sample
        Assert.Equal(100, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 0, unitSample: -1.0));
        Assert.Equal(100, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 0, unitSample: 1.0));

        // 25% jitter around 100ms maps [-1.0 .. +1.0] -> [75ms .. 125ms]
        Assert.Equal(75, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 25, unitSample: -1.0));
        Assert.Equal(100, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 25, unitSample: 0.0));
        Assert.Equal(125, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 25, unitSample: 1.0));

        // Jitter above 80% is safely clamped to 80% (100ms -> min 20ms, max 180ms)
        Assert.Equal(20, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 95, unitSample: -1.0));
        Assert.Equal(180, KeystrokeService.ComputeRandomizedDurationMs(100, jitterPercent: 95, unitSample: 1.0));

        var step = new MacroStep
        {
            Keystroke = new HotKeyBinding { ScanCode = 2, KeyName = "1" },
            HoldDurationMs = 55,
            DelayAfterMs = 120,
            RandomJitterPercent = 25
        };
        Assert.Contains("(±25%)", step.DisplayText);

        var cmd = new VoiceCommandEntry
        {
            SpanishPhrases = "combo",
            MacroSteps = [step]
        };
        Assert.Equal("Combo (1p ±25%)", cmd.ActionModeDisplay);
    }
}
