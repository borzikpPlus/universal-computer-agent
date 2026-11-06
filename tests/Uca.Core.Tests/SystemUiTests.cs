using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P3.T11: the taskbar allowlist, on the items build 26200 shows (names as a Russian Windows gives them).</summary>
public class SystemUiTests
{
    static SystemUi.Item I(string cls, string id, string name) => new(cls, id, name);

    static readonly SystemUi.Item[] Bar =
    [
        I("Windows.UI.Input.InputSite.WindowClass", "", ""),
        I("Taskbar.TaskbarFrameAutomationPeer", "TaskbarFrame", ""),
        I("ToggleButton", "StartButton", "Пуск"),
        I("Taskbar.TaskListButtonAutomationPeer", "Appid: TelegramMessengerLLP.TelegramDesktop!Telegram", "Приложение Telegram Desktop —1 запущенное окно закреплено"),
        I("Taskbar.TaskListButtonAutomationPeer", "Appid: com.tinyspeck.slackdesktop!Slack", "Приложение Slack закреплено"),
        I("SystemTray.NormalButton", "SystemTrayIcon", "Показать скрытые значки"),
        I("SystemTray.NormalButton", "NotifyItemIcon", "В последнем обновлении компонентов доступны новейшие функции"),
        I("Image", "", ""),
        I("SystemTray.NormalButton", "SystemTrayIcon", "Индикатор ввода в области уведомлений Русский\nРусская"),
        I("SystemTray.AccentButton", "SystemTrayIcon", "Сеть Home\nДоступ к Интернету"),
        I("SystemTray.OmniButtonCenter", "SystemTrayIcon", "Том Динамики: 100%"),
        I("SystemTray.OmniButton", "SystemTrayIcon", "Часы 13:04:38\n‎06.‎11.‎2026"),
        I("SystemTray.ShowDesktopButton", "SystemTrayIcon", "Показать рабочий стол Свернуть все окна"),
        I("TrayNotifyWnd", "", ""),
        I("MSTaskSwWClass", "", "Работающие приложения"),
    ];

    [Fact]
    public void AppButtonsAndTrayIconsOnly()
    {
        var text = SystemUi.Render(Bar, taskbars: 1);
        Assert.Contains("- Приложение Telegram Desktop —1 запущенное окно закреплено\n", text);
        Assert.Contains("- Приложение Slack закреплено\n", text);
        Assert.Contains("- Сеть Home Доступ к Интернету\n", text);
        Assert.Contains("- Часы 13:04:38 06.11.2026\n", text); // line breaks flattened, direction marks dropped
        Assert.Contains("- В последнем обновлении компонентов доступны новейшие функции\n", text);
        foreach (var no in new[] { "Пуск", "Показать скрытые значки", "Показать рабочий стол", "Работающие приложения" })
            Assert.DoesNotContain(no, text);
    }

    [Fact]
    public void AppsComeBeforeTheTrayAndNothingHasARef()
    {
        var text = SystemUi.Render(Bar, 1);
        Assert.True(text.IndexOf("apps:", StringComparison.Ordinal) < text.IndexOf("tray:", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"\be\d+\b", text);
        Assert.EndsWith("(icons behind the hidden-icons arrow are not read: that would open it)\n", text);
    }

    [Fact]
    public void ASecondTaskbarDoesNotRepeatTheApps()
    {
        var text = SystemUi.Render([.. Bar, .. Bar], taskbars: 2);
        Assert.StartsWith("system: taskbar (2 monitors), read-only\n", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "Telegram Desktop"));
    }

    [Fact]
    public void NoTaskbar()
    {
        var text = SystemUi.Render([], taskbars: 0);
        Assert.Contains("no taskbar found", text);
        Assert.DoesNotContain("apps:", text);
    }

    [Fact]
    public void EmptyNamesAndUnknownClassesAreDropped()
    {
        Assert.Null(SystemUi.Kind(I("SystemTray.NormalButton", "SomethingElse", "x")));
        Assert.Null(SystemUi.Kind(I("Button", "SystemTrayIcon", "x")));
        Assert.Equal("tray", SystemUi.Kind(I("SystemTray.AccentButton", "SystemTrayIcon", "Мощность 100%")));
        var text = SystemUi.Render([I("Taskbar.TaskListButtonAutomationPeer", "a", "")], 1);
        Assert.Contains("apps:\n(none)\n", text);
    }
}
