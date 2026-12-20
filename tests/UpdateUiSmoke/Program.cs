using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Synth.UI;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        _ = new Application();
        using var window = new MainWindow();
        var button = (Button)window.FindName("UpdateButton");
        var ring = (Path)window.FindName("UpdateRing");
        var logo = (Image)window.FindName("SidebarLogo");
        Check(logo.Source is BitmapSource { PixelWidth: >= 800, PixelHeight: >= 800 },
            "Sidebar should use the high-resolution supplied logo.");
        var method = typeof(MainWindow).GetMethod("ShowUpdateProgress", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("Update progress renderer is missing.");

        method.Invoke(window, [0.5, true]);
        Check(ring.Data is StreamGeometry, "Half progress must use an arc.");
        Check(button.ToolTip?.ToString()?.Contains("50") == true, "Half progress must describe its percentage.");
        method.Invoke(window, [null, true]);
        Check(((RotateTransform)ring.RenderTransform).HasAnimatedProperties, "Unknown length must animate.");
        method.Invoke(window, [1.0, false]);
        Check(ring.Data is EllipseGeometry, "Completed progress must show a full ring.");
        Check(!((RotateTransform)ring.RenderTransform).HasAnimatedProperties, "Completed ring must stop animating.");
        Check(button.ToolTip?.ToString()?.Contains("downloaded", StringComparison.OrdinalIgnoreCase) == true,
            "Completed update should be announced.");
        Console.WriteLine("Update UI smoke tests passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
