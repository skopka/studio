using System.Net;
using System.Security.Cryptography;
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
    internal static readonly string? PlatformInstaller = InstallerName();
    internal static readonly string? Installer = File.Exists(Path.Combine(AppContext.BaseDirectory, "studio.install"))
        ? PlatformInstaller : null;
    private static string? InstallerName()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "";
        var rid = $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        return rid switch
        {
            "win-x64" or "win-arm64" => $"Skopka-Studio-{rid}-Setup.exe",
            "linux-x64" or "linux-arm64" => $"Skopka-Studio-{rid}.deb",
            "osx-x64" or "osx-arm64" => $"Skopka-Studio-{rid}.pkg",
            _ => null
        };
    }

    internal sealed record Result(string Message, Uri? Release = null, Uri? Package = null, string? Digest = null, bool IsError = false);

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
            string? digest = null;
            if (installer != null && item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var n) ||
                        n.GetString() != installer || !asset.TryGetProperty("state", out var state) ||
                        state.GetString() != "uploaded") continue;
                    package = new Uri($"{Repository}/releases/download/{tag}/{installer}");
                    if (asset.TryGetProperty("digest", out var hash) && hash.ValueKind == JsonValueKind.String &&
                        hash.GetString() is { Length: 71 } text && text.StartsWith("sha256:", StringComparison.Ordinal) &&
                        text[7..].All(char.IsAsciiHexDigit)) digest = text[7..];
                    break;
                }
            }
            found = new(string.Format(Ui.Text("Доступна версия {0}."), tag.TrimStart('v','V')),
                new Uri($"{Repository}/releases/tag/{tag}"), package, digest);
        }
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0)
            return new(Ui.Text("Нет публичного релиза. Возможно, репозиторий пока закрыт."), IsError: true);
        return found ?? new(Ui.Text(valid ? "Более новых версий нет." : "Не удалось определить версию релиза по тегу GitHub."), IsError: !valid);
    }

    // Use the canonical download URL from Select and allow only GitHub's HTTPS asset redirect.
    internal static async Task Download(HttpClient client, Result update, string destination, CancellationToken token,
        Action<int>? progress = null)
    {
        if (update.Package is not { } address || update.Digest is not { Length: 64 } digest ||
            !address.AbsoluteUri.StartsWith(Repository + "/releases/download/", StringComparison.Ordinal))
            throw new InvalidDataException();
        if (File.Exists(destination)) throw new IOException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        for (int pass = 0; pass <= 1; pass++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("Skopka-Studio/" + Current.ToString(3));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (pass == 0 && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect &&
                response.Headers.Location is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
                    Host: "release-assets.githubusercontent.com", UserInfo: "" } redirect)
            {
                address = redirect;
                continue;
            }

            const long maximum = 512L * 1024 * 1024;
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > maximum or 0)
                throw new InvalidDataException();
            await using var source = await response.Content.ReadAsStreamAsync(limit.Token);
            var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, $".studio-{Guid.NewGuid():N}.part");
            var file = AtomicFile.CreatePrivate(temp);
            try
            {
                await using (file)
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[81920];
                    long total = 0;
                    int count, previousPercent = -1;
                    while ((count = await source.ReadAsync(buffer, limit.Token)) > 0)
                    {
                        if ((total += count) > maximum) throw new InvalidDataException();
                        hash.AppendData(buffer, 0, count);
                        await file.WriteAsync(buffer.AsMemory(0, count), limit.Token);
                        if (response.Content.Headers.ContentLength is > 0 and { } length)
                        {
                            var percent = (int)Math.Min(100, total * 100 / length);
                            if (percent != previousPercent) progress?.Invoke(previousPercent = percent);
                        }
                    }
                    if (total == 0 || response.Content.Headers.ContentLength is { } size && total != size ||
                        !Convert.ToHexString(hash.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException();
                }
                limit.Token.ThrowIfCancellationRequested();
                File.Move(temp, destination, overwrite: false);
            }
            finally { File.Delete(temp); }
            return;
        }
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
                return new(Ui.Text("Нет публичного релиза. Возможно, репозиторий пока закрыт."), IsError: true);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
                return new(Ui.Text("GitHub ограничил доступ. Повторите проверку позже."), IsError: true);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return Select(json.RootElement, DisplayVersion, Installer);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return new(Ui.Text("Не удалось проверить обновления. Попробуйте позже."), IsError: true);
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
        var message = Label(Ui.Text("Studio проверяет обновления при запуске через GitHub Releases."), 14);
        var row = SettingRowContent(Ui.Text("Обновления"), check, message);
        CancellationTokenSource? pending = null;
        row.DetachedFromVisualTree += (_, _) => pending?.Cancel();
        check.Click += async (_, _) =>
        {
            if (pending != null) return;
            startupCheck?.Cancel();
            using var cancel = new CancellationTokenSource();
            pending = cancel;
            check.IsEnabled = false;
            SetMessage(message, Ui.Text("Проверяем обновления…"));
            try
            {
                var result = await StudioUpdates.Check(UpdateClient, cancel.Token);
                if (cancel.IsCancellationRequested) return;
                SetMessage(message, result.Message, result.IsError);
                if (result.Release == null || result.IsError) return;
                if (CanInstall(result) && HasPendingUpdateEdits())
                {
                    SetMessage(message, Ui.Text("Сохраните изменения перед установкой обновления."), error: true);
                    return;
                }
                await PresentUpdate(result);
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
