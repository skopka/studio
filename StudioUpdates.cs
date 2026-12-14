using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;

namespace Skopka.Studio;

internal static class StudioUpdates
{
    internal const string Repository = "https://github.com/skopka/studio";
    internal static readonly Version Current = typeof(StudioUpdates).Assembly.GetName().Version!;
    internal static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024
    };

    internal static readonly string DisplayVersion = typeof(StudioUpdates).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    internal static readonly string? Installer = InstallerName();
    private static string? InstallerName()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "studio.install"))) return null;
        var rid = RuntimeInformation.RuntimeIdentifier;
        return rid switch
        {
            "win-x64" or "win-arm64" => $"Skopka-Studio-{rid}-Setup.exe",
            "linux-x64" or "linux-arm64" => $"Skopka-Studio-{rid}.deb",
            "osx-x64" or "osx-arm64" => $"Skopka-Studio-{rid}.pkg",
            _ => null
        };
    }

    internal sealed record Result(string Message, Uri? Release = null, Uri? Package = null);

    // Only numeric releases and beta.N tags are accepted. Stable outranks beta for the same version.
    private static (Version Version, int Stage)? Parse(string tag)
    {
        if (tag.Length > 40) return null;
        var parts = tag.TrimStart('v','V').Split("-beta.", StringSplitOptions.None);
        if (parts.Length > 2 || parts[0].Any(c => !char.IsAsciiDigit(c) && c != '.') ||
            !Version.TryParse(parts[0], out var version)) return null;
        int stage = int.MaxValue;
        if (parts.Length == 2 && (!parts[1].All(char.IsAsciiDigit) || !int.TryParse(parts[1], out stage) ||
            stage <= 0 || stage == int.MaxValue)) return null;
        return (version, stage);
    }

    internal static Result Select(JsonElement root, string current, string? installer)
    {
        var local = Parse(current) ?? throw new JsonException();
        var best = local;
        Result? found = null;
        bool valid = false;
        foreach (var item in root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : new[] { root })
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("draft", out var draft) ||
                draft.ValueKind != JsonValueKind.False || !item.TryGetProperty("prerelease", out var pre) ||
                pre.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !item.TryGetProperty("tag_name", out var name) || name.ValueKind != JsonValueKind.String) continue;
            var tag = name.GetString()!;
            if (Parse(tag) is not { } candidate || (candidate.Stage != int.MaxValue) != pre.GetBoolean() ||
                local.Stage == int.MaxValue && pre.GetBoolean()) continue;
            valid = true;
            if (candidate.CompareTo(best) <= 0) continue;
            best = candidate;
            Uri? package = null;
            if (installer != null && item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array &&
                assets.EnumerateArray().Any(asset => asset.TryGetProperty("name", out var n) &&
                    n.GetString() == installer && asset.TryGetProperty("state", out var state) && state.GetString() == "uploaded"))
                package = new Uri($"{Repository}/releases/download/{tag}/{installer}");
            found = new(string.Format(Ui.Text("Доступна версия {0}."), tag.TrimStart('v','V')),
                new Uri($"{Repository}/releases/tag/{tag}"), package);
        }
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0)
            return new(Ui.Text("Нет публичного релиза. Возможно, репозиторий пока закрыт."));
        return found ?? new(Ui.Text(valid ? "Более новых версий нет." : "Не удалось определить версию релиза по тегу GitHub."));
    }

    internal static async Task<Result> Check(HttpClient client, CancellationToken token)
    {
        var suffix = DisplayVersion.Contains("-beta.") ? "?per_page=30" : "/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/skopka/studio/releases" + suffix);
        request.Headers.UserAgent.ParseAdd("Skopka-Studio/" + Current.ToString(3));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(Ui.Text("Нет публичного релиза. Возможно, репозиторий пока закрыт."));
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
                return new(Ui.Text("GitHub ограничил доступ. Повторите проверку позже."));
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return Select(json.RootElement, DisplayVersion, Installer);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return new(Ui.Text("Не удалось проверить обновления. Попробуйте позже."));
        }
    }
}

internal sealed partial class StudioWindow
{
    internal HttpClient UpdateClient { get; set; } = StudioUpdates.Client;

    private void AboutCard()
    {
        var platform = OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var distribution = StudioUpdates.Installer == null ? "Portable" : Ui.Text("Установленная");
        var details = $"{Ui.Text("Версия")} {StudioUpdates.DisplayVersion}  ·  {distribution}  ·  {platform} {RuntimeInformation.ProcessArchitecture}  ·  .NET {Environment.Version}";
        var project = new HyperlinkButton { Content = "GitHub", NavigateUri = new Uri(StudioUpdates.Repository) };
        var check = new Button { Content = Ui.Text("Проверить обновления") };
        var release = new HyperlinkButton { Content = Ui.Text("Открыть релиз"), IsVisible = false };
        var message = Label(Ui.Text("Проверка по запросу через GitHub Releases."), 14);
        var actions = Row(release, check);
        var row = SettingRowContent(Ui.Text("Обновления"), actions, message);
        CancellationTokenSource? pending = null;
        row.DetachedFromVisualTree += (_, _) => pending?.Cancel();
        check.Click += async (_, _) =>
        {
            if (pending != null) return;
            using var cancel = new CancellationTokenSource();
            pending = cancel;
            check.IsEnabled = false;
            release.IsVisible = false;
            message.Text = Ui.Text("Проверяем обновления…");
            try
            {
                var result = await StudioUpdates.Check(UpdateClient, cancel.Token);
                if (cancel.IsCancellationRequested) return;
                message.Text = result.Message;
                release.Content = Ui.Text(result.Package == null ? "Открыть релиз" : "Скачать обновление");
                release.NavigateUri = result.Package ?? result.Release;
                release.IsVisible = result.Release != null;
            }
            finally
            {
                pending = null;
                check.IsEnabled = true;
            }
        };
        Card(Label(Ui.Text("О приложении"), 19), SettingRow("Skopka Studio", project, details), row);
    }
}
