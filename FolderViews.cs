using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private sealed record FolderChoice(Guid Id, string Name)
    {
        public override string ToString() => Name;
    }

    private static FolderChoice[] FolderChoices(FolderIndex index, Guid projectId, Guid? exclude = null) =>
        index.Folders.Where(f => f.ProjectId == projectId &&
                (exclude == null || !index.AncestorsAndSelf(f.Id).Any(a => a.Id == exclude)))
            .Select(f => new FolderChoice(f.Id, index.Path(f.Id)))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Prepend(new FolderChoice(Guid.Empty, Ui.Text("Корень проекта"))).ToArray();

    private async Task ManageFolder(SecretFolder? existing, Guid? parentId, Guid? preferredProject)
    {
        var dialog = PinWindow(Ui.Text(existing == null ? "Новая папка" : "Изменить папку"));
        var projects = manager.Projects;
        if (projects.Length == 0) { SetStatus(Ui.Text("Сначала создайте проект.")); return; }
        var project = ProjectChoice(projects, projects.FirstOrDefault(p => p.Id == (existing?.ProjectId ?? preferredProject))?.Name ?? "");
        project.IsEnabled = existing == null;
        SecretFolder? saved = null;
        var index = new FolderIndex(manager.Folders);
        var parent = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        void UpdateParents()
        {
            var id = ((StudioProject)project.SelectedItem!).Id;
            var choices = FolderChoices(index, id, existing?.Id);
            parent.ItemsSource = choices;
            parent.SelectedItem = choices.FirstOrDefault(f => f.Id == (existing?.ParentId ?? parentId)) ?? choices[0];
        }
        UpdateParents();
        project.SelectionChanged += (_, _) => { parentId = null; UpdateParents(); };
        var name = new TextBox { Text = existing?.Name ?? "", Watermark = Ui.Text("Название папки") };
        var error = ErrorLabel("", 14); error.IsVisible = false;
        var save = new Button { Content = Ui.Text("Сохранить"), IsDefault = true }; save.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        save.Click += (_, _) =>
        {
            if (pendingSystemLock || !manager.IsOpen) return;
            try
            {
                var chosenParent = (parent.SelectedItem as FolderChoice)?.Id ?? Guid.Empty;
                saved = manager.SaveFolder(((StudioProject)project.SelectedItem!).Id,
                    chosenParent == Guid.Empty ? null : chosenParent, name.Text ?? "", existing?.Id);
                dialog.Close(true);
            }
            catch (Exception ex) { error.Text = ex.Message; error.IsVisible = true; }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = {
            Labeled(Ui.Text("Проект"), project), Labeled(Ui.Text("Родительская папка"), parent),
            Labeled(Ui.Text("Название папки"), name), error, Row(save, cancel) } };
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        pinDialog = dialog;
        try
        {
            if (!await dialog.ShowDialog<bool>(this) || !manager.IsOpen || pendingSystemLock || saved == null) return;
            if (manager.CurrentProject is { } active && active.Id != saved.ProjectId)
                manager.SelectProject(saved.ProjectId);
            secretTreeView = true;
            revealSecretFolder = saved.Id;
            RefreshSecretList();
        }
        finally { pinDialog = null; }
    }

    private async Task RemoveFolder(SecretFolder folder)
    {
        var dialog = PinWindow(Ui.Text("Удалить папку"));
        var remove = new Button { Content = Ui.Text("Удалить") }; remove.Classes.Add("danger");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, IsDefault = true };
        remove.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = {
            Label(folder.Name, 18),
            Label(Ui.Text("Удалить папку и вложенные папки? Записи останутся в родительской папке или в корне проекта.")), Row(remove, cancel) } };
        pinDialog = dialog;
        try
        {
            if (await dialog.ShowDialog<bool>(this) && manager.IsOpen && !pendingSystemLock)
            { manager.DeleteFolder(folder.Id); RefreshSecretList(); }
        }
        finally { pinDialog = null; }
    }
    private async Task PlaceEntry(SecretTitle entry, Action<SecretTitle> moved)
    {
        var projects = manager.Projects.Where(p => p.Entries.Contains(entry.Id)).ToArray();
        if (projects.Length == 0) return;
        var index = new FolderIndex(manager.Folders);
        var dialog = PinWindow(Ui.Text("Размещение записи"));
        var project = ProjectChoice(projects, manager.CurrentProject?.Name ?? entry.Project);
        var folder = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        void Update()
        {
            var id = ((StudioProject)project.SelectedItem!).Id;
            var choices = FolderChoices(index, id);
            folder.ItemsSource = choices;
            folder.SelectedItem = choices.FirstOrDefault(f => f.Id == index.FolderFor(id, entry.Id)) ?? choices[0];
        }
        Update(); project.SelectionChanged += (_, _) => Update();
        var save = new Button { Content = Ui.Text("Сохранить"), IsDefault = true }; save.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        var error = ErrorLabel("", 14); error.IsVisible = false;
        save.Click += (_, _) =>
        {
            if (pendingSystemLock || !manager.IsOpen) return;
            try
            {
                var id = ((FolderChoice)folder.SelectedItem!).Id;
                manager.MoveToFolder(entry.Id, ((StudioProject)project.SelectedItem!).Id, id == Guid.Empty ? null : id);
                dialog.Close(true);
            }
            catch (Exception ex) { error.Text = ex.Message; error.IsVisible = true; }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = {
            Labeled(Ui.Text("Проект"), project), Labeled(Ui.Text("Папка"), folder), error, Row(save, cancel) } };
        dialog.Opened += (_, _) => project.Focus();
        pinDialog = dialog;
        try { if (await dialog.ShowDialog<bool>(this) && manager.IsOpen && !pendingSystemLock) moved(entry); }
        finally { pinDialog = null; }
    }

}
