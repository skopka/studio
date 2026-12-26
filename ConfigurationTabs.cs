using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private readonly StackPanel mainNavigation = new() { Spacing = 6 }, editorCommands = new() { Spacing = 7 };
    private readonly Button editorToggle = new() { HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly StackPanel editorIcons = new() { Spacing = 5 };
    private readonly Decorator editorHost = new();
    private readonly ScrollViewer drawerScroll = new();
    private readonly Border editorDrawer = new() { Width = 248, Padding = new Thickness(14),
        CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(6, 44, 0, 8),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
    private bool showEditorMenu, editorDropdownOpen;
    private System.Action? relayoutMenu;

    private void RefreshEditorMenu()
    {
        editorToggle.IsVisible = section == sopsNav;
        CloseEditorDrawer();
        mainNavigation.IsVisible = !editorToggle.IsVisible || !showEditorMenu;
        var label = Ui.Text(showEditorMenu ? "Основное меню" : "Меню редактора");
        var caption = Label(label, 14);
        caption.VerticalAlignment = VerticalAlignment.Center;
        editorToggle.Content = Row(Glyph(showEditorMenu ? "M3 5H21V7H3Z M3 11H21V13H3Z M3 17H21V19H3Z" : JsonIcon), caption);
        ToolTip.SetTip(editorToggle, label);
        AutomationProperties.SetName(editorToggle, label);
        relayoutMenu?.Invoke();
    }

    private void AttachEditorDrawer(Grid shell, Control workspace)
    {
        Paint(editorDrawer, Border.BackgroundProperty, "Surface");
        Paint(editorDrawer, Border.BorderBrushProperty, "Line");
        editorDrawer.Child = drawerScroll;
        var overlay = new Grid { Children = { editorDrawer }, ZIndex = 2 };
        Grid.SetColumn(overlay, 1);
        shell.Children.Add(overlay);
        workspace.AddHandler(PointerPressedEvent, (_, _) => CloseEditorDrawer(), RoutingStrategies.Tunnel, true);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || !editorDrawer.IsVisible || editorDropdownOpen) return;
            CloseEditorDrawer();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        editorCommands.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsEnabledProperty) editorIcons.IsEnabled = editorCommands.IsEnabled;
        };
    }

    private void LayoutEditorCommands()
    {
        if (editorToggle.Content is StackPanel row) row.Children[1].IsVisible = !sidebarCompact;
        editorIcons.IsVisible = sidebarCompact && !mainNavigation.IsVisible;
        editorCommands.Classes.Set("inlineEditor", !sidebarCompact);
        editorHost.IsVisible = !sidebarCompact && !mainNavigation.IsVisible;
        if (!sidebarCompact && editorHost.Child == null)
        {
            CloseEditorDrawer();
            drawerScroll.Content = null;
            editorHost.Child = editorCommands;
        }
        else if (sidebarCompact && drawerScroll.Content == null)
        {
            editorHost.Child = null;
            drawerScroll.Content = editorCommands;
        }
    }

    private void CloseEditorDrawer()
    {
        editorDrawer.IsVisible = false;
        foreach (var group in editorCommands.Children) group.IsVisible = true;
        foreach (var icon in editorIcons.Children) icon.Classes.Remove("activeGroup");
    }

    private System.Action EditorGroup(string name, string geometry, params Control[] children)
    {
        var label = Label(Ui.Text(name), 13);
        label.Classes.Add("secondary");
        var divider = new Border { Height = 1, Margin = new Thickness(0, 3) };
        divider.Classes.Add("editorDivider");
        var group = new StackPanel { Spacing = 7, Children = { divider } };
        if (name != "Поиск" && name != "Режим просмотра") group.Children.Add(label);
        group.Children.AddRange(children);
        editorCommands.Children.Add(group);
        var button = SecretIcon(geometry, Ui.Text(name));
        if (name == "Поиск") ToolTip.SetTip(button, ShortcutTip(Ui.Text(name), Key.F));
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.Width = 44;
        button.Height = 38;
        void OpenGroup()
        {
            CloseEditorDrawer();
            foreach (var other in editorCommands.Children) other.IsVisible = other == group;
            button.Classes.Add("activeGroup");
            drawerScroll.Offset = default;
            var top = button.TranslatePoint(default, this)?.Y ?? 44;
            editorDrawer.Margin = new Thickness(6, Math.Clamp(top - 12, 44, Math.Max(44, Bounds.Height - 330)), 0, 8);
            editorDrawer.IsVisible = true;
        }
        button.Click += (_, _) =>
        {
            if (editorDrawer.IsVisible && group.IsVisible) CloseEditorDrawer();
            else OpenGroup();
        };
        editorIcons.Children.Add(button);
        return OpenGroup;
    }

    private const int TabLimit = 10, UndoLimit = 5;
    private sealed class ConfigurationTab
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public bool Protected, Persisted, Restored, Rename, ReloadAfterUnlock;
        public string? Node, Edit;
        public int EditCaret;
        public NodeType? EditType;
        public string Text = "", Query = "", Baseline = "";
        public string? Syntax, File;
        public byte[] Fingerprint = [];
        public string? RecoveryOriginal;
        public bool ReplacingSecret;
        public bool ByPath, Tree, Sops, RulesChanged, Placeholder, FirstOpen, RequestUnlock;
        public int Caret;
        public byte[]? FormattedCiphertext;
        public Guid KeyId;
        public HashSet<string> OpenPaths = [];
        public bool Dirty => Restored || Text != Baseline || RulesChanged;
        public bool Empty => !Protected && File == null && !Dirty && Text.Length == 0;
        public int UntitledNumber;
    }

    private sealed record TabSession(string[] Files, string? Active, DraftSlot[]? Drafts = null);
    private sealed class WorkspaceTabs(Guid? project)
    {
        public readonly List<ConfigurationTab> Open = [], Closed = [];
        public ConfigurationTab? Active;
        public void AssignUntitledNumbers()
        {
            // Keep existing captions stable across tab moves and workspace switches.
            foreach (var tab in Open)
                if (tab.File != null) tab.UntitledNumber = 0;
            foreach (var tab in Open)
                if (tab.File == null && !tab.Protected && tab.UntitledNumber == 0)
                    tab.UntitledNumber = Enumerable.Range(1, TabLimit)
                        .First(number => Open.All(other => other.UntitledNumber != number));
        }

        public string FileName => project == null ? "configuration-tabs.json" : $"configuration-tabs-{project:N}.json";
    }

    private readonly Dictionary<Guid, WorkspaceTabs> projectTabs = [];
    private readonly WorkspaceTabs allTabs = new(null);
    private WorkspaceTabs workspaceTabs;
    private List<ConfigurationTab> configurationTabs => workspaceTabs.Open;
    private List<ConfigurationTab> closedTabs => workspaceTabs.Closed;
    private ConfigurationTab? activeTab { get => workspaceTabs.Active; set => workspaceTabs.Active = value; }
    private IEnumerable<WorkspaceTabs> AllTabSets => projectTabs.Values.Prepend(allTabs);

    private static readonly StringComparer FileComparison = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private async Task ReadConfigurationFile(ConfigurationTab tab, string file)
    {
        if (new FileInfo(file).Length > 8_000_000) throw new InvalidDataException(Ui.Text("Превышен лимит дерева"));
        var bytes = await File.ReadAllBytesAsync(file);
        var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        if (text.Length > 2_000_000) throw new InvalidDataException(Ui.Text("Превышен лимит дерева"));
        tab.FirstOpen = true;
        var attachment = manager.Attachment(file);
        var enabled = attachment?.Sops == true;
        // Older project catalogs didn't record the switch. Only infer it when the flag is absent.
        if (attachment is { Sops: null } && text.Contains("sops", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var syntax = attachment.Syntax ?? Configuration.FileFormat(file);
                enabled = await Task.Run(() => new Configuration(text, syntax: syntax).Sealed);
            }
            catch (JsonIssue) { } // The editor will show the parse error.
        }
        tab.RequestUnlock = tab.Sops = enabled;
        tab.File = file;
        tab.Fingerprint = SHA256.HashData(bytes);
        tab.RecoveryOriginal = null;
        tab.ReplacingSecret = false;
        tab.FormattedCiphertext = null;
        tab.Text = tab.Baseline = text;
    }

    private async Task<ConfigurationTab> EnsureTabs()
    {
        if (manager.CurrentProject?.Id is Guid id)
        {
            if (!projectTabs.TryGetValue(id, out var tabs)) projectTabs[id] = tabs = new WorkspaceTabs(id);
            workspaceTabs = tabs;
        }
        else workspaceTabs = allTabs;
        if (activeTab != null) return activeTab;
        var path = Path.Combine(preferences, workspaceTabs.FileName);
        try
        {
            if (File.Exists(path))
            {
                var state = JsonSerializer.Deserialize<TabSession>(File.ReadAllBytes(path));
                foreach (var file in (restoreTabs ? state?.Files ?? [] : []).Where(f => !string.IsNullOrEmpty(f) && Path.IsPathFullyQualified(f)).Distinct(FileComparison).Take(TabLimit))
                {
                    if (!File.Exists(file)) continue;
                    var tab = new ConfigurationTab();
                    try { await ReadConfigurationFile(tab, file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { continue; }
                    configurationTabs.Add(tab);
                    if (FileComparison.Equals(file, state!.Active)) activeTab = tab;
                }
                foreach (var slot in (state?.Drafts ?? []).OrderBy(d => d.Index).Take(TabLimit))
                {
                    if (configurationTabs.Count >= TabLimit || slot.Id == Guid.Empty || configurationTabs.Any(t => t.Id == slot.Id)) continue;
                    var tab = new ConfigurationTab { Id = slot.Id, Protected = true, Persisted = true };
                    configurationTabs.Insert(Math.Clamp(slot.Index, 0, configurationTabs.Count), tab);
                    if (slot.Active) activeTab = tab;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        if (configurationTabs.Count == 0) configurationTabs.Add(new());
        return activeTab ??= configurationTabs[0];
    }

    private void ForgetConfigurationKey(Guid key, string[] affected, string[] removed)
    {
        foreach (var tab in AllTabSets.SelectMany(set => set.Open.Concat(set.Closed)))
        {
            if (tab.KeyId == key) tab.KeyId = Guid.Empty;
            if (tab.File == null || !affected.Contains(tab.File, FileComparison)) continue;
            tab.Sops = tab.RequestUnlock = tab.RulesChanged = false;
            tab.OpenPaths.Clear();
            if (!removed.Contains(tab.File, FileComparison)) continue;
            tab.File = null;
            tab.Fingerprint = [];
            tab.Baseline = "";
        }
        if (removed.Length > 0)
            foreach (var set in AllTabSets.Where(s => s.Open.Count > 0)) RememberTabs(set);
    }

    private void RememberTabs() => RememberTabs(workspaceTabs);

    private void RememberTabs(WorkspaceTabs set, bool strict = false)
    {
        // Never serialize the editor buffers, keys, or the reopen stack.
        var slots = set.Open.Where(t => t.Persisted).Select(t => new DraftSlot(t.Id, set.Open.IndexOf(t), t == set.Active)).ToArray();
        var session = new TabSession(set.Open.Where(t => !t.Persisted).Select(t => t.File).OfType<string>().ToArray(),
            set.Active?.Persisted == true ? null : set.Active?.File, slots);
        try
        {
            Directory.CreateDirectory(preferences);
            AtomicFile.Write(Path.Combine(preferences, set.FileName), JsonSerializer.SerializeToUtf8Bytes(session));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { if (strict) throw; SetStatus(Ui.Text("Не удалось сохранить список вкладок."), error: true); }
    }

    private Task ActivateTab(ConfigurationTab tab)
    {
        activeTab = tab;
        return ConfigurationTool();
    }

    private Task AddTab(bool reopen)
    {
        if (configurationTabs.Count >= TabLimit || reopen && closedTabs.Count == 0) return Task.CompletedTask;
        var next = reopen ? closedTabs[^1] : new ConfigurationTab();
        if (reopen)
        {
            closedTabs.RemoveAt(closedTabs.Count - 1);
            if (next.File != null && configurationTabs.FirstOrDefault(t => FileComparison.Equals(t.File, next.File)) is { } existing)
            {
                existing.RequestUnlock = existing.Sops && manager.Attachment(next.File) != null;
                return ActivateTab(existing);
            }
            next.RequestUnlock = next.Sops && next.File != null && manager.Attachment(next.File) != null;
            if (configurationTabs.Count == 1 && activeTab is { Placeholder: true, Empty: true }) configurationTabs.Remove(activeTab);
        }
        configurationTabs.Add(next);
        return ActivateTab(next);
    }

    private async Task CloseTab(ConfigurationTab tab)
    {
        var index = configurationTabs.IndexOf(tab);
        if (tab.Protected && !manager.IsOpen) { await ActivateTab(tab); return; }
        if (index < 0 || (tab.Dirty || tab.Persisted) && !await ConfirmDiscard() || pendingSystemLock) return;
        RemoveDraft(tab);
        configurationTabs.RemoveAt(index);
        tab.KeyId = Guid.Empty;
        tab.UntitledNumber = 0;
        closedTabs.Add(tab);
        if (closedTabs.Count > UndoLimit) closedTabs.RemoveAt(0);
        if (configurationTabs.Count == 0) configurationTabs.Add(new() { Placeholder = true });
        await ActivateTab(activeTab == tab ? configurationTabs[Math.Min(index, configurationTabs.Count - 1)] : activeTab!);
    }

    private void WatchConfigurationTabs()
    {
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            var shortcut = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (section != sopsNav || returnToCard != null || busy || pendingSystemLock || pinDialog != null) return;
            var shifted = shortcut | KeyModifiers.Shift;
            if (e.Key == Key.S && (e.KeyModifiers == shortcut || e.KeyModifiers == shifted) && saveConfiguration != null)
            {
                e.Handled = true;
                await saveConfiguration(e.KeyModifiers == shifted);
                return;
            }
            if (e.Key != Key.T || e.KeyModifiers != shifted) return;
            e.Handled = true;
            if (closedTabs.Count > 0 && configurationTabs.Count < TabLimit)
                await RunNavigation(() => AddTab(true));
        }, RoutingStrategies.Tunnel, true);
    }

    private void EnableTabDrag(StackPanel strip, ScrollViewer scroll)
    {
        Border? dragged = null, marker = null;
        double start = 0;
        int target = 0;
        void Reset()
        {
            if (marker != null) marker.BorderThickness = new Thickness(0, 0, 0, 2);
            if (dragged != null) dragged.Opacity = 1;
            marker = dragged = null;
        }
        strip.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(strip).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
            start = e.GetPosition(strip).X;
            dragged = strip.Children.OfType<Border>().FirstOrDefault(item =>
                item.Bounds.Contains(e.GetPosition(strip)) && start < item.Bounds.Right - 34);
        }, RoutingStrategies.Tunnel);
        strip.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (dragged == null || !e.GetCurrentPoint(strip).Properties.IsLeftButtonPressed) return;
            if (e.Pointer.Captured != strip)
            {
                if (Math.Abs(e.GetPosition(strip).X - start) < 5) return;
                e.Pointer.Capture(strip);
                dragged.Opacity = 0.55;
            }
            var x = e.GetPosition(scroll).X;
            if (x < 20 || x > scroll.Bounds.Width - 20)
                scroll.Offset = new Vector(scroll.Offset.X + (x < 20 ? -20 : 20), 0);
            var position = e.GetPosition(strip).X;
            target = strip.Children.Count(child => position >= child.Bounds.Center.X);
            if (marker != null) marker.BorderThickness = new Thickness(0, 0, 0, 2);
            marker = (Border)strip.Children[Math.Min(target, strip.Children.Count - 1)];
            marker.BorderThickness = target == strip.Children.Count ? new Thickness(0,0,3,2) : new Thickness(3,0,0,2);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        strip.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (dragged == null) return;
            if (e.Pointer.Captured != strip) { Reset(); return; }
            e.Handled = true;
            var from = strip.Children.IndexOf(dragged);
            var to = target > from ? target - 1 : target;
            Reset();
            e.Pointer.Capture(null);
            if (from == to || from < 0) return;
            var tab = configurationTabs[from];
            configurationTabs.RemoveAt(from);
            configurationTabs.Insert(to, tab);
            strip.Children.Move(from, to);
            RememberTabs();
        }, RoutingStrategies.Tunnel, true);
        strip.PointerCaptureLost += (_, e) => { if (e.Source == strip) Reset(); };
    }

    private (DockPanel Bar, System.Action Caption) CreateTabBar(ConfigurationTab current)
    {
        workspaceTabs.AssignUntitledNumbers();
        var strip = Row();
        strip.Spacing = 4;
        var plus = SecretIcon("M10.5 2H13.5V10.5H22V13.5H13.5V22H10.5V13.5H2V10.5H10.5Z", Ui.Text("Новая вкладка"));
        plus.IsEnabled = configurationTabs.Count < TabLimit;
        plus.Click += async (_, _) => await RunNavigation(() => AddTab(false));
        var scroll = new ScrollViewer { Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var bar = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(plus, Dock.Right);
        bar.Children.Add(plus);
        bar.Children.Add(scroll);
        EnableTabDrag(strip, scroll);
        System.Action update = () => { };
        foreach (var tab in configurationTabs)
        {
            var text = Label("", 14);
            text.MaxWidth = 154;
            text.TextWrapping = TextWrapping.NoWrap;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            var select = new Button { Content = text, Padding = new Thickness(10, 4), Height = 34 };
            select.Classes.Add("footerTool");
            var close = SecretIcon("M4 5.5L5.5 4L12 10.5L18.5 4L20 5.5L13.5 12L20 18.5L18.5 20L12 13.5L5.5 20L4 18.5L10.5 12Z", "");
            if (close.Content is PathIcon cross) cross.Width = cross.Height = 13;
            select.CornerRadius = close.CornerRadius = default;
            var item = new Border { Child = Row(select, close),
                BorderThickness = new Thickness(0,0,0,2) };
            Paint(item, Border.BackgroundProperty, tab == current ? "Tint" : "Surface");
            Paint(item, Border.BorderBrushProperty, tab == current ? "AccentInk" : "Line");
            strip.Children.Add(item);
            void Caption()
            {
                var title = tab.Protected ? Ui.Text("Зашифрованный черновик") :
                    tab.File == null ? $"{Ui.Text("Без имени")} {tab.UntitledNumber}" : manager.FileLabel(tab.File);
                var label = (tab.Dirty && !tab.Protected ? "• " : "") + title;
                var tip = tab.Protected ? title : tab.File ?? title;
                if (text.Text == label && Equals(ToolTip.GetTip(select), tip)) return;
                text.Text = label;
                ToolTip.SetTip(select, tip);
                AutomationProperties.SetName(select, title);
                var hint = Ui.Text("Закрыть вкладку") + " · " + title;
                ToolTip.SetTip(close, hint + Environment.NewLine + ShortcutTip(Ui.Text("Вернуть закрытую вкладку"), Key.T, true));
                AutomationProperties.SetName(close, hint);
            }
            Caption();
            update += Caption;
            if (tab == current) Dispatcher.UIThread.Post(() => item.BringIntoView(), DispatcherPriority.Loaded);
            select.Click += async (_, _) => { if (tab != activeTab) await RunNavigation(() => ActivateTab(tab)); };
            close.Click += async (_, _) => await RunNavigation(() => CloseTab(tab));
            item.AddHandler(PointerPressedEvent, async (_, e) =>
            {
                if (e.GetCurrentPoint(item).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed) return;
                e.Handled = true;
                await RunNavigation(() => CloseTab(tab));
            }, RoutingStrategies.Tunnel, true);
        }
        return (bar, update);
    }
}
