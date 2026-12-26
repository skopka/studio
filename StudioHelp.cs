using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private Button HelpButton()
    {
        const string icon = "M12 1A11 11 0 1 0 12 23A11 11 0 1 0 12 1Z M12 3A9 9 0 1 1 12 21A9 9 0 1 1 12 3Z " +
            "M8 9A4 4 0 1 1 14 12.5Q13 13 13 14.5H11Q11 12 13 10.8A2 2 0 1 0 10 9Z M11 16H13V18H11Z";
        var help = SecretIcon(icon, Ui.Text("Справка"));
        help.Width = help.Height = 44;
        sidebarLanguage.Add(() =>
        {
            AutomationProperties.SetName(help, Ui.Text("Справка"));
            ToolTip.SetTip(help, ShortcutTip(Ui.Text("Справка"), "F1"));
        });
        help.Click += async (_, _) => await RunAction(ShowHelp);
        BindShortcut(help, Key.F1, () => RunAction(ShowHelp), KeyModifiers.None);
        return help;
    }

    private async Task ShowHelp()
    {
        var dialog = PinWindow(Ui.Text("Справка"));
        dialog.Width = 560;
        var list = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 16, 0) };
        void Group(string name)
        {
            var title = Label(Ui.Text(name), 17);
            title.FontWeight = FontWeight.SemiBold;
            title.Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 10, 0, 2);
            Paint(title, TextBlock.ForegroundProperty, "AccentInk");
            list.Children.Add(title);
        }
        void Shortcut(string keys, string action)
        {
            var label = Label(Ui.Text(action), 14);
            label.VerticalAlignment = VerticalAlignment.Center;
            var badge = new Border
            {
                Child = Label(keys, 13), Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center
            };
            Paint(badge, Border.BackgroundProperty, "Surface");
            Paint(badge, Border.BorderBrushProperty, "Line");
            list.Children.Add(Pair(label, badge, "*,Auto"));
        }

        bool mac = OperatingSystem.IsMacOS();
        Group("Мои секреты");
        Shortcut(ShortcutName(Key.C), "Копировать пароль, токен или API-ключ");
        Shortcut(ShortcutName(Key.C, true), "Копировать логин");
        Shortcut(ShortcutName(Key.U), "Копировать сервис / URL");
        Shortcut(ShortcutName(Key.E), "Изменить запись");
        Shortcut(ShortcutName(Key.D), "Добавить в избранное или убрать из него");
        var hint = Label(Ui.Text("Эти команды действуют на строку под указателем или на открытую карточку. При копировании выделенный текст имеет приоритет."), 13);
        hint.Classes.Add("secondary");
        list.Children.Add(hint);
        Shortcut(ShortcutName(Key.N), "Создать запись · выбор типа");
        Shortcut(ShortcutName(Key.S), "Сохранить запись");
        Shortcut(ShortcutName(Key.G), "Генератор паролей");
        Shortcut("Esc", "Закрыть карточку");

        Group("Навигация");
        Shortcut(ShortcutName(Key.F), "Перейти к поиску");
        Shortcut(mac ? "⌘[" : "Alt+←", "Назад по истории");
        Shortcut(mac ? "⌘]" : "Alt+→", "Вперёд по истории");
        Shortcut("F1", "Справка");

        Group("Безопасность");
        Shortcut(ShortcutName(Key.L), "Заблокировать секреты");
        Shortcut(ShortcutName(Key.L, true), "Полностью заблокировать");

        Group("Конфигурация");
        Shortcut(ShortcutName(Key.S), "Сохранить");
        Shortcut(ShortcutName(Key.S, true), "Сохранить как…");
        Shortcut(ShortcutName(Key.T, true), "Вернуть закрытую вкладку");
        Shortcut("Enter / Shift+Enter", "Поиск · следующее или предыдущее совпадение");
        Shortcut("Enter / Esc", "Правка поля · применить или отменить");
        Shortcut("Tab / Shift+Tab", "В группе · следующее или предыдущее поле");

        var docs = new HyperlinkButton
        {
            Content = Ui.Text("Онлайн-руководство"),
            NavigateUri = new Uri(Ui.English ? "https://studio.skopka.ru/en/docs/" : "https://studio.skopka.ru/docs/"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Paint(docs, HyperlinkButton.ForegroundProperty, "AccentInk");
        var close = new Button { Content = Ui.Text("Закрыть"), IsCancel = true, IsDefault = true, MinWidth = 100,
            HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(close, ShortcutTip(close.Content, "Esc"));
        close.Click += (_, _) => dialog.Close(true);
        var heading = Label(Ui.Text("Горячие клавиши"), 23);
        heading.FontWeight = FontWeight.SemiBold;
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children =
        {
            heading,
            new ScrollViewer { Content = list, MaxHeight = Math.Clamp(Bounds.Height - 200, 300, 620) },
            Pair(docs, close, "*,Auto")
        }};
        pinDialog = dialog;
        try { await dialog.ShowDialog<bool>(this); }
        finally { pinDialog = null; SetStatus(""); }
    }
}
