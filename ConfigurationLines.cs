using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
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
        public override void Render(DrawingContext context) => owner.DrawRange(context);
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
        Content = new PathIcon { Width = 14, Height = 14, Foreground = new SolidColorBrush(Color.Parse("#F05454")),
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
        var line = index < 0 ? ~index : index + 1;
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
            if (e.Property == TextBox.CaretIndexProperty) UpdateCaret();
        };
        Width = 48;
        AttachedToVisualTree += (_, _) => input.LayoutUpdated += Update;
        DetachedFromVisualTree += (_, _) => input.LayoutUpdated -= Update;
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
            double y = 0;
            bool start = true;
            foreach (var line in layout.TextLines)
            {
                if (start)
                {
                    offsets.Add(y);
                    starts.Add(line.FirstTextSourceIndex);
                }
                y += line.Height;
                start = line.NewLineLength > 0;
            }
            Width = Math.Max(48, 26 + 8 * offsets.Count.ToString(CultureInfo.InvariantCulture).Length);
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
            var number = new FormattedText((index + 1).ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, input.FontSize, index + 1 == CurrentLine ? accent : brush);
            context.DrawText(number, new Point(Bounds.Width - number.Width - 7, top));
        }
    }
}