using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private readonly Button base64Nav = new();
    private const string Base64Icon = "M2 5H11V19H2Z M5 8V16H8V8Z M14 8L18 5H20V16H23V19H14V16H17V9L14 11Z";

    private Task Base64Tool()
    {
        ShowBase64();
        return Task.CompletedTask;
    }

    private void ShowBase64()
    {
        ClearDocument();
        SelectSection(base64Nav);
        Page(Ui.Text("Декодер Base64"));
        LimitPageWidth();
        var input = new TextBox
        {
            AcceptsReturn = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, MaxHeight = 240, Watermark = Ui.Text("Вставьте строку Base64 или Base64URL")
        };
        var output = new TextBox
        {
            AcceptsReturn = true, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, MaxHeight = 240
        };
        AutomationProperties.SetName(input, "Base64");
        AutomationProperties.SetName(output, Ui.Text("Декодированный текст"));
        var error = ErrorLabel("");
        error.IsVisible = false;
        var copy = Action(Ui.Text("Копировать"), () =>
            output.Text is { Length: > 0 } value && !pendingSystemLock ? CopyText(value) : Task.CompletedTask, "accent");
        copy.IsEnabled = false;
        var clear = new Button { Content = Ui.Text("Очистить"), MinHeight = copy.MinHeight };
        clear.Click += (_, _) => { input.Text = ""; input.Focus(); };
        input.TextChanging += (_, _) =>
        {
            if (section != base64Nav) return;
            SetStatus("");
            var result = Base64Text.Decode(input.Text ?? "", out string value);
            output.Text = value;
            copy.IsEnabled = result == Base64Text.Result.Text;
            error.Text = result switch
            {
                Base64Text.Result.Invalid => Ui.Text("Некорректная строка Base64. Проверьте символы и окончание строки."),
                Base64Text.Result.Binary => Ui.Text("Данные декодированы, но это не текст UTF-8."),
                Base64Text.Result.TooLarge => Ui.Text("Слишком длинная строка. Максимум 1 048 576 символов."),
                _ => ""
            };
            error.IsVisible = error.Text.Length > 0;
        };
        Card(Label(Ui.Text("Исходная строка"), 17), input, error,
            Label(Ui.Text("Декодированный текст"), 17), output, Row(copy, clear));
        body.DetachedFromVisualTree += (_, _) => { input.Text = null; output.Text = null; };
        Dispatcher.UIThread.Post(() => input.Focus(), DispatcherPriority.Input);
    }

    private readonly Button copyDecoded = new() { IsVisible = false, Margin = new Thickness(12, 0, 0, 0) };

    private Control CopyStatusBar()
    {
        status.VerticalAlignment = VerticalAlignment.Center;
        secureClipboard.Changed += () =>
        {
            if (copyDecoded.IsVisible) SetStatus("");
        };
        copyDecoded.Click += async (_, _) => await RunAction(async () =>
        {
            var original = await secureClipboard.OwnedText();
            if (pendingSystemLock) return;
            if (original == null || Base64Text.Decode(original, out string value) != Base64Text.Result.Text)
            {
                SetStatus(Ui.Text("Скопируйте исходное значение ещё раз."), error: true);
                return;
            }
            await CopyText(value);
        });
        var bar = new WrapPanel { Margin = new Thickness(36, 8, 24, 16), Children = { status, copyDecoded } };
        bar.Bind(IsVisibleProperty, status.GetObservable(IsVisibleProperty));
        return bar;
    }
}
