using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skopka.Studio;
using System.Text;
using System.Text.Json;
using Path = System.IO.Path;

internal static class OtpTests
{
    // RFC 6238 Appendix B, SHA-1 vectors with the six least significant digits.
    private const string Key = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    internal static async Task Check(StudioWindow window, SecretManager manager, string directory)
    {
        foreach (var (time, code) in new (long, string)[] { (59, "287082"), (1111111109, "081804"),
            (1111111111, "050471"), (1234567890, "005924"), (2000000000, "279037"), (20000000000, "353130") })
            if (Totp.Code(Key, Totp.At(DateTimeOffset.FromUnixTimeSeconds(time)).Counter) != code)
                throw new Exception("TOTP mismatch at " + time);
        var last = Totp.At(DateTimeOffset.UnixEpoch.AddMilliseconds(29999));
        if (last.Counter != 0 || last.Seconds != 1 || last.Sweep is <= 0 or > 0.02 ||
            Totp.At(DateTimeOffset.UnixEpoch.AddSeconds(30)) != (1L, 30, 360d))
            throw new Exception("TOTP rollover");
        if (Totp.Normalize("mzxw-6===") != "MZXW6") throw new Exception("Base32 padding");
        foreach (var input in new[] { "234", "MZXW7", "MZ=Q", "==", "101010", " - ", "MZXW6==", new string('A', 1025) })
        {
            try { Totp.Normalize(input); throw new Exception("Invalid Base32 accepted"); }
            catch (InvalidDataException) { }
        }
        using var legacy = JsonDocument.Parse("{}");
        if (Vault.HasOtp(legacy.RootElement) || Vault.FieldValue(legacy.RootElement, SecretField.TotpKey) != "")
            throw new Exception("Legacy entry without OTP");
        Console.WriteLine("PASS: TOTP vectors, rollover, Base32 validation and legacy entries");

        T Field<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetName(c) == name);
        async Task Click(string name)
        {
            var button = window.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == name || Equals(b.Content, name));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(180);
        }
        manager.Create("disposable test password");
        window.Width = 1250;
        await Click("Мои секреты");
        var add = Field<Button>("Добавить запись");
        var menu = (MenuFlyout)add.Flyout;
        menu.ShowAt(add);
        await Task.Delay(100);
        menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Логин и пароль"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Delay(180);
        Field<TextBox>("Название записи").Text = "Example";
        Field<TextBox>("Логин").Text = "demo";
        Field<TextBox>("Пароль").Text = "sample password";
        Field<TextBox>("Ключ OTP").Text = "not-valid-0";
        await Click("Сохранить запись");
        if (manager.AllTitles.Any()) throw new Exception("Saved invalid OTP");
        Field<TextBox>("Ключ OTP").Text = Key.ToLowerInvariant().Insert(8, " ");
        await Click("Сохранить запись");
        var id = manager.AllTitles.Single().Id;
        if (!manager.HasValue(id, SecretField.TotpKey)) throw new Exception("Missing stored key");
        var value = Field<TextBox>("Код OTP");
        var arc = value.GetVisualDescendants().OfType<Arc>().Single();
        double before = arc.SweepAngle;
        await Task.Delay(250);
        if (!value.IsReadOnly || value.Text?.Length != 6 || !value.Text.All(char.IsAsciiDigit) ||
            arc.SweepAngle == before || arc.Bounds.Width < 20 || !Field<Button>("Копировать · Код OTP").IsEffectivelyVisible ||
            window.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text?.Contains(Key) == true))
            throw new Exception("OTP card or timer");
        if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") == "1")
        {
            var visual = (Control)window.Content;
            using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(visual.Bounds.Size, 1));
            image.Render(visual);
            image.Save(Path.Combine(AppContext.BaseDirectory, "otp.png"));
        }
        window.Hide();
        await Task.Delay(250);
        if (!string.IsNullOrEmpty(value.Text)) throw new Exception("OTP left in hidden window");
        window.Show();
        await Task.Delay(250);
        if (value.Text?.Length != 6) throw new Exception("OTP missing after tray restore");
        await Click("Изменить");
        if (!string.IsNullOrEmpty(value.Text) || !string.IsNullOrEmpty(Field<TextBox>("Ключ OTP").Text))
            throw new Exception("Detached code or existing seed remained in editor");
        Field<TextBox>("Логин").Text = "updated";
        await Click("Сохранить запись");
        if (manager.OtpCode(id, null, 1) != "287082") throw new Exception("Key lost on edit");
        await Click("Изменить");
        window.GetVisualDescendants().OfType<CheckBox>().Single(b => Equals(b.Content, "Удалить ключ OTP")).IsChecked = true;
        await Click("Сохранить запись");
        var old = manager.History(id).First();
        if (manager.HasValue(id, SecretField.TotpKey) || manager.OtpCode(id, old.Id, 1) != "287082" ||
            !manager.Differences(id, old.Id).SequenceEqual(["Ключ OTP"])) throw new Exception("OTP removal or history");
        manager.RestoreRevision(id, old.Id);
        manager.Lock();
        manager.Unlock("disposable test password");
        if (manager.OtpCode(id, null, 1) != "287082" || manager.ReadValue(id) != "sample password")
            throw new Exception("OTP restore");
        var file = Path.Combine(directory, "otp.skopka");
        manager.Export(file, "archive test password", null, false, true);
        var entry = Vault.ReadExport(file, "archive test password").Secrets.Single();
        if (entry.TotpKey != Key || Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(Key) ||
            Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "vault.bin"))).Contains(Key) ||
            Encoding.UTF8.GetString(TransferFormats.Encode(TransferFormat.Json, [entry])).Contains(Key))
            throw new Exception("OTP archive or plaintext exposure");
        Console.WriteLine("PASS: visible OTP, timer, edit, removal, history, unlock and encrypted export");
    }
}
