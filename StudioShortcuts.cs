using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private static KeyModifiers PrimaryModifier => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private static string ShortcutName(Key key, bool shift = false) => OperatingSystem.IsMacOS()
        ? (shift ? "⌘⇧" : "⌘") + key
        : (shift ? "Ctrl+Shift+" : "Ctrl+") + key;

    private static string ShortcutTip(object? label, string keys) => $"{label} ({keys})";
    private static string ShortcutTip(object? label, Key key, bool shift = false) =>
        ShortcutTip(label, ShortcutName(key, shift));

    private bool ShortcutsAvailable => !busy && !pendingSystemLock && pinDialog == null;

    // The window receives shortcuts even when focus is outside the card. Drop the
    // handler together with its controls when the user leaves the page.
    private void BindShortcut(Control scope, Key key, Func<Task> command, KeyModifiers? modifiers = null)
    {
        var gesture = modifiers ?? PrimaryModifier;
        // Let menus, drop-downs and drag operations consume Escape first.
        var route = key == Key.Escape ? RoutingStrategies.Bubble : RoutingStrategies.Tunnel;
        async void Handle(object? sender, KeyEventArgs e)
        {
            if (e.Key != key || e.KeyModifiers != gesture || !ShortcutsAvailable ||
                !scope.IsEffectivelyEnabled || !scope.IsEffectivelyVisible) return;
            e.Handled = true;
            await command();
        }
        scope.AttachedToVisualTree += (_, _) => AddHandler(KeyDownEvent, Handle, route);
        scope.DetachedFromVisualTree += (_, _) => RemoveHandler(KeyDownEvent, Handle);
    }

    private static void FocusSearch(TextBox search)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!search.IsEffectivelyVisible || !search.Focus()) return;
            search.SelectAll();
            search.BringIntoView();
        }, DispatcherPriority.Input);
    }
}
