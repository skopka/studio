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
        Page("Base64");
        LimitPageWidth();
        var decode = new RadioButton { Content = Ui.Text("Декодировать"), IsChecked = true };
        var standard = new RadioButton { Content = Ui.Text("В Base64") };
        var url = new RadioButton { Content = Ui.Text("В Base64URL") };
        var modes = new WrapPanel { Children = { decode, standard, url } };
        var inputLabel = Label("", 17);
        var outputLabel = Label("", 17);
        var input = new TextBox
        {
            AcceptsReturn = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, MaxHeight = 240
        };
        var output = new TextBox
        {
            AcceptsReturn = true, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, MaxHeight = 240
        };
        var error = ErrorLabel("");
        var copy = Action(Ui.Text("Копировать"), () =>
            output.Text is { Length: > 0 } value && !pendingSystemLock ? CopyText(value) : Task.CompletedTask, "accent");
        var swap = new Button { Content = Ui.Text("Поменять местами"), MinHeight = copy.MinHeight };
        var clear = new Button { Content = Ui.Text("Очистить"), MinHeight = copy.MinHeight };
        clear.Click += (_, _) => { input.Text = ""; input.Focus(); };
        var activeMode = decode;
        bool lastUrl = false;
        swap.Click += (_, _) =>
        {
            if (output.Text is not { Length: > 0 } result || pendingSystemLock) return;
            var next = activeMode == decode ? (lastUrl ? url : standard) : decode;
            input.Text = "";
            next.IsChecked = true;
            input.Text = result;
            input.Focus();
        };

        void ConvertInput()
        {
            if (section != base64Nav) return;
            SetStatus("");
            var source = input.Text ?? "";
            bool decoding = activeMode == decode;
            bool? urlFormat = null;
            var result = decoding
                ? Base64Text.Decode(source, out string value, out urlFormat)
                : Base64Text.Encode(source, activeMode == url, out value);
            if (urlFormat.HasValue) lastUrl = urlFormat.Value;
            output.Text = value;
            copy.IsEnabled = swap.IsEnabled = result == Base64Text.Result.Text;
            error.Text = result switch
            {
                Base64Text.Result.Invalid when !decoding => Ui.Text("Некорректный символ Unicode."),
                Base64Text.Result.Invalid => Ui.Text("Некорректная строка Base64. Проверьте символы и окончание строки."),
                Base64Text.Result.Binary => Ui.Text("Данные декодированы, но это не текст UTF-8."),
                Base64Text.Result.TooLarge when !decoding => Ui.Text("Слишком много текста. Максимум 786 432 байта в UTF-8."),
                Base64Text.Result.TooLarge => Ui.Text("Слишком длинная строка. Максимум 1 048 576 символов."),
                _ => ""
            };
            error.IsVisible = error.Text.Length > 0;
        }

        void ChangeMode(RadioButton mode)
        {
            activeMode = mode;
            bool decoding = mode == decode;
            if (!decoding) lastUrl = mode == url;
            inputLabel.Text = decoding ? Ui.Text("Исходная строка") : Ui.Text("Текст UTF-8");
            outputLabel.Text = decoding ? Ui.Text("Декодированный текст") : mode == url ? "Base64URL" : "Base64";
            input.Watermark = Ui.Text(decoding ? "Вставьте строку Base64 или Base64URL" : "Введите текст для кодирования");
            AutomationProperties.SetName(input, decoding ? "Base64" : inputLabel.Text);
            AutomationProperties.SetName(output, outputLabel.Text);
            ConvertInput();
        }
        foreach (var mode in new[] { decode, standard, url })
        {
            mode.Margin = new Thickness(0, 0, 20, 0);
            mode.IsCheckedChanged += (_, _) => { if (mode.IsChecked == true) ChangeMode(mode); };
        }
        input.TextChanging += (_, _) => ConvertInput();
        Card(modes, inputLabel, input, error, outputLabel, output, Row(copy, swap, clear));
        ChangeMode(decode);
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
