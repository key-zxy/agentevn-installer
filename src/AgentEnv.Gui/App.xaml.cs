using System;
using System.IO;
using System.Linq;
using System.Windows;

namespace AgentEnv;

public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        CliBridge.CleanupWorker();
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--smoke-test"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
                window.Show();
                await window.Initialization;
                window.UpdateLayout();
                var local = Array.IndexOf(e.Args, "--expect-local-agent");
                var countAt = Array.IndexOf(e.Args, "--expect-bundled-count");
                var expectedCount = countAt >= 0 && countAt + 1 < e.Args.Length &&
                    int.TryParse(e.Args[countAt+1], out var n) ? n : (int?)null;
                window.VerifyCapabilityLayout(local >= 0 && local + 1 < e.Args.Length ? e.Args[local+1] : null, expectedCount);
                if (e.Args.Contains("--exercise-cli")) await window.VerifyCliBridgeAsync();
                window.Close();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "smoke-error.txt"), ex.ToString()); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Shutdown(1);
            }
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }
}
