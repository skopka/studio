#if WINDOWS
using Windows.Security.Credentials.UI;
#endif

namespace Skopka.Studio;

internal static class WindowsHello
{
    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    public static string Name => OperatingSystem.IsMacOS() ? "Touch ID" : "Windows Hello";
#if WINDOWS
    public static async Task<string?> UnavailableReason()
    {
        try
        {
            return await UserConsentVerifier.CheckAvailabilityAsync() switch
            {
                UserConsentVerifierAvailability.Available => null,
                UserConsentVerifierAvailability.DisabledByPolicy => Ui.Text("Windows Hello отключён политикой организации."),
                UserConsentVerifierAvailability.NotConfiguredForUser => Ui.Text("Настройте Windows Hello в параметрах входа Windows."),
                UserConsentVerifierAvailability.DeviceBusy => Ui.Text("Устройство Windows Hello занято."),
                _ => Ui.Text("Windows Hello недоступен на этом устройстве.")
            };
        }
        catch (Exception) { return Ui.Text("Не удалось получить состояние Windows Hello."); }
    }

    public static async Task Verify(nint window, string message)
    {
        if (window == 0) throw new InvalidOperationException(Ui.Text("Не удалось открыть окно Windows Hello."));
        var unavailable = await UnavailableReason();
        if (unavailable != null) throw new InvalidOperationException(unavailable);
        var result = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(window, message);
        if (result != UserConsentVerificationResult.Verified)
            throw new InvalidOperationException(Ui.Text("Windows Hello не подтвердил вход."));
    }
#else
    public static async Task<string?> UnavailableReason()
    {
        if (!OperatingSystem.IsMacOS()) return Ui.Text("Windows Hello доступен только на Windows.");
        return await Task.Run(() => MacSecurity.studio_touch(null)) == 1 ? null : Ui.Text("Touch ID недоступен.");
    }

    public static async Task Verify(nint window, string message)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (await Task.Run(() => MacSecurity.studio_touch(message)) != 1)
            throw new InvalidOperationException(Ui.Text("Touch ID не подтвердил вход."));
    }
#endif
}
