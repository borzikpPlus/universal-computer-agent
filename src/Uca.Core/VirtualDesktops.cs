namespace Uca.Core;

/// <summary>Where a top-level window lives relative to the user's virtual desktop.</summary>
public enum DesktopPlace
{
    /// <summary>Not cloaked: on the user's desktop (or the cloak state could not be read, as before).</summary>
    Current,
    /// <summary>Cloaked for a reason other than another desktop (suspended UWP frame, app-hidden): not listed.</summary>
    Hidden,
    /// <summary>On another virtual desktop: listed and read, never acted on.</summary>
    Other,
}

/// <summary>
/// Virtual desktops (C11). Acting on a window there (even focus or typing) switches the user's desktop, so such
/// windows are only read. The desktop manager API is unreliable (does not track many windows: 0x8002802B) and desktop
/// numbering is undocumented: DWM's shell cloak is the main signal, the manager and the registry only refine it.
/// </summary>
public static class VirtualDesktops
{
    public const int CloakedApp = 1, CloakedShell = 2, CloakedInherited = 4;

    /// <summary>The desktop list Explorer keeps in VirtualDesktopIDs: 16-byte GUIDs back to back, in display order.</summary>
    public static Guid[] ParseIds(byte[]? blob)
    {
        if (blob is null) return [];
        var ids = new Guid[blob.Length / 16];
        for (int i = 0; i < ids.Length; i++) ids[i] = new Guid(blob.AsSpan(i * 16, 16));
        return ids;
    }

    public static Guid ParseId(byte[]? blob) => blob is { Length: >= 16 } ? new Guid(blob.AsSpan(0, 16)) : Guid.Empty;

    /// <param name="cloaked">DWMWA_CLOAKED, null when it could not be read.</param>
    /// <param name="desktops">All desktops in order (VirtualDesktopIDs); fewer than two means nothing is elsewhere.</param>
    /// <param name="current">CurrentVirtualDesktop, Guid.Empty when unknown.</param>
    /// <param name="onCurrent">IVirtualDesktopManager.IsWindowOnCurrentVirtualDesktop, null on error.</param>
    /// <param name="windowDesktop">IVirtualDesktopManager.GetWindowDesktopId, null on error, Guid.Empty when the manager
    /// does not track the window (TYPE_E_ELEMENTNOTFOUND: hidden shell surfaces, suspended UWP frames).</param>
    /// <returns>The place and the 1-based desktop number (0 = unknown).</returns>
    public static (DesktopPlace Place, int Desk) Classify(int? cloaked, IReadOnlyList<Guid> desktops, Guid current,
        bool? onCurrent, Guid? windowDesktop)
    {
        if (cloaked is null or 0) return (DesktopPlace.Current, 0);
        // Only the shell's cloak alone means "another desktop"; app or inherited cloaks hide the window for other reasons.
        if (cloaked != CloakedShell) return (DesktopPlace.Hidden, 0);
        // A single desktop: every cloaked window stays dropped, exactly as before desktops were known.
        if (desktops.Count < 2) return (DesktopPlace.Hidden, 0);
        if (onCurrent == true) return (DesktopPlace.Hidden, 0);
        if (windowDesktop == Guid.Empty) return (DesktopPlace.Hidden, 0); // on no desktop / not tracked
        // The live manager outranks the registry (cached, and written late after a switch): its "not here" stands.
        if (onCurrent is null && windowDesktop is { } id && current != Guid.Empty && id == current) return (DesktopPlace.Hidden, 0);
        for (int i = 0; i < desktops.Count; i++)
            if (desktops[i] == windowDesktop) return (DesktopPlace.Other, i + 1);
        return (DesktopPlace.Other, 0); // the manager failed or named a desktop not in the list: elsewhere, number unknown
    }

    public static string Label(int desk) => desk > 0 ? " desk" + desk : " other desktop";

    /// <summary>What a read of such a window can and cannot be trusted for.</summary>
    public static string ReadNote(string className) =>
        className.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)
            ? "(other desktop: read-only; Chromium content may be stale)\n"
            : className is "ApplicationFrameWindow" or "Windows.UI.Core.CoreWindow"
                ? "(other desktop: read-only; the app may be suspended)\n"
                : "(other desktop: read-only)\n";

    /// <summary>Every act, focus and typing included, would switch the user's desktop: refused.</summary>
    public static void RefuseAct(WindowInfo? w)
    {
        if (w is not null && w.Has(WindowFlags.OtherDesktop))
            throw new UcaException(ErrorCodes.OtherDesktop,
                $"{w.Id} is on {(w.Desktop > 0 ? "desk" + w.Desktop : "another virtual desktop")}; acting there would switch the user's desktop. Read it with observe, or ask the user to bring it here");
    }
}
