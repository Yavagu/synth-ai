using System.Windows;
using System.Windows.Threading;
using Synth.UI;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int exit = 0;
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            exit = 1;
            e.Handled = true;
            app.Shutdown();
        };
        app.Startup += (_, _) =>
        {
            var guide = new SetupTutorial();
            var window = new Window
            {
                Content = guide, Width = 500, Height = 200, Left = -10000, Top = -10000,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
            };
            guide.ShowExtension(@"C:\Synth\extension");
            window.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            int phase = 0;
            timer.Tick += (_, _) =>
            {
                if (phase++ == 0) guide.ShowMicrophone("ChatGPT");
                else if (phase == 2) guide.ShowMicrophone("Gemini");
                else
                {
                    timer.Stop();
                    guide.Visibility = Visibility.Collapsed;
                    window.Close();
                    Console.WriteLine("Setup tutorial animation smoke test passed.");
                    app.Shutdown();
                }
            };
            timer.Start();
        };
        app.Run();
        return exit;
    }
}
