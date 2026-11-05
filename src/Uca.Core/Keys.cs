namespace Uca.Core;

public sealed record KeyChord(IReadOnlyList<string> Modifiers, string Key, int Repeat = 1)
{
    public bool Has(string mod) => Modifiers.Contains(mod);
    public override string ToString() =>
        string.Join("+", Modifiers.Append(Key)) + (Repeat > 1 ? $"*{Repeat}" : "");
}

/// <summary>"Ctrl+Shift+P", "Alt+F4", "Down*3 Enter", "Ctrl+Plus". Names are layout-independent.</summary>
public static class KeySyntax
{
    static readonly Dictionary<string, string> ModAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = "ctrl", ["control"] = "ctrl", ["ctl"] = "ctrl",
        ["shift"] = "shift",
        ["alt"] = "alt", ["option"] = "alt",
        ["win"] = "win", ["meta"] = "win", ["cmd"] = "win", ["super"] = "win", ["windows"] = "win",
    };

    static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["return"] = "enter", ["esc"] = "escape", ["del"] = "delete", ["ins"] = "insert",
        ["pgup"] = "pageup", ["pgdn"] = "pagedown", ["page_up"] = "pageup", ["page_down"] = "pagedown",
        ["bksp"] = "backspace", ["back"] = "backspace", ["arrowup"] = "up", ["arrowdown"] = "down",
        ["arrowleft"] = "left", ["arrowright"] = "right", ["spacebar"] = "space", [" "] = "space",
        ["+"] = "plus", ["menu"] = "apps", ["contextmenu"] = "apps", ["prtsc"] = "printscreen",
    };

    public static List<KeyChord> Parse(string keys)
    {
        if (string.IsNullOrWhiteSpace(keys)) throw new UcaException(ErrorCodes.BadArgs, "keys is empty");
        var result = new List<KeyChord>();
        foreach (var raw in keys.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw;
            int repeat = 1;
            int star = token.LastIndexOf('*');
            if (star > 0 && int.TryParse(token.AsSpan(star + 1), out var n) && n is > 0 and <= 50)
            {
                repeat = n;
                token = token[..star];
            }

            string[] parts;
            if (token.EndsWith("++", StringComparison.Ordinal)) parts = [.. token[..^2].Split('+'), "plus"];
            else if (token == "+") parts = ["plus"];
            else parts = token.Split('+');

            var mods = new List<string>();
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!ModAliases.TryGetValue(parts[i], out var m))
                    throw new UcaException(ErrorCodes.BadArgs, $"unknown modifier '{parts[i]}' in '{raw}'");
                if (!mods.Contains(m)) mods.Add(m);
            }
            var key = parts[^1];
            if (key.Length == 0) throw new UcaException(ErrorCodes.BadArgs, $"missing key in '{raw}'");
            if (ModAliases.TryGetValue(key, out var lone)) key = lone;
            else key = KeyAliases.TryGetValue(key, out var a) ? a : key.ToLowerInvariant();
            result.Add(new KeyChord(mods, key, repeat));
        }
        return result;
    }
}
