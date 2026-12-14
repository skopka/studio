using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private void EnableNodeDrag(TreeView tree, Grid workspace, Func<Configuration?> current,
        Func<JsonItem, JsonItem, DropAt, Task> move)
    {
        JsonItem? source = null, target = null;
        var caption = new TextBlock { FontSize = 14, MaxWidth = 260, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var badge = new Border { Child = caption, Padding = new Thickness(10, 5), CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1) };
        Paint(badge, Border.BackgroundProperty, "Tint");
        Paint(badge, Border.BorderBrushProperty, "AccentInk");
        Paint(caption, TextBlock.ForegroundProperty, "AccentInk");
        var line = new Border { Height = 3, CornerRadius = new CornerRadius(2) };
        Paint(line, Border.BackgroundProperty, "AccentInk");
        var feedback = new Canvas { IsHitTestVisible = false, IsVisible = false, ClipToBounds = true,
            Children = { line, badge } };
        workspace.Children.Add(feedback);
        Point start = default;
        bool dragging = false;
        DropAt side = default;
        void Clear()
        {
            feedback.IsVisible = line.IsVisible = false;
            target = null;
        }
        static Border? Header(object? visual) => (visual as Visual)?.FindAncestorOfType<TreeViewItem>()?.Header as Border;
        tree.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(tree).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
            start = e.GetPosition(tree);
            if (Header(e.Source) is not { Tag: JsonItem node } row || current() is not { } doc ||
                node == doc.Root || !new Rect(row.Bounds.Size).Contains(e.GetPosition(row))) return;
            // Do not open the narrow overlay under the pointer until this is known to be a click.
            source = node;
            caption.Text = doc.Parent(node)?.Shape == '[' ? "[" + node.Name + "]" : node.Name;
            dragging = false;
            e.Pointer.Capture(tree);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        tree.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (source == null || !e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(tree);
            if (!dragging)
            {
                if (Math.Abs(start.X - point.X) + Math.Abs(start.Y - point.Y) < 7) return;
                dragging = true;
            }
            Clear();
            e.Handled = true;
            var cursor = e.GetPosition(workspace);
            feedback.IsVisible = true;
            badge.Opacity = .55;
            badge.Measure(Size.Infinity);
            Canvas.SetLeft(badge, Math.Max(0, Math.Min(cursor.X + 15, workspace.Bounds.Width - badge.DesiredSize.Width)));
            Canvas.SetTop(badge, cursor.Y + 16 + badge.DesiredSize.Height < workspace.Bounds.Height
                ? cursor.Y + 16 : cursor.Y - badge.DesiredSize.Height - 12);
            if (!new Rect(tree.Bounds.Size).Contains(point) ||
                Header(tree.InputHitTest(point)) is not { Tag: JsonItem node } header || current() is not { } doc) return;
            double y = e.GetPosition(header).Y / Math.Max(1, header.Bounds.Height);
            side = node == doc.Root || node.Shape != 0 && y is > 0.25 and < 0.75
                ? DropAt.Inside : y < .5 ? DropAt.Before : DropAt.After;
            try { doc.Destination(source, node, side); }
            catch (InvalidDataException) { return; }
            // After an expanded branch means after all visible descendants.
            var item = header.FindAncestorOfType<TreeViewItem>();
            if (item == null || header.TranslatePoint(default, workspace) is not { } row ||
                item.TranslatePoint(default, workspace) is not { } top ||
                tree.TranslatePoint(default, workspace) is not { } viewport) return;
            var left = row.X + (side == DropAt.Inside ? 20 : 0);
            var edge = side == DropAt.Before ? top.Y : top.Y + item.Bounds.Height;
            var bottom = viewport.Y + tree.Bounds.Height;
            if (edge < viewport.Y - 1 || edge > bottom + 1) return;
            target = node;
            badge.Opacity = 1;
            line.Width = Math.Max(0, viewport.X + tree.Bounds.Width - left - 12);
            Canvas.SetLeft(line, left);
            Canvas.SetTop(line, Math.Clamp(edge - 1.5, viewport.Y, Math.Max(viewport.Y, bottom - 3)));
            line.IsVisible = true;
        }, RoutingStrategies.Tunnel, true);
        tree.AddHandler(PointerReleasedEvent, async (_, e) =>
        {
            var a = source;
            var b = new Rect(tree.Bounds.Size).Contains(e.GetPosition(tree)) ? target : null;
            source = null;
            Clear();
            if (a == null || e.Pointer.Captured != tree) return;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (!dragging)
            {
                if (Header(tree.InputHitTest(e.GetPosition(tree))) is { Tag: JsonItem node } header &&
                    node == a && header.FindAncestorOfType<TreeViewItem>() is { } item)
                    tree.SelectedItem = item;
            }
            else if (b != null) await move(a, b, side);
        }, RoutingStrategies.Tunnel, true);
        tree.PointerCaptureLost += (_, e) => { if (e.Source == tree) { source = null; Clear(); } };
    }
}
