using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Skopka.Studio;

internal static class SecretTags
{
    internal static readonly char[] Separators = [',', ';', '\r', '\n'];
    internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    internal static string[] Parse(string? text) => (text ?? "")
        .Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(Comparer).ToArray();

    internal static string[] All(IEnumerable<string[]> lists) => lists.SelectMany(tags => tags)
        .Distinct(Comparer).OrderBy(tag => tag, StringComparer.CurrentCultureIgnoreCase).ToArray();
}

internal sealed partial class StudioWindow
{
    private static Border TagBadge(string text, System.Action? remove = null, double maxWidth = 210)
    {
        string[] palette = ["#214E45", "#364D72", "#5B416E", "#714238", "#315767", "#65552E"];
        uint hash = 0;
        foreach (char c in text) hash = unchecked(hash * 31 + char.ToUpperInvariant(c));
        var label = Label(text, 12);
        label.Foreground = Brushes.White;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.TextWrapping = TextWrapping.NoWrap;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.MaxWidth = maxWidth;
        Control content = label;
        if (remove != null)
        {
            var button = new Button { Content = "×", Padding = new Thickness(0), Width = 20, Height = 20,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.White,
                Cursor = new Cursor(StandardCursorType.Hand) };
            AutomationProperties.SetName(button, Ui.Text("Удалить тег") + " · " + text);
            button.Click += (_, _) => remove();
            content = Pair(label, button, "*,Auto");
        }
        var badge = new Border { Background = Brush.Parse(palette[hash % palette.Length]), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2), MinHeight = 23, Child = content, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(badge, text);
        return badge;
    }

