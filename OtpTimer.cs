using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private void AddOtpTimer(TextBox value, StackPanel buttons, Guid id, Guid? revision)
    {
        value.Text = "";
        value.FontSize = 18;
        value.FontWeight = FontWeight.SemiBold;
        value.MinHeight = 40;
        value.TextWrapping = TextWrapping.NoWrap;
        var track = new Ellipse { StrokeThickness = 2 };
        var arc = new Arc { StartAngle = -90, StrokeThickness = 2.5, StrokeLineCap = PenLineCap.Round };
        var seconds = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        Paint(track, Shape.StrokeProperty, "Line");
        Paint(arc, Shape.StrokeProperty, "AccentInk");
        Paint(seconds, TextBlock.ForegroundProperty, "AccentInk");
        var ring = new Grid { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0), Children = { track, arc, seconds } };
        AutomationProperties.SetName(seconds, Ui.Text("До смены кода, с"));
        ToolTip.SetTip(ring, Ui.Text("До смены кода, с"));
        buttons.Children.Add(ring);

        long previous = -1;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        void Clear()
        {
            previous = -1;
            value.Text = seconds.Text = "";
            arc.SweepAngle = 0;
        }
        void Refresh()
        {
            if (!manager.IsOpen || pendingSystemLock || !value.IsEffectivelyVisible || WindowState == WindowState.Minimized)
            {
                if (previous != -1) Clear();
                return;
            }
            // Read the vault only at rollover. Wall time also handles sleep and clock changes.
            var now = Totp.At(DateTimeOffset.UtcNow);
            if (now.Counter != previous)
            {
                try { value.Text = manager.OtpCode(id, revision, now.Counter); }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or
                    KeyNotFoundException or System.Security.Cryptography.CryptographicException)
                {
                    Clear();
                    timer.Stop();
                    SetStatus(Ui.Text("Не удалось получить код OTP."), error: true);
                    return;
                }
                previous = now.Counter;
            }
            seconds.Text = now.Seconds.ToString();
            arc.SweepAngle = now.Sweep;
        }
        timer.Tick += (_, _) => Refresh();
        value.AttachedToVisualTree += (_, _) => { timer.Start(); Refresh(); };
        value.DetachedFromVisualTree += (_, _) => { timer.Stop(); Clear(); };
    }
}
