using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class FolderWindowTests
{
    internal static async Task Check(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window,
        SecretManager manager, string directory)
    {
        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        T Field<T>(string name) where T : Control => Active().GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetName(c) == name);
        async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        async Task Press(string text)
        {
            var button = Active().GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == text || Equals(b.Content, text));
            if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible) throw new Exception("Unavailable: " + text);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle();
        }
        async Task WaitFor(Func<bool> ready)
        {
            for (int i = 0; i < 200; i++) { await Task.Delay(50); if (ready()) return; }
            throw new Exception("Dialog stalled: " + Active().Title);
        }
        async Task Preview(string name)
        {
            if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") != "1") return;
            await Task.Delay(220);
            var visual = (Control)Active().Content;
            using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(visual.Bounds.Size, 1));
            bitmap.Render(visual);
            bitmap.Save(Path.Combine(AppContext.BaseDirectory, name + ".png"));
        }
        manager.Create("disposable test password");
        var source = FolderTests.KeePass(directory);
        window.ImportFilePicker = () => Task.FromResult(source);
        window.Width = 1100;
        window.RequestedThemeVariant = ThemeVariant.Light;
        await Press("Мои секреты");
        await Press("Импорт");
        var mode = Field<ComboBox>("Куда импортировать");
        if (mode.SelectedIndex != 0) throw new Exception("Changed default destination");
        mode.SelectedIndex = 2;
        Field<TextBox>("Название нового проекта").Text = "Infrastructure";
        await Idle();
        if (Active().GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "Заменить все секреты")).IsEnabled)
            throw new Exception("Targeted import permitted global replacement");
        await Preview("folder-import");
        await Press("Выбрать файл…");
        await WaitFor(() => Active().GetVisualDescendants().OfType<TextBox>()
            .Any(c => AutomationProperties.GetName(c) == "Пароль файла экспорта"));
        Field<TextBox>("Пароль файла экспорта").Text = FolderTests.Password;
        await Press("Просмотреть");
        await WaitFor(() => Active().Title == "Предпросмотр импорта");
        await Preview("folder-preview");
        if (manager.Projects.Length != 0 || !Active().GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Будет добавлено папок: 4.")) throw new Exception("Preview mismatch");
        await Press("Импортировать");
        await WaitFor(() => Active() == window && manager.CurrentProject?.Name == "Infrastructure");
        if (Field<ListBox>("Записи").ItemCount != 3) throw new Exception("Incorrect imported table");
        await Preview("folder-table");
        await Press("Дерево");
        var tree = Field<TreeView>("Дерево секретов");
        var project = (TreeViewItem)tree.Items[0];
        var work = project.Items.OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder);
        work.IsExpanded = true;
        await Idle();
        var child = work.Items.OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder { Name: "Build / Deploy" });
        child.IsExpanded = true;
        tree.SelectedItem = child;
        await Idle();
        await Preview("folder-tree");
        await Press("Новая вложенная папка");
        Field<TextBox>("Название папки").Text = "Test folder";
        await Press("Сохранить");
        var added = manager.Folders.Single(f => f.Name == "Test folder");
        if (added.ParentId != ((SecretFolder)child.Tag).Id) throw new Exception("Folder parent");
        if (Field<TreeView>("Дерево секретов").SelectedItem is not TreeViewItem { Tag: SecretFolder { Name: "Test folder" } })
            throw new Exception("New folder was not revealed");
        var menu = (MenuFlyout)Field<Button>("Добавить запись").Flyout;
        menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Логин и пароль")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Idle();
        if (!Field<ComboBox>("Папка").SelectedItem.ToString().EndsWith("Test folder")) throw new Exception("New entry lost its folder");
        await Press("Закрыть карточку");
        window.Width = 1500;
        window.RequestedThemeVariant = ThemeVariant.Dark;
        await Task.Delay(150);
        Field<TextBox>("Поиск записей").Text = "Deploy";
        await Idle();
        tree = Field<TreeView>("Дерево секретов");
        var match = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => i.Tag is SecretTitle { Name: "Deploy" });
        tree.SelectedItem = match;
        await Idle();
        if (Field<TextBox>("Название").Text != "Deploy") throw new Exception("Tree did not open entry");
        await Preview("folder-details");
        await Press("Изменить");
        var folder = Field<ComboBox>("Папка");
        if (!folder.SelectedItem.ToString().EndsWith("Build / Deploy")) throw new Exception("Missing original folder");
        folder.SelectedItem = folder.Items.Single(o => o.ToString().EndsWith("Test folder"));
        await Press("Сохранить запись");
        if (manager.Folders.Single(f => f.Id == added.Id).Entries.Length != 1) throw new Exception("Editor did not move entry");
        await Press("Таблица");
        if (Field<ListBox>("Записи").SelectedItem is not ListBoxItem { Tag: SecretTitle { Name: "Deploy" } })
            throw new Exception("View switch lost selection");
        await Press("Закрыть карточку");
        await Press("Импорт");
        Field<ComboBox>("Куда импортировать").SelectedIndex = 1;
        if (Field<ComboBox>("Проект назначения").SelectedItem is not StudioProject { Name: "Infrastructure" })
            throw new Exception("Current destination was not preselected");
        await Press("Отмена");
        await Press("Дерево");
        tree = Field<TreeView>("Дерево секретов");
        Field<TextBox>("Поиск записей").Text = "Test folder";
        await Idle();
        var branch = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder { Name: "Test folder" });
        tree.SelectedItem = branch;
        await Idle();
        await Press("Изменить папку");
        Field<TextBox>("Название папки").Text = "Renamed";
        await Press("Сохранить");
        await Press("Удалить папку");
        await Press("Удалить");
        if (manager.Folders.Any(f => f.Id == added.Id) || manager.AllTitles.Length != 3 ||
            manager.Folders.Single(f => f.Id == added.ParentId).Entries.Length != 1) throw new Exception("Delete lost the entry");
        Console.WriteLine("PASS: native import dialog, preview, tree, subfolder creation, search, folder assignment and table selection");
    }
}