    private static WrapPanel TagBadges(IEnumerable<string> tags, Action<string>? remove = null)
    {
        var chips = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var tag in tags)
        {
            var badge = TagBadge(tag, remove == null ? null : () => remove(tag));
            badge.Margin = new Thickness(0, 2, 5, 2);
            chips.Children.Add(badge);
        }
        return chips;
    }

    private static Control TableTags(string[] tags)
    {
        if (tags.Length == 0) return new Border();
        var cells = TagBadges(tags.Take(2));
        cells.VerticalAlignment = VerticalAlignment.Center;
        if (tags.Length > 2)
        {
            var overflow = Label("+" + (tags.Length - 2), 12);
            overflow.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(overflow, string.Join(", ", tags));
            overflow.Margin = new Thickness(0, 2, 0, 2);
            cells.Children.Add(overflow);
        }
        AutomationProperties.SetName(cells, string.Join(", ", tags));
        return cells;
    }

    private static Control TagEditor(string initial, string[] known, out Func<string> read)
    {
        var chosen = SecretTags.Parse(initial).ToList();
        var input = new TextBox { Watermark = Ui.Text("Новый тег — Enter или запятая") };
        AutomationProperties.SetName(input, Ui.Text("Теги"));
        var chips = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var suggestions = new WrapPanel { IsVisible = false };
        string Canonical(string tag) => known.FirstOrDefault(t => SecretTags.Comparer.Equals(t, tag)) ?? tag;
        read = () => string.Join(", ", chosen.Concat(SecretTags.Parse(input.Text).Select(Canonical)).Distinct(SecretTags.Comparer));
        void Add(string text)
        {
            foreach (var tag in SecretTags.Parse(text))
                if (!chosen.Contains(tag, SecretTags.Comparer)) chosen.Add(Canonical(tag));
            RefreshChips();
        }
        void RefreshChips()
        {
            chips.IsVisible = chosen.Count > 0;
            chips.Content = TagBadges(chosen, tag =>
            {
                chosen.Remove(tag);
                RefreshChips();
                Suggest();
                input.Focus();
            });
        }
        void Suggest()
        {
            suggestions.Children.Clear();
            var term = input.Text?.Trim() ?? "";
            if (term.Length > 0)
            {
                foreach (var tag in known.Where(t => t.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                             !chosen.Contains(t, SecretTags.Comparer)).Take(8))
                {
                    var option = new Button { Content = tag, MaxWidth = 220, Margin = new Thickness(0, 2, 5, 2) };
                    AutomationProperties.SetName(option, Ui.Text("Добавить тег") + " · " + tag);
                    option.Click += (_, _) => { Add(tag); input.Text = ""; input.Focus(); };
                    suggestions.Children.Add(option);
                }
            }
            suggestions.IsVisible = suggestions.Children.Count > 0;
        }
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Add(input.Text ?? "");
            input.Text = "";
        };
        input.TextChanged += (_, _) =>
        {
            var text = input.Text ?? "";
            int split = text.LastIndexOfAny(SecretTags.Separators);
            if (split >= 0)
            {
                Add(text[..split]);
                input.Text = text[(split + 1)..].TrimStart();
                input.CaretIndex = input.Text.Length;
            }
            Suggest();
        };
        RefreshChips();
        return new StackPanel { Spacing = 5, Children = { Label(Ui.Text("Теги"), 14), chips, input, suggestions } };
    }

    private static Button MultiFilter<T>(string label, string all, string plural, IEnumerable<T> items,
        HashSet<T> selected, Func<T, string> name, Func<T, Control> content, System.Action filter,
        string? searchHint = null, ContentControl? activeTags = null) where T : notnull
    {
        var caption = Label(all, 14);
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.TextWrapping = TextWrapping.NoWrap;
        var button = new Button { Content = Pair(caption, Label("▾", 13), "*,Auto"), MinHeight = 32,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(9, 4) };
        AutomationProperties.SetName(button, label);
        var search = new TextBox { Watermark = searchHint, IsVisible = searchHint != null };
        if (searchHint != null) AutomationProperties.SetName(search, searchHint);
        var options = new StackPanel { Spacing = 3 };
        var clear = new Button { Content = Ui.Text("Сбросить"), IsEnabled = false };
        var checks = new Dictionary<T, CheckBox>(selected.Comparer);
        bool clearing = false;
        void Refresh(bool notify = true)
        {
            caption.Text = selected.Count switch
            {
                0 => all,
                1 when activeTags == null => name(selected.First()),
                _ => $"{plural} ({selected.Count})"
            };
            ToolTip.SetTip(button, selected.Count == 0 ? label : string.Join(", ", selected.Select(name)));
            clear.IsEnabled = selected.Count > 0;
            if (activeTags != null)
            {
                activeTags.IsVisible = selected.Count > 0;
                activeTags.Content = TagBadges(selected.Select(name), tag =>
                    checks[selected.First(t => name(t) == tag)].IsChecked = false);
            }
            if (notify) filter();
        }
        foreach (var item in items)
        {
            var check = new CheckBox { Content = content(item), IsChecked = selected.Contains(item) };
            AutomationProperties.SetName(check, name(item));
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) selected.Add(item);
                else selected.Remove(item);
                if (!clearing) Refresh();
            };
            checks.Add(item, check);
            options.Children.Add(check);
        }
        button.IsEnabled = checks.Count > 0;
        Refresh(notify: false);
        clear.Click += (_, _) =>
        {
            clearing = true;
            foreach (var check in checks.Values) check.IsChecked = false;
            clearing = false;
            Refresh();
        };
        search.TextChanged += (_, _) =>
        {
            foreach (var (item, check) in checks)
                check.IsVisible = name(item).Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        };
        var hint = Label(Ui.Text("Показать записи хотя бы с одним из выбранных тегов."), 14);
        hint.IsVisible = activeTags != null;
        var popup = new Flyout { Content = new StackPanel { Width = 275, Spacing = 10, Children = {
            hint, search, new ScrollViewer { Content = options, MaxHeight = 240 }, clear } } };
        if (searchHint != null) popup.Opened += (_, _) => search.Focus();
        popup.Closed += (_, _) => search.Text = "";
        button.Flyout = popup;
        button.DetachedFromVisualTree += (_, _) => popup.Hide();
        return button;
    }
}
