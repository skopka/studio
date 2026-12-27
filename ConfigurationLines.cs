using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace Skopka.Studio;

// Use the actual shaped lines of the TextBox, including soft wraps and font fallback.
internal sealed class ConfigurationLines : Grid
{
    private sealed class Numbers(ConfigurationLines owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawNumbers(context);
    }

    private sealed class MatchLayer(ConfigurationLines owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            owner.DrawSelection(context);
            owner.DrawRange(context);
        }
    }
    internal Control RangeLayer { get; }
    private int first = -1, last;
    private double lastLeft;
    internal void ClearRange()
    {
        first = -1;
        RangeLayer.InvalidateVisual();
    }

    internal void SetRange(int start, int end)
    {
        first = start;
        last = end - 1;
        RangeLayer.InvalidateVisual();
    }

    private readonly List<double> visualTops = [];

    private void DrawSelection(DrawingContext context)
    {
        if (presenter is not { ShowSelectionHighlight: true } || input.SelectionStart == input.SelectionEnd ||
            presenter.TranslatePoint(default, RangeLayer) is not { } origin || presenter.TextLayout != lastLayout) return;
        var start = Math.Min(input.SelectionStart, input.SelectionEnd);
        var end = Math.Max(input.SelectionStart, input.SelectionEnd);
        var i = visualTops.BinarySearch(-origin.Y);
        if (i < 0) i = Math.Max(0, ~i - 1);
        var brush = this.FindResource("AccentInk") as IBrush ?? Brushes.MediumAquamarine;
        using var opacity = context.PushOpacity(.23);
        for (; i < visualTops.Count; i++)
        {
            var top = origin.Y + visualTops[i];
            var line = lastLayout.TextLines[i];
            if (top >= RangeLayer.Bounds.Height || line.FirstTextSourceIndex >= end) break;
            var a = Math.Max(start, line.FirstTextSourceIndex);
            var b = Math.Min(end, line.FirstTextSourceIndex + line.Length);
            if (b <= a) continue;
            foreach (var bounds in line.GetTextBounds(a, b - a))
                context.FillRectangle(brush, bounds.Rectangle.Translate(new Vector(origin.X, top)));
        }
    }

    private void DrawRange(DrawingContext context)
    {
        if (first < 0 || last < first || input.Text is not { } text || last >= text.Length ||
            presenter?.TranslatePoint(default, RangeLayer) is not { } origin) return;
        var layout = presenter.TextLayout;
        var a = layout.HitTestTextPosition(first).Translate(new Vector(origin.X, origin.Y));
        var b = layout.HitTestTextPosition(last).Translate(new Vector(origin.X, origin.Y));
        var accent = this.FindResource("AccentInk") as IBrush ?? Brushes.MediumAquamarine;
        if (a.Y < b.Y)
            context.DrawLine(new Pen(accent, 2), new Point(5, a.Center.Y), new Point(5, b.Center.Y));
        if ((text[first], text[last]) is not (('{', '}') or ('[', ']'))) return;
        foreach (var rect in new[] { a, b })
        {
            using (context.PushOpacity(.26)) context.DrawRectangle(accent, null, rect);
            context.DrawRectangle(null, new Pen(accent), rect);
        }
    }

    private readonly Dictionary<int, SourceFold> foldable = [];
    private readonly HashSet<int> collapsed = [];
    private readonly List<int> visualStarts = [];

    private bool CanFold(int line)
    {
        if (!foldable.TryGetValue(line, out var range)) return false;
        if (!range.Scalar || collapsed.Contains(line)) return true;
        if (input.TextWrapping == TextWrapping.NoWrap) return false;
        int i = visualStarts.BinarySearch(range.Start);
        int next = i < 0 ? ~i : i + 1;
        return next < visualStarts.Count && visualStarts[next] < range.End;
    }
    private readonly List<int> lineNumbers = [];
    private string source;
    private List<int> originalStarts;

    internal void SetDocument(Configuration? document)
    {
        var retained = collapsed.Select(line => foldable[line]).ToArray();
        foldable.Clear();
        if (document != null)
            foreach (var range in document.FoldRanges(input.TextWrapping != TextWrapping.NoWrap)) foldable.Add(range.Line, range);
        foreach (var old in retained)
            if (foldable.GetValueOrDefault(old.Line) != old) collapsed.Remove(old.Line);
        if (collapsed.Count != retained.Length) RenderFolds();
        numbers.InvalidateVisual();
    }

    // Only keep ranges entirely outside the changed slice. The next parse
    // verifies that each retained range still describes a complete node.
    private void SourceChanged()
    {
        var previous = source;
        source = input.Text ?? "";
        originalStarts = Configuration.SourceLines(source);
        if (collapsed.Count == 0) { foldable.Clear(); return; }
        int prefix = previous.AsSpan().CommonPrefixLength(source);
        int suffix = 0;
        while (suffix < Math.Min(previous.Length, source.Length) - prefix &&
            previous[^(suffix + 1)] == source[^(suffix + 1)]) suffix++;
        var retained = collapsed.Select(line => foldable[line]).ToArray();
        foldable.Clear();
        collapsed.Clear();
        foreach (var f in retained)
        {
            if (f.End > prefix && f.Start < previous.Length - suffix) continue;
            int shift = f.End <= prefix ? 0 : source.Length - previous.Length;
            int start = f.Start + shift;
            int i = originalStarts.BinarySearch(start);
            int line = i < 0 ? ~i - 1 : i;
            if (foldable.TryAdd(line, new SourceFold(line, start, f.End + shift, f.Scalar))) collapsed.Add(line);
        }
        RenderFolds();
    }

    private void RenderFolds()
    {
        var visible = new List<SourceFold>();
        foreach (var line in collapsed.Order())
        {
            var f = foldable[line];
            if (visible.Count == 0 || f.Start >= visible[^1].End) visible.Add(f);
        }
        input.SetValue(SourcePresenter.FoldsProperty, visible.ToArray());
        numbers.InvalidateVisual();
    }

    internal void Reveal(int offset)
    {
        if (collapsed.RemoveWhere(line =>
        {
            var range = foldable[line];
            return range.Start <= offset + (range.Scalar ? 1 : 0) && offset < range.End;
        }) > 0)
            RenderFolds();
    }

    internal int? PreviewOffset(PointerReleasedEventArgs e)
    {
        if (presenter == null) return null;
        var layout = presenter.TextLayout;
        var point = e.GetPosition(presenter);
        // A DrawableTextRun can report IsInside=false. Check its actual bounds,
        // using the leading index even when the caret landed at the trailing edge.
        int offset = layout.HitTestPoint(point).CharacterHit.FirstCharacterIndex;
        if (!layout.HitTestTextPosition(offset).Contains(point) || collapsed.Any(line => foldable[line].Start == offset))
            return null;
        return offset;
    }

    internal void ToggleFold(int line)
    {
        if (!CanFold(line)) return;
        var f = foldable[line];
        if (!collapsed.Remove(line))
        {
            if (input.CaretIndex > f.Start && input.CaretIndex < f.End)
                input.CaretIndex = f.Start;
            input.ClearSelection();
            collapsed.Add(line);
        }
        RenderFolds();
    }

    private int? HitFold(Point p)
    {
        if (p.X < Bounds.Width - 19) return null;
        int i = offsets.BinarySearch(p.Y - lastTop);
        if (i < 0) i = ~i - 1;
        if (i < 0 || p.Y - lastTop - offsets[i] > 17) return null;
        int line = lineNumbers[i];
        return CanFold(line) ? line : null;
    }

    private readonly Numbers numbers;
    private readonly TextBox input;
    private TextPresenter? presenter;
    private TextLayout? lastLayout;
    private double lastTop;
    private readonly List<double> offsets = [];

    private readonly List<int> starts = [];
    private int issueIndex = -1;
    internal int CurrentLine { get; private set; }
    internal Button Marker { get; } = new()
    {
        Width = 16, Height = 16, Padding = default, IsVisible = false,
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        Content = new PathIcon { Width = 14, Height = 14, Classes = { "error" },
            Data = StreamGeometry.Parse("M12 1 A11 11 0 1 1 12 23 A11 11 0 1 1 12 1 Z M10.5 5 H13.5 V14 H10.5 Z M10.5 16 H13.5 V19 H10.5 Z") }
    };

    internal void SetError(int line = 0, string? message = null)
    {
        issueIndex = line - 1;
        ToolTip.SetTip(Marker, message);
        AutomationProperties.SetName(Marker, message ?? "");
        PositionMarker();
    }

    private void PositionMarker()
    {
        Marker.IsVisible = issueIndex >= 0 && issueIndex < offsets.Count;
        if (Marker.IsVisible) Canvas.SetTop(Marker, offsets[issueIndex] + lastTop);
    }

    private void UpdateCaret()
    {
        var index = starts.BinarySearch(input.CaretIndex);
        var i = index < 0 ? ~index - 1 : index;
        var line = i < 0 ? 1 : lineNumbers[i] + 1;
        if (line == CurrentLine) return;
        CurrentLine = line;
        numbers.InvalidateVisual();
    }

    public ConfigurationLines(TextBox input)
    {
        this.input = input;
        RangeLayer = new MatchLayer(this) { IsHitTestVisible = false, ClipToBounds = true };
        ClipToBounds = true;
        Marker.Classes.Add("footerTool");
        Canvas.SetLeft(Marker, 2);
        numbers = new Numbers(this) { IsHitTestVisible = false };
        Children.Add(numbers);
        Children.Add(new Canvas { Children = { Marker } });
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property == SourcePresenter.PreviewsProperty) lastLayout = null;
            if (e.Property == TextBox.CaretIndexProperty) UpdateCaret();
            if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
                RangeLayer.InvalidateVisual();
        };
        EnableMouseSelection();
        Width = 62;
        Background = Brushes.Transparent;
        source = input.Text ?? "";
        originalStarts = Configuration.SourceLines(source);
        input.TextChanging += (_, _) => SourceChanged();
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (collapsed.Count == 0 || input.SelectionStart != input.SelectionEnd ||
                e.Key is not (Key.Delete or Key.Back)) return;
            int edge = input.CaretIndex - (e.Key == Key.Back ? 1 : 0);
            if (!collapsed.Any(i => foldable[i].Start <= edge && edge < foldable[i].End)) return;
            Reveal(edge);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || HitFold(e.GetPosition(this)) is not int line) return;
            ToggleFold(line);
            e.Handled = true;
        };
        var hand = new Cursor(StandardCursorType.Hand);
        PointerMoved += (_, e) => Cursor = HitFold(e.GetPosition(this)) != null ? hand : null;
        AttachedToVisualTree += (_, _) => input.LayoutUpdated += Update;
        DetachedFromVisualTree += (_, _) => input.LayoutUpdated -= Update;
    }

    private void EnableMouseSelection()
    {
        // Moving the native caret invalidates every glyph on every pointer event. While
        // dragging inside a large document, only move the range endpoint. Leave word
        // selection, touch, IME and edge scrolling to TextBox.
        bool single = false;
        Point? deferredCaret = null;
        input.AddHandler(PointerPressedEvent, (_, e) =>
        {
            single = e.Pointer.Type == PointerType.Mouse && e.ClickCount == 1 && e.KeyModifiers == KeyModifiers.None &&
                e.GetCurrentPoint(input).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed;
            deferredCaret = null;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        input.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (!single || presenter == null || e.Pointer.Captured != presenter || visualStarts.Count < 500 ||
                !e.GetCurrentPoint(input).Properties.IsLeftButtonPressed || !string.IsNullOrEmpty(presenter.PreeditText)) return;
            var point = e.GetPosition(presenter);
            if (!new Rect(input.Bounds.Size).Deflate(input.Padding).Contains(e.GetPosition(input)) ||
                !new Rect(presenter.Bounds.Size).Contains(point))
            {
                deferredCaret = null;
                return;
            }
            deferredCaret = point;
            var hit = presenter.TextLayout.HitTestPoint(point).CharacterHit;
            input.SelectionEnd = hit.FirstCharacterIndex + hit.TrailingLength;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        input.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (deferredCaret is Point point && presenter != null && e.Pointer.Captured == presenter)
                presenter.MoveCaretToPoint(point);
            single = false;
            deferredCaret = null;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private void Update(object? sender, EventArgs args)
    {
        presenter ??= input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter == null || !input.IsEffectivelyVisible) return;
        var top = presenter.TranslatePoint(default, this)?.Y ?? 0;
        var layout = presenter.TextLayout;
        var left = presenter.TranslatePoint(default, RangeLayer)?.X ?? 0;
        if (lastLayout == layout && top == lastTop && left == lastLeft) return;
        lastLeft = left;
        RangeLayer.InvalidateVisual();
        lastTop = top;
        if (lastLayout != layout)
        {
            lastLayout = layout;
            offsets.Clear();
            starts.Clear();
            lineNumbers.Clear();
            visualStarts.Clear();
            visualTops.Clear();
            double y = 0;
            bool start = true;
            foreach (var line in layout.TextLines)
            {
                visualStarts.Add(line.FirstTextSourceIndex);
                visualTops.Add(y);
                if (start)
                {
                    offsets.Add(y);
                    starts.Add(line.FirstTextSourceIndex);
                    int n = originalStarts.BinarySearch(line.FirstTextSourceIndex);
                    lineNumbers.Add(n < 0 ? ~n - 1 : n);
                }
                y += line.Height;
                start = line.NewLineLength > 0;
            }
            Width = Math.Max(62, 41 + 8 * originalStarts.Count.ToString(CultureInfo.InvariantCulture).Length);
            UpdateCaret();
        }
        PositionMarker();
        numbers.InvalidateVisual();
    }

    private void DrawNumbers(DrawingContext context)
    {
        var index = offsets.BinarySearch(-lastTop);
        if (index < 0) index = Math.Max(0, ~index - 1);
        var brush = this.FindResource("StudioMuted") as IBrush ?? Brushes.Gray;
        var accent = this.FindResource("AccentInk") as IBrush ?? Brushes.MediumAquamarine;
        var face = new Typeface(input.FontFamily);
        for (; index < offsets.Count; index++)
        {
            double top = offsets[index] + lastTop;
            if (top >= Bounds.Height) break;
            int line = lineNumbers[index];
            if (CanFold(line))
            {
                var pen = new Pen(collapsed.Contains(line) ? accent : brush, 1.6);
                double x = Bounds.Width - 10, y = top + 8;
                if (collapsed.Contains(line))
                {
                    context.DrawLine(pen, new(x - 2, y - 4), new(x + 2, y));
                    context.DrawLine(pen, new(x + 2, y), new(x - 2, y + 4));
                }
                else
                {
                    context.DrawLine(pen, new(x - 4, y - 2), new(x, y + 2));
                    context.DrawLine(pen, new(x, y + 2), new(x + 4, y - 2));
                }
            }
            var number = new FormattedText((line + 1).ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, input.FontSize, line + 1 == CurrentLine ? accent : brush);
            context.DrawText(number, new Point(Bounds.Width - number.Width - 22, top));
        }
    }
}
