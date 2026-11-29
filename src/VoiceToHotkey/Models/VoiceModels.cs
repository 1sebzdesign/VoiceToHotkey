using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

namespace VoiceToHotkey.Models;

public enum CommandLanguage
{
    Spanish,
    English,
    Both
}

public enum ListeningMode
{
    Continuous,
    PushToTalk
}

public enum KeyActionMode
{
    PressAndRelease,
    ToggleHold
}

public enum TriggerInputType
{
    Keyboard,
    Mouse
}

public enum RpgSoundEffect
{
    None,
    ArcaneChime,
    FirePulse,
    HealingAura,
    TacticalRune
}

public sealed class MacroStep
{
    public HotKeyBinding Keystroke { get; set; } = new();
    public int HoldDurationMs { get; set; } = 55;
    public int DelayAfterMs { get; set; } = 80;
    public int RandomJitterPercent { get; set; } = 0;

    [JsonIgnore]
    public string DisplayText => RandomJitterPercent > 0
        ? $"{Keystroke.DisplayText} ({HoldDurationMs}ms) ⏱️ +{DelayAfterMs}ms (±{RandomJitterPercent}%)"
        : $"{Keystroke.DisplayText} ({HoldDurationMs}ms) ⏱️ +{DelayAfterMs}ms";

    public MacroStep Clone() => new()
    {
        Keystroke = Keystroke.Clone(),
        HoldDurationMs = Math.Clamp(HoldDurationMs, 10, 5000),
        DelayAfterMs = Math.Clamp(DelayAfterMs, 0, 5000),
        RandomJitterPercent = Math.Clamp(RandomJitterPercent, 0, 80)
    };
}

public sealed class HotKeyBinding
{
    public TriggerInputType InputType { get; set; } = TriggerInputType.Keyboard;
    public ushort ScanCode { get; set; }
    public int VirtualKey { get; set; }
    public bool IsExtended { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }
    public bool Win { get; set; }

    /// <summary>
    /// 0 = None, 1 = Left, 2 = Right, 3 = Middle, 4 = Mouse4 (XButton1), 5 = Mouse5 (XButton2)
    /// </summary>
    public int MouseButton { get; set; }

    public string KeyName { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsEmpty =>
        InputType == TriggerInputType.Keyboard
            ? (ScanCode == 0 && VirtualKey == 0)
            : MouseButton == 0;

    [JsonIgnore]
    public string DisplayText
    {
        get
        {
            if (IsEmpty)
                return "Sin asignar";

            var parts = new List<string>(5);
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            if (Win) parts.Add("Win");

            if (InputType == TriggerInputType.Mouse)
            {
                parts.Add(MouseButton switch
                {
                    1 => "Click Izquierdo",
                    2 => "Click Derecho",
                    3 => "Mouse Central",
                    4 => "Mouse4 (Lateral 1)",
                    5 => "Mouse5 (Lateral 2)",
                    _ => $"Mouse{MouseButton}"
                });
            }
            else
            {
                parts.Add(!string.IsNullOrWhiteSpace(KeyName) ? KeyName : $"SC:0x{ScanCode:X2}");
            }

            return string.Join(" + ", parts);
        }
    }

    public HotKeyBinding Clone() => new()
    {
        InputType = InputType,
        ScanCode = ScanCode,
        VirtualKey = VirtualKey,
        IsExtended = IsExtended,
        Ctrl = Ctrl,
        Shift = Shift,
        Alt = Alt,
        Win = Win,
        MouseButton = MouseButton,
        KeyName = KeyName
    };
}

public sealed class VoiceCommandEntry : INotifyPropertyChanged
{
    private bool _isEnabled = true;
    private string _spanishPhrases = string.Empty;
    private string _englishPhrases = string.Empty;
    private HotKeyBinding _keystroke = new();
    private KeyActionMode _actionMode = KeyActionMode.PressAndRelease;
    private int _holdDurationMs = 55;
    private int _cooldownMs = 450;
    private RpgSoundEffect _soundEffect = RpgSoundEffect.None;
    private int _triggerCount;
    private DateTime? _lastTriggeredAt;
    private bool _isCurrentlyHeld;

    public Guid Id { get; set; } = Guid.NewGuid();

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetField(ref _isEnabled, value);
    }

    public string SpanishPhrases
    {
        get => _spanishPhrases;
        set
        {
            if (SetField(ref _spanishPhrases, value))
            {
                OnPropertyChanged(nameof(SpanishSummary));
                OnPropertyChanged(nameof(PhrasesSummary));
            }
        }
    }

