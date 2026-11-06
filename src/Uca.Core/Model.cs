namespace Uca.Core;

public readonly record struct Rect(int X, int Y, int W, int H)
{
    public int Right => X + W;
    public int Bottom => Y + H;
    public bool IsEmpty => W <= 0 || H <= 0;
    public bool Contains(Rect o) => o.X >= X && o.Y >= Y && o.Right <= Right && o.Bottom <= Bottom;
    public (int X, int Y) Center => (X + W / 2, Y + H / 2);

    public Rect Intersect(Rect o)
    {
        int x = Math.Max(X, o.X), y = Math.Max(Y, o.Y);
        int r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r > x && b > y ? new Rect(x, y, r - x, b - y) : default;
    }

    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;

    public override string ToString() => $"[{X},{Y} {W}x{H}]";
}

[Flags]
public enum ElementFlags
{
    None = 0,
    Disabled = 1 << 0,
    Focused = 1 << 1,
    Offscreen = 1 << 2,
    Selected = 1 << 3,
    On = 1 << 4,
    Off = 1 << 5,
    Mixed = 1 << 6,
    Expanded = 1 << 7,
    Collapsed = 1 << 8,
    Password = 1 << 9,
    ReadOnly = 1 << 10,
    CanInvoke = 1 << 11,
    CanValue = 1 << 12,
    CanToggle = 1 << 13,
    CanExpand = 1 << 14,
    CanSelect = 1 << 15,
    CanScroll = 1 << 16,
    Focusable = 1 << 17,
}

/// <summary>Where an element came from. OCR elements are pixels read as text: lower trust, no patterns behind them.</summary>
public enum ElementSource { Uia, Dom, Ocr }

/// <summary>One UI element (UIA, DOM or OCR) in a snapshot tree. Ids are stable for the element's lifetime.</summary>
public sealed class ElementNode
{
    public int Id;
    public string Role = "";
    public string Name = "";
    public string? Value;
    public string? AutomationId;
    public string? ClassName;
    public Rect Bounds;
    public ElementFlags Flags;
    public ElementSource Src;
    /// <summary>Confidence in Name/Bounds, 0..1: 1 for accessibility sources, the recognizer's estimate for OCR.</summary>
    public float Conf = 1f;
    public ElementNode? Parent;
    public List<ElementNode> Children = [];

    public bool Has(ElementFlags f) => (Flags & f) != 0;

    public IEnumerable<ElementNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }
}

[Flags]
public enum WindowFlags
{
    None = 0,
    Foreground = 1 << 0,
    Minimized = 1 << 1,
    Maximized = 1 << 2,
    Hung = 1 << 3,
    Disabled = 1 << 4,
    Elevated = 1 << 5,
    Topmost = 1 << 6,
    OtherDesktop = 1 << 7,
    /// <summary>Hidden to the tray (SW_HIDE): keeps its wN, read-only, never shown by UCA.</summary>
    Hidden = 1 << 8,
}

/// <param name="Monitor">Its display's number (m2); 0 with a single monitor, so that output stays unchanged.</param>
public sealed record WindowInfo(
    string Id, long Handle, int Pid, string App, string Title, string ClassName,
    string Kind, Rect Bounds, string? OwnerId, WindowFlags Flags, int Monitor = 0)
{
    public bool Has(WindowFlags f) => (Flags & f) != 0;
    /// <summary>With OtherDesktop: the 1-based virtual desktop number, 0 when unknown.</summary>
    public int Desktop { get; init; }
}
