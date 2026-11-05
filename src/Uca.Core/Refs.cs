using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// Short handles Claude passes back: w9 (window), w9.e3 (UIA element), t3 / t3.e12 (tab / DOM element),
/// c7 (capture), c7.o5 (OCR line on capture 7), c7.m12 (visual mark).
/// </summary>
public readonly partial record struct Ref(char Scope, int ScopeId, char Item, int ItemId)
{
    public bool HasItem => Item != '\0';
    public string ScopeRef => $"{Scope}{ScopeId}";

    public override string ToString() => HasItem ? $"{Scope}{ScopeId}.{Item}{ItemId}" : $"{Scope}{ScopeId}";

    public static bool TryParse(string? s, out Ref r)
    {
        r = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var m = Pattern().Match(s.Trim());
        if (!m.Success || !int.TryParse(m.Groups[2].ValueSpan, out var scopeId)) return false;
        int itemId = 0;
        if (m.Groups[4].Success && !int.TryParse(m.Groups[4].ValueSpan, out itemId)) return false;
        r = new Ref(m.Groups[1].Value[0], scopeId, m.Groups[3].Success ? m.Groups[3].Value[0] : '\0', itemId);
        return true;
    }

    public static Ref Parse(string s) =>
        TryParse(s, out var r) ? r : throw new UcaException(ErrorCodes.BadArgs, $"bad ref '{s}' (expected w9, w9.e3, c7, c7.o5…)");

    [GeneratedRegex(@"^([wtc])([0-9]+)(?:\.([eom])([0-9]+))?$")]
    private static partial Regex Pattern();
}
