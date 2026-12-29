using System;
using System.IO;
using System.Linq;
using System.Windows;

namespace AgentEnv;

public partial class App : Application
{
    internal static string OriginDirectory =>
        Environment.GetEnvironmentVariable("AGENTENV_ORIGIN_DIR") is { Length: > 0 } dir
            ? dir : AppContext.BaseDirectory;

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
                var clientPreview = e.Args.Contains("--snapshot-client-page");
                var commonExpanded = e.Args.Contains("--snapshot-common-expanded");
                var dependencyPreview = e.Args.Contains("--snapshot-dependency-card");
                var commonPreview = commonExpanded || dependencyPreview || e.Args.Contains("--snapshot-common-page");
                var domainAlternate = e.Args.Contains("--snapshot-domain-alternate");
                var domainPreview = domainAlternate || e.Args.Contains("--snapshot-domain-page");
                var optionalExpanded = e.Args.Contains("--snapshot-optional-expanded");
                var optionalPreview = optionalExpanded || e.Args.Contains("--snapshot-optional-page");
                var conflictPreview = e.Args.Contains("--snapshot-review-conflict");
                var reviewPreview = conflictPreview || e.Args.Contains("--snapshot-review-page");
                var progressPreview = e.Args.Contains("--snapshot-progress-page");
                var resultState = e.Args.Contains("--snapshot-result-failed") ? "failed" :
                    e.Args.Contains("--snapshot-result-partial") ? "partial" :
                    e.Args.Contains("--snapshot-result-page") ? "complete" : null;
                if ((clientPreview || commonPreview || domainPreview || optionalPreview || reviewPreview || progressPreview || resultState != null || e.Args.Contains("--snapshot-role-page")) && window.Content is FrameworkElement page)
                {
                    if (clientPreview) window.ShowClientPageForPreview();
                    if (dependencyPreview) window.ShowDependencyCardForPreview();
                    else if (commonPreview) window.ShowCommonPageForPreview(commonExpanded);
                    if (domainPreview) window.ShowDomainPageForPreview(domainAlternate);
                    if (optionalPreview) window.ShowOptionalPageForPreview(optionalExpanded);
                    if (reviewPreview) window.ShowReviewPageForPreview(conflictPreview);
                    if (progressPreview) window.ShowProgressPageForPreview();
                    if (resultState != null) window.ShowResultPageForPreview(resultState);
                    window.UpdateLayout();
                    var image = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)Math.Ceiling(page.ActualWidth), (int)Math.Ceiling(page.ActualHeight), 96, 96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    image.Render(page);
                    var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(OriginDirectory, progressPreview ? "progress-page.png" : resultState != null ? $"result-{resultState}.png" : conflictPreview ? "review-conflict.png" : reviewPreview ? "review-page.png" : optionalExpanded ? "optional-expanded.png" : optionalPreview ? "optional-page.png" : domainAlternate ? "domain-alternate.png" : domainPreview ? "domain-page.png" : dependencyPreview ? "dependency-card.png" : commonExpanded ? "common-expanded.png" : commonPreview ? "common-page.png" : clientPreview ? "client-page.png" : "role-page.png"));
                    png.Save(file);
                }
                var local = Array.IndexOf(e.Args, "--expect-local-agent");
                var countAt = Array.IndexOf(e.Args, "--expect-bundled-count");
                var expectedCount = countAt >= 0 && countAt + 1 < e.Args.Length &&
                    int.TryParse(e.Args[countAt+1], out var n) ? n : (int?)null;
                if (!e.Args.Contains("--exercise-two-step") && !clientPreview && !commonPreview && !domainPreview && !optionalPreview && !reviewPreview && !progressPreview && resultState == null) window.VerifyCapabilityLayout(local >= 0 && local + 1 < e.Args.Length ? e.Args[local+1] : null, expectedCount);
                if (e.Args.Contains("--exercise-two-step")) await window.VerifyTwoStepAsync();
                if (e.Args.Contains("--exercise-cli")) await window.VerifyCliBridgeAsync();
                window.Close();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(OriginDirectory, "smoke-error.txt"), ex.ToString()); }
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
