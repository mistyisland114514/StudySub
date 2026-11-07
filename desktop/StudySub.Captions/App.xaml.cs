using System.IO;
using System.Windows;
using StudySub.Captions.Core;
namespace StudySub.Captions;
public partial class App : Application
{
    private UserSessionLease? _runtimeInstanceLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        var uninstallCommit = e.Args.Length >= 1 && e.Args[0] == "--uninstall-commit";
        if (uninstallCommit)
        {
            base.OnStartup(e);
            try
            {
                var clearHistory = e.Args.Skip(1).SequenceEqual(new[] { "--clear-history" });
                UninstallMaintenance.Commit(RuntimePaths.Resolve(AppContext.BaseDirectory), clearHistory);
                Shutdown(0);
            }
            catch (Exception error)
            {
                MessageBox.Show("StudySub 无法安全完成所选数据清理，卸载将停止。\n\n" + error.Message,
                    "StudySub 卸载", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        var uninstallAssistant = e.Args.SequenceEqual(new[] { "--uninstall-assistant" });
        if (!uninstallAssistant)
            ThemeService.Initialize(RuntimePaths.Resolve(AppContext.BaseDirectory).ConfigDirectory);
        var historyOnly = e.Args.SequenceEqual(new[] { "--history-only" });
        if (IsPrimaryRuntimeLaunch(e.Args))
        {
            if (!UserSessionLease.TryAcquire("Local\\StudySub.CaptionRuntime", out _runtimeInstanceLease) || _runtimeInstanceLease is null)
            {
                base.OnStartup(e);
                try
                {
                    await ActivateExistingRuntimeAsync(!e.Args.SequenceEqual(new[] { "--runtime" }));
                    Shutdown(0);
                }
                catch (Exception error)
                {
                    MessageBox.Show("StudySub 已在启动或恢复中，但暂时无法连接到现有主面板。为避免重复捕获，本次启动已取消。\n\n" + error.Message,
                        "StudySub", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Shutdown(1);
                }
                return;
            }
        }
        CaptionStartupTrace.Write("onstartup-enter", new { argumentCount = e.Args.Length, historyOnly });
        DispatcherUnhandledException += (_, args) => { MessageBox.Show(args.Exception.GetBaseException().Message, "StudySub 提示"); args.Handled = true; if (MainWindow == null) Shutdown(1); };
        base.OnStartup(e);
        CaptionStartupTrace.Write("base-onstartup-complete", new { historyOnly });
        var setupSmoke = e.Args.SequenceEqual(new[] { "--setup-smoke" });
        var setupRequested = e.Args.Length >= 1 && e.Args[0] == "--setup";
        var setupFeature = e.Args.Length == 3 && e.Args[1] == "--feature" ? e.Args[2] : null;
        Window window;
        if (uninstallAssistant)
        {
            window = new UninstallAssistantWindow();
        }
        else if (setupRequested || setupSmoke)
        {
            CaptionStartupTrace.Write("setup-window-construction-begin", new { setupSmoke });
            window = new SetupWindow(setupSmoke, setupFeature);
            CaptionStartupTrace.Write("setup-window-construction-complete", new { setupSmoke });
        }
        else
        {
            CaptionStartupTrace.Write("main-window-construction-begin", new { historyOnly });
            window = new MainWindow();
            CaptionStartupTrace.Write("main-window-construction-complete", new { historyOnly });
        }
        MainWindow = window;
        window.Show();
        CaptionStartupTrace.Write("window-show-returned", new { historyOnly });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _runtimeInstanceLease?.Dispose();
        _runtimeInstanceLease = null;
        ThemeService.Shutdown();
        base.OnExit(e);
    }

    private static bool IsPrimaryRuntimeLaunch(string[] args) =>
        args.Length == 0 || args.SequenceEqual(new[] { "--runtime" }) ||
        args.SequenceEqual(new[] { "--synthetic-acceptance" }) ||
        args.SequenceEqual(new[] { "--synthetic-lifecycle-acceptance" });

    private static async Task ActivateExistingRuntimeAsync(bool showDashboard)
    {
        var paths = RuntimePaths.Resolve(AppContext.BaseDirectory);
        var descriptor = Path.Combine(paths.DataDirectory, "control", "session-coordinator.json");
        var expectedServer = Path.Combine(AppContext.BaseDirectory, "StudySub.Captions.exe");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        Exception? lastError = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var client = new SessionCoordinatorClient(descriptor, expectedServer);
                var result = await client.RequestAsync(showDashboard ? "show_dashboard" : "get_state", timeout: TimeSpan.FromSeconds(2));
                if (result.Ok) return;
                lastError = new InvalidOperationException(result.Error ?? "现有主面板未能响应。");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                          System.Text.Json.JsonException or OperationCanceledException or ArgumentException)
            { lastError = error; }
            await Task.Delay(250);
        }
        throw new TimeoutException("等待现有主面板连接超时。", lastError);
    }
}
