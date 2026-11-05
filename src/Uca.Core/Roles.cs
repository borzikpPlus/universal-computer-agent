namespace Uca.Core;

/// <summary>One short role vocabulary for UIA control types and ARIA roles.</summary>
public static class Roles
{
    public static readonly HashSet<string> Interactive =
    [
        "button", "check", "combo", "edit", "link", "item", "menuitem", "radio", "slider",
        "spinner", "tabitem", "treeitem", "row", "doc", "split", "headeritem", "cell",
    ];

    public static readonly HashSet<string> Containers =
    [
        "window", "pane", "group", "list", "tree", "tab", "menu", "menubar", "toolbar", "table",
        "grid", "status", "header", "custom", "appbar", "dialog", "zoom", "calendar",
    ];

    /// <summary>Noise that never helps Claude act.</summary>
    public static readonly HashSet<string> Skipped = ["separator", "thumb", "scrollbar", "titlebar"];

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["textbox"] = "edit", ["input"] = "edit", ["textfield"] = "edit", ["searchbox"] = "edit",
        ["checkbox"] = "check", ["combobox"] = "combo", ["dropdown"] = "combo",
        ["listitem"] = "item", ["option"] = "item", ["hyperlink"] = "link",
        ["document"] = "doc", ["dataitem"] = "row", ["radiobutton"] = "radio",
        ["splitbutton"] = "split", ["menu item"] = "menuitem", ["tabpanel"] = "pane",
        ["label"] = "text", ["statictext"] = "text", ["togglebutton"] = "button",
    };

    public static string Normalize(string role)
    {
        var r = role.Trim().ToLowerInvariant();
        return Aliases.TryGetValue(r, out var a) ? a : r;
    }
}
