namespace Uca.Core;

/// <summary>The UI framework behind a window, as far as UI Automation cost and signals are concerned.</summary>
public enum AppClass : byte
{
    Win32,
    Chromium,
    /// <summary>Chromium embedded in an app (Electron, CEF): Chromium's provider, not a browser.</summary>
    Electron,
    Firefox,
    /// <summary>Answers UI Automation on its UI thread and raises no element WinEvents (C6): poll-only, and each poll is felt.</summary>
    Qt,
    /// <summary>UWP / WinUI: no element WinEvents either (C6).</summary>
    Xaml,
    Wpf,
    WinForms,
    Java,
    Console,
}

/// <summary>Fingerprints a window by its class name and, where the class is shared (Chromium), its process name.</summary>
public static class AppClasses
{
    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "opera", "opera_gx", "browser", "chromium", "arc", "thorium",
    };

    /// <param name="process">Process name without ".exe"; null when unknown (a Chromium class is then taken for a browser).</param>
    public static AppClass Classify(string? process, string? windowClass)
    {
        var c = windowClass ?? "";
        if (c.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
        {
            var p = process?.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
            return p is null || Browsers.Contains(p) ? AppClass.Chromium : AppClass.Electron;
        }
        if (c == "MozillaWindowClass" || c == "MozillaDialogClass") return AppClass.Firefox;
        // Qt5QWindowIcon, Qt51517QWindowIcon (Telegram), Qt662QWindowIcon, Qt5QWindowToolSaveBits...
        if (c.StartsWith("Qt", StringComparison.Ordinal)) return AppClass.Qt;
        if (c is "ApplicationFrameWindow" or "Windows.UI.Core.CoreWindow" or "WinUIDesktopWin32WindowClass"
            or "XamlExplorerHostIslandWindow" || c.StartsWith("Microsoft.UI.", StringComparison.Ordinal)) return AppClass.Xaml;
        if (c.StartsWith("HwndWrapper[", StringComparison.Ordinal)) return AppClass.Wpf;
        if (c.StartsWith("WindowsForms10.", StringComparison.Ordinal)) return AppClass.WinForms;
        if (c.StartsWith("SunAwt", StringComparison.Ordinal)) return AppClass.Java;
        if (c is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS" or "PseudoConsoleWindow") return AppClass.Console;
        return AppClass.Win32;
    }

    /// <summary>Raises element-level WinEvents (C6): waits can wake on them instead of polling.</summary>
    public static bool HasElementSignals(AppClass c) => c is AppClass.Chromium or AppClass.Electron or AppClass.Firefox;

    /// <summary>The settings-file key of a class ("qt", "chromium"...).</summary>
    public static string Key(AppClass c) => c.ToString().ToLowerInvariant();
}