    public string EnglishPhrases
    {
        get => _englishPhrases;
        set
        {
            if (SetField(ref _englishPhrases, value))
            {
                OnPropertyChanged(nameof(EnglishSummary));
                OnPropertyChanged(nameof(PhrasesSummary));
            }
        }
    }

    /// <summary>
    /// Legacy single-box property retained only for automatic JSON migration from v1 configs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phrases { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommandLanguage? Language { get; set; }

    public HotKeyBinding Keystroke
    {
        get => _keystroke;
        set
        {
            if (SetField(ref _keystroke, value))
                OnPropertyChanged(nameof(KeystrokeDisplay));
        }
    }

    public KeyActionMode ActionMode
    {
        get => _actionMode;
        set
        {
            if (SetField(ref _actionMode, value))
                OnPropertyChanged(nameof(ActionModeDisplay));
        }
    }

    public int HoldDurationMs
    {
        get => _holdDurationMs;
        set => SetField(ref _holdDurationMs, Math.Clamp(value, 10, 5000));
    }

    public int CooldownMs
    {
        get => _cooldownMs;
        set => SetField(ref _cooldownMs, Math.Clamp(value, 100, 10000));
    }

    public List<MacroStep> MacroSteps { get; set; } = [];

    public RpgSoundEffect SoundEffect
    {
        get => _soundEffect;
        set => SetField(ref _soundEffect, value);
    }

    [JsonIgnore]
    public bool HasValidAction =>
        (Keystroke is not null && !Keystroke.IsEmpty)
        || MacroSteps.Any(s => s.Keystroke is not null && !s.Keystroke.IsEmpty);

    [JsonIgnore]
    public int TriggerCount
    {
        get => _triggerCount;
        set => SetField(ref _triggerCount, value);
    }

    [JsonIgnore]
    public DateTime? LastTriggeredAt
    {
        get => _lastTriggeredAt;
        set => SetField(ref _lastTriggeredAt, value);
    }

    [JsonIgnore]
    public bool IsCurrentlyHeld
    {
        get => _isCurrentlyHeld;
        set => SetField(ref _isCurrentlyHeld, value);
    }

    [JsonIgnore]
    public string KeystrokeDisplay
    {
        get
        {
            if (MacroSteps.Count > 0)
            {
                var valid = MacroSteps.Where(s => s.Keystroke is not null && !s.Keystroke.IsEmpty).ToList();
                if (valid.Count > 0)
                    return "⚡ " + string.Join(" ➔ ", valid.Select(s => s.Keystroke.DisplayText));
            }
            return Keystroke?.DisplayText ?? "Sin asignar";
        }
    }

    [JsonIgnore]
    public string ActionModeDisplay
    {
        get
        {
            if (MacroSteps.Count > 0)
            {
                int maxJitter = MacroSteps.Max(s => s.RandomJitterPercent);
                return maxJitter > 0
                    ? $"Combo ({MacroSteps.Count}p ±{maxJitter}%)"
                    : $"Combo ({MacroSteps.Count} pasos)";
            }

            return ActionMode switch
            {
                KeyActionMode.ToggleHold => "Toggle (Mantener)",
                _ => $"Tap ({HoldDurationMs} ms)"
            };
        }
    }

    [JsonIgnore]
    public string SpanishSummary
    {
        get
        {
            var list = GetSpanishPhraseList();
            return list.Count > 0 ? string.Join(", ", list) : "—";
        }
    }

    [JsonIgnore]
    public string EnglishSummary
    {
        get
        {
            var list = GetEnglishPhraseList();
            return list.Count > 0 ? string.Join(", ", list) : "—";
        }
    }

    [JsonIgnore]
    public string PhrasesSummary
    {
        get
        {
            var es = GetSpanishPhraseList();
            var en = GetEnglishPhraseList();
            if (es.Count > 0 && en.Count > 0)
                return $"ES: {string.Join(", ", es)} | EN: {string.Join(", ", en)}";
            if (es.Count > 0)
                return $"ES: {string.Join(", ", es)}";
            if (en.Count > 0)
                return $"EN: {string.Join(", ", en)}";
            return "—";
        }
    }

    public IReadOnlyList<string> GetSpanishPhraseList() => SplitAndNormalizePhrases(SpanishPhrases);

    public IReadOnlyList<string> GetEnglishPhraseList() => SplitAndNormalizePhrases(EnglishPhrases);

