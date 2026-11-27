using System.Diagnostics.CodeAnalysis;

namespace SteelCue.Core.Hotkeys;

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x1,
    Control = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

/// <summary>Сочетание клавиш в виде «Ctrl+Alt+Space». Коды — виртуальные клавиши Windows.</summary>
public readonly record struct HotkeyGesture(HotkeyModifiers Modifiers, uint VirtualKey)
{
    private static readonly Dictionary<string, uint> NameToKey = BuildKeyTable();
    private static readonly Dictionary<uint, string> KeyToName = NameToKey
        .GroupBy(pair => pair.Value)
        .ToDictionary(group => group.Key, group => group.First().Key);

    public static bool TryParse(string? text, [NotNullWhen(true)] out HotkeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var modifiers = HotkeyModifiers.None;
        uint? key = null;

        foreach (var rawPart in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (rawPart.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    modifiers |= HotkeyModifiers.Control;
                    break;
                case "ALT":
                    modifiers |= HotkeyModifiers.Alt;
                    break;
                case "SHIFT":
                    modifiers |= HotkeyModifiers.Shift;
                    break;
                case "WIN" or "WINDOWS":
                    modifiers |= HotkeyModifiers.Win;
                    break;
                default:
                    if (key is not null || !NameToKey.TryGetValue(rawPart, out var parsed))
                    {
                        return false;
                    }

                    key = parsed;
                    break;
            }
        }

        if (key is null || !IsAllowed(modifiers, key.Value))
        {
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key.Value);
        return true;
    }

    public static bool IsSupportedKey(uint virtualKey) => KeyToName.ContainsKey(virtualKey);

    /// <summary>Без модификатора допускаются только функциональные клавиши, иначе перехватится обычный ввод.</summary>
    public static bool IsAllowed(HotkeyModifiers modifiers, uint virtualKey)
    {
        var isFunctionKey = virtualKey is >= 0x70 and <= 0x87;
        var hasStrongModifier = (modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Win)) != 0;
        return KeyToName.ContainsKey(virtualKey) && (isFunctionKey || hasStrongModifier);
    }

    public override string ToString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(HotkeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Win))
        {
            parts.Add("Win");
        }

        parts.Add(KeyToName.GetValueOrDefault(VirtualKey, $"0x{VirtualKey:X2}"));
        return string.Join('+', parts);
    }

    private static Dictionary<string, uint> BuildKeyTable()
    {
        var table = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            table[letter.ToString()] = letter;
        }

        for (var digit = '0'; digit <= '9'; digit++)
        {
            table[digit.ToString()] = digit;
        }

        for (var index = 1u; index <= 24; index++)
        {
            table[$"F{index}"] = 0x6F + index;
        }

        table["Space"] = 0x20;
        table["Enter"] = 0x0D;
        table["Tab"] = 0x09;
        table["Esc"] = 0x1B;
        table["Backspace"] = 0x08;
        table["Delete"] = 0x2E;
        table["Insert"] = 0x2D;
        table["Home"] = 0x24;
        table["End"] = 0x23;
        table["PageUp"] = 0x21;
        table["PageDown"] = 0x22;
        table["Left"] = 0x25;
        table["Up"] = 0x26;
        table["Right"] = 0x27;
        table["Down"] = 0x28;
        return table;
    }
}
