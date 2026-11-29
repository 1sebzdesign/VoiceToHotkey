namespace VoiceToHotkey.Models;

public sealed class VoiceProfile
{
    public string Name { get; set; } = "Gaming General";
    public List<VoiceCommandEntry> Commands { get; set; } = [];
}

public sealed class AppConfig
{
    public string SelectedMicrophoneName { get; set; } = string.Empty;
    public ListeningMode Mode { get; set; } = ListeningMode.Continuous;
    public CommandLanguage ActiveListeningLanguage { get; set; } = CommandLanguage.Spanish;

    public HotKeyBinding MuteToggleHotkey { get; set; } = new()
    {
        InputType = TriggerInputType.Keyboard,
        ScanCode = 0x43, // F9
        VirtualKey = 0x78, // VK_F9
        KeyName = "F9"
    };

    public HotKeyBinding PushToTalkHotkey { get; set; } = new()
    {
        InputType = TriggerInputType.Mouse,
        MouseButton = 4, // Mouse4 / Side Button 1
        KeyName = "Mouse4"
    };

    public bool TriggerOnPartialResults { get; set; } = true;
    public double SpanishSensitivity { get; set; } = 0.70;
    public double NoiseGateThreshold { get; set; } = 0.08;
    public double RpgSoundVolume { get; set; } = 0.65;
    public bool MinimizeToTrayOnClose { get; set; } = false;
    public bool PlaySoundOnMuteToggle { get; set; } = true;
    public bool OverlayEnabled { get; set; } = false;
    public bool OverlayClickThrough { get; set; } = true;
    public double OverlayLeft { get; set; } = -1;
    public double OverlayTop { get; set; } = -1;
    public string ActiveProfileName { get; set; } = "Gaming General";
    public List<VoiceProfile> Profiles { get; set; } = [];

    public static AppConfig CreateDefault()
    {
        var defaultProfile = new VoiceProfile
        {
            Name = "Gaming General",
            Commands =
            [
                new VoiceCommandEntry
                {
                    SpanishPhrases = "recargar",
                    EnglishPhrases = "reload",
                    HoldDurationMs = 55,
                    CooldownMs = 450,
                    Keystroke = new HotKeyBinding { ScanCode = 0x13, VirtualKey = 'R', KeyName = "R" }
                },
                new VoiceCommandEntry
                {
                    SpanishPhrases = "mapa",
                    EnglishPhrases = "map",
                    HoldDurationMs = 55,
                    CooldownMs = 500,
                    Keystroke = new HotKeyBinding { ScanCode = 0x32, VirtualKey = 'M', KeyName = "M" }
                },
                new VoiceCommandEntry
                {
                    SpanishPhrases = "inventario",
                    EnglishPhrases = "inventory",
                    HoldDurationMs = 55,
                    CooldownMs = 500,
                    Keystroke = new HotKeyBinding { ScanCode = 0x0F, VirtualKey = 0x09, KeyName = "Tab" }
                },
                new VoiceCommandEntry
                {
                    SpanishPhrases = "curar",
                    EnglishPhrases = "heal",
                    HoldDurationMs = 55,
                    CooldownMs = 450,
                    Keystroke = new HotKeyBinding { ScanCode = 0x23, VirtualKey = 'H', KeyName = "H" }
                },
                new VoiceCommandEntry
                {
                    SpanishPhrases = "granada",
                    EnglishPhrases = "grenade",
                    HoldDurationMs = 55,
                    CooldownMs = 500,
                    Keystroke = new HotKeyBinding { ScanCode = 0x22, VirtualKey = 'G', KeyName = "G" }
                }
            ]
        };

        return new AppConfig
        {
            ActiveProfileName = defaultProfile.Name,
            Profiles = [defaultProfile]
        };
    }

    public VoiceProfile GetOrCreateActiveProfile()
    {
        if (Profiles.Count == 0)
        {
            var created = CreateDefault().Profiles[0];
            Profiles.Add(created);
            ActiveProfileName = created.Name;
            return created;
        }

        var match = Profiles.FirstOrDefault(p =>
            string.Equals(p.Name, ActiveProfileName, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
            return match;

        ActiveProfileName = Profiles[0].Name;
        return Profiles[0];
    }
}