    public static IReadOnlyList<string> SplitAndNormalizePhrases(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw
            .Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeWhitespaceAndLower)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void MigrateLegacyPhrasesIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(SpanishPhrases) || !string.IsNullOrWhiteSpace(EnglishPhrases))
        {
            Phrases = null;
            Language = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(Phrases))
            return;

        var legacyLang = Language ?? CommandLanguage.Both;
        if (legacyLang == CommandLanguage.Spanish)
        {
            SpanishPhrases = Phrases;
        }
        else if (legacyLang == CommandLanguage.English)
        {
            EnglishPhrases = Phrases;
        }
        else
        {
            // Legacy Both: place items in both boxes if single, or split first->ES, rest->EN when 2 items
            var parts = SplitAndNormalizePhrases(Phrases);
            if (parts.Count == 2)
            {
                SpanishPhrases = parts[0];
                EnglishPhrases = parts[1];
            }
            else
            {
                SpanishPhrases = Phrases;
                EnglishPhrases = Phrases;
            }
        }

        Phrases = null;
        Language = null;
    }

    public static string NormalizeWhitespaceAndLower(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var parts = input.Trim().ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts);
    }

    public static string RemoveDiacritics(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch == '\u0303')
            {
                sb.Append(ch);
                continue;
            }
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Maps Spanish text to a canonical Latin American phonetic representation
    /// (seseo c/z->s, yeísmo ll->y, betacismo v->b, silent h, qu/c->k, ge/gi->je/ji).
    /// </summary>
    public static string ToLatinSpanishPhoneticKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var s = RemoveDiacritics(NormalizeWhitespaceAndLower(text));

        s = s.Replace("ch", "\u0001");
        s = s.Replace("ll", "y");
        s = s.Replace("que", "ke").Replace("qui", "ki");
        s = s.Replace("ge", "je").Replace("gi", "ji");
        s = s.Replace("gue", "ge").Replace("gui", "gi");
        s = s.Replace("ce", "se").Replace("ci", "si");
        s = s.Replace('z', 's');
        s = s.Replace('c', 'k');
        s = s.Replace('v', 'b');
        s = s.Replace("h", string.Empty);
        s = s.Replace("\u0001", "ch");

        return s;
    }

    /// <summary>
    /// Deterministic Spanish Grapheme-to-Phoneme (G2P) converter producing a contiguous canonical phoneme string
    /// aligned with the Latin American / Global Spanish IPA Zipformer phoneme inventory.
    /// ('C' = /tʃ/ 'ch', 'N' = /ɲ/ 'ñ', 'x' = /x/ 'j/ge/gi', 'y' = /ʝ|ʎ/ 'll/y', 's' = /s|θ/, 'r' = /r|ɾ/).
    /// </summary>
    public static string SpanishTextToCanonicalPhonemes(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var s = RemoveDiacritics(NormalizeWhitespaceAndLower(text));
        var raw = new StringBuilder(s.Length);

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            char next = i + 1 < s.Length ? s[i + 1] : '\0';
            char next2 = i + 2 < s.Length ? s[i + 2] : '\0';

            if (char.IsWhiteSpace(c) || (!char.IsLetter(c) && c != 'ñ'))
                continue;

            switch (c)
            {
                case 'c' when next == 'h':
                    raw.Append('C');
                    i++;
                    break;
                case 'l' when next == 'l':
                    raw.Append('y');
                    i++;
                    break;
                case 'r' when next == 'r':
                    raw.Append('r');
                    i++;
                    break;
                case 'q' when next == 'u' && (next2 is 'e' or 'i'):
                    raw.Append('k');
                    i++;
                    break;
                case 'g' when next == 'u' && (next2 is 'e' or 'i'):
                    raw.Append('g');
                    i++;
                    break;
                case 'g' when next is 'e' or 'i':
                    raw.Append('x');
                    break;
                case 'c' when next is 'e' or 'i':
                    raw.Append('s');
                    break;
                case 'c':
                case 'k':
                case 'q':
                    raw.Append('k');
                    break;
                case 'z':
                    raw.Append('s');
                    break;
                case 'v':
                case 'b':
                    raw.Append('b');
                    break;
                case 'j':
                    raw.Append('x');
                    break;
                case 'h':
                    // Silent in Spanish
                    break;
                case 'ñ':
                    raw.Append('N');
                    break;
                case 'x':
                    raw.Append("ks");
                    break;
                case 'y':
                    // Word-final 'y' (e.g. 'rey', 'hoy', 'y') sounds like vowel 'i'; before vowel it's palatal 'y'
                    bool nextIsVowel = next is 'a' or 'e' or 'i' or 'o' or 'u';
                    raw.Append(nextIsVowel ? 'y' : 'i');
                    break;
                case 'w':
                    raw.Append('u');
                    break;
                default:
                    raw.Append(c);
                    break;
            }
        }

        return CollapseDuplicatePhonemes(raw.ToString());
    }

    /// <summary>
    /// Normalizes raw IPA token array or string emitted by bookbot/sherpa-onnx-zipformer-streaming-robust-es-v0
    /// into the exact same contiguous canonical phoneme alphabet as SpanishTextToCanonicalPhonemes.
    /// </summary>
    public static string NormalizeModelIpaTokensToCanonicalPhonemes(string[]? tokens, string? fallbackText = null)
    {
        if (tokens is { Length: > 0 })
        {
            var sb = new StringBuilder(tokens.Length * 2);
            foreach (var rawTok in tokens)
            {
                var tok = rawTok.Trim();
                if (tok.Length == 0 || tok.StartsWith('<') || tok.StartsWith('#'))
                    continue;

                AppendNormalizedIpaUnit(sb, tok);
            }
            return CollapseDuplicatePhonemes(sb.ToString());
        }

        return NormalizeModelIpaToCanonicalPhonemes(fallbackText ?? string.Empty);
    }

    public static string NormalizeModelIpaToCanonicalPhonemes(string ipaText)
    {
        if (string.IsNullOrWhiteSpace(ipaText))
            return string.Empty;

        var s = ipaText
            .Replace("<eps>", string.Empty)
            .Replace("<UNK>", string.Empty)
            .Replace("#0", string.Empty)
            .Replace("t͡ʃ", "C")
            .Replace("tʃ", "C")
            .Replace("wa", "ua")
            .Replace("we", "ue")
            .Replace("wi", "ui")
            .Replace("wo", "uo");

        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch))
                continue;

            sb.Append(ch switch
            {
                'ɲ' => 'N',
                'ɾ' or 'r' => 'r',
                'ʎ' or 'ʝ' or 'j' => 'y',
                'θ' or 's' => 's',
                _ => ch
            });
        }

        return CollapseDuplicatePhonemes(sb.ToString());
    }

    private static void AppendNormalizedIpaUnit(StringBuilder sb, string tok)
    {
        switch (tok)
        {
            case "t͡ʃ":
            case "tʃ":
                sb.Append('C');
                break;
            case "ɲ":
                sb.Append('N');
                break;
            case "ɾ":
            case "r":
                sb.Append('r');
                break;
            case "ʎ":
            case "ʝ":
            case "j":
                sb.Append('y');
                break;
            case "θ":
            case "s":
                sb.Append('s');
                break;
            case "wa":
                sb.Append("ua");
                break;
            case "we":
                sb.Append("ue");
                break;
            case "wi":
                sb.Append("ui");
                break;
            case "wo":
                sb.Append("uo");
                break;
            default:
                sb.Append(tok);
                break;
        }
    }

    public static string CollapseDuplicatePhonemes(string s)
    {
        if (s.Length <= 1)
            return s;

        var sb = new StringBuilder(s.Length);
        sb.Append(s[0]);
        for (int i = 1; i < s.Length; i++)
        {
            if (s[i] != s[i - 1])
                sb.Append(s[i]);
        }
        return sb.ToString();
    }

    public void RefreshDisplayProperties()
    {
        OnPropertyChanged(nameof(KeystrokeDisplay));
        OnPropertyChanged(nameof(ActionModeDisplay));
        OnPropertyChanged(nameof(SpanishSummary));
        OnPropertyChanged(nameof(EnglishSummary));
        OnPropertyChanged(nameof(PhrasesSummary));
    }

    public VoiceCommandEntry Clone() => new()
    {
        Id = Id,
        IsEnabled = IsEnabled,
        SpanishPhrases = SpanishPhrases,
        EnglishPhrases = EnglishPhrases,
        Keystroke = Keystroke.Clone(),
        ActionMode = ActionMode,
        HoldDurationMs = HoldDurationMs,
        CooldownMs = CooldownMs,
        MacroSteps = MacroSteps.Select(s => s.Clone()).ToList(),
        SoundEffect = SoundEffect
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
