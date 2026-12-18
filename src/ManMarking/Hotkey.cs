using UnityEngine.InputSystem;

namespace ManMarking;

/// <summary>
/// The key that opens/closes the window, from [General] Hotkey (e.g. "Ctrl+M", "F7", "Ctrl+Shift+K").
/// Default Ctrl+M since 2026-12-17: F7 clashed with other FM mods (Heffem Academy, Stadium Facilities Manager).
/// Ctrl is the Control key on macOS too (Cmd+M is the system's minimize).
/// </summary>
internal static class Hotkey
{
    public const string Default = "Ctrl+M";
    static Key _key = Key.M;
    static bool _ctrl = true, _shift, _alt;
    public static string Label { get; private set; } = Default;

    /// <summary>Parses the setting; falls back to the default and returns an error text when it can't.</summary>
    public static string? Configure(string? text)
    {
        var parts = (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool ctrl = false, shift = false, alt = false;
        Key? key = null;
        foreach (var p in parts)
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": ctrl = true; continue;
                case "shift": shift = true; continue;
                case "alt": case "option": alt = true; continue;
            }
            var name = p.Length == 1 && char.IsDigit(p[0]) ? "Digit" + p : p;
            if (key != null || !Enum.TryParse<Key>(name, true, out var k) || k == Key.None) key = null;
            else key = k;
            if (key == null) break;
        }
        if (key == null)
        {
            Configure(Default);
            return $"Hotkey \"{text}\" not understood; using {Default}. Examples: Ctrl+M, F7, Ctrl+Shift+K.";
        }
        _key = key.Value; _ctrl = ctrl; _shift = shift; _alt = alt;
        Label = string.Join("+", new[] { ctrl ? "Ctrl" : null, alt ? "Alt" : null, shift ? "Shift" : null, Pretty(_key) }.Where(s => s != null));
        return null;
    }

    static string Pretty(Key k) => k.ToString().StartsWith("Digit") ? k.ToString()[5..] : k.ToString();

    /// <summary>True while the whole combination is held. Modifiers must match exactly, so Ctrl+M doesn't fire on M.</summary>
    public static bool IsDown(Keyboard kb)
    {
        var main = kb[_key];
        if (main == null || !main.isPressed) return false;
        return kb.ctrlKey.isPressed == _ctrl && kb.shiftKey.isPressed == _shift && kb.altKey.isPressed == _alt;
    }
}
