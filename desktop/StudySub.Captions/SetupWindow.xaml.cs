using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class SetupWindow : Window
{
    private const string TestExtensionId = "pfmhlicebompdlmienaicnfgbjhljkoj";
    private readonly bool _smokeMode;
    private RuntimePaths _paths;
    private readonly string _programDirectory;
    private readonly string? _localAppDataDirectory;
    private readonly AudioSourceKind _source;
    private CableOnboardingService _onboarding;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly CancellationTokenSource _windowClosed = new();
    private CancellationTokenSource? _downloadCancellation;
    private bool _packageVerified;
    private bool _cableMissingAndActionable;
    private bool _checking, _downloading, _installing, _checkingExtension;
    private bool _dataWritable, _cableInventorySucceeded, _cableInventorySkipped;
    private string CaptionPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
    private string RelayPath => Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
    private string RoutePath => Path.Combine(AppContext.BaseDirectory, "StudySub.AudioRoute.exe");

    public SetupWindow(bool smokeMode = false, string? feature = null)
    {
        _smokeMode = smokeMode;
        _source = feature?.ToLowerInvariant() switch
        {
            "application" => AudioSourceKind.Application,
            "microphone" => AudioSourceKind.Microphone,
            "browser-tab" => AudioSourceKind.BrowserTab,
            _ => AudioSourceKind.BrowserTab
        };
        var smokeProgram = smokeMode ? Environment.GetEnvironmentVariable("STUDYSUB_SETUP_SMOKE_PROGRAM") : null;
        var smokeLocalAppData = smokeMode ? Environment.GetEnvironmentVariable("STUDYSUB_SETUP_SMOKE_LOCALAPPDATA") : null;
        _programDirectory = string.IsNullOrWhiteSpace(smokeProgram) ? AppContext.BaseDirectory : smokeProgram;
        _localAppDataDirectory = string.IsNullOrWhiteSpace(smokeLocalAppData) ? null : smokeLocalAppData;
        _paths = RuntimePaths.Resolve(_programDirectory, _localAppDataDirectory);
        _onboarding = new CableOnboardingService(_paths, _programDirectory);
        InitializeComponent();
        ExtensionFolder.Text = Path.Combine(_programDirectory, "extension");
        ThemeService.BindSelector(ThemeSelector, this);
        DataPathBox.Text = _paths.DataDirectory;
        if (_smokeMode) { ShowInTaskbar = false; ShowActivated = false; Opacity = 0; }
        Closed += (_, _) => { _windowClosed.Cancel(); _downloadCancellation?.Cancel(); _onboarding.Dispose(); };
        Loaded += async (_, _) => await CheckAsync();
    }

    private async Task CheckAsync()
    {
        if (!await _checkGate.WaitAsync(0)) return;
        _checking = true; UpdateActionControls();
        try { await CheckCoreAsync(); }
        finally
        {
            _checking = false; UpdateActionControls();
            _checkGate.Release();
        }
    }

    private async Task CheckCoreAsync()
    {
        _dataWritable = _cableInventorySucceeded = _cableInventorySkipped = false;
        FeatureStatus.Text = "本次选择：" + (_source switch
        {
            AudioSourceKind.Application => "用于捕捉单个程序进程声音。",
            AudioSourceKind.Microphone => "用于捕捉麦克风声音。",
            AudioSourceKind.BrowserTab => "用于捕捉浏览器标签页声音。",
            _ => "用于捕捉默认系统整体声音。"
        });
        var version = Environment.OSVersion.Version;
        WindowsStatus.Text = version.Build >= 22621
            ? $"Windows 版本：{version}（满足 Windows 11 22H2 或更高版本的最低检查）。"
            : $"Windows 版本：{version}（未确认达到 Windows 11 22H2/build 22621 要求）。";
        CaptionStatus.Text = File.Exists(CaptionPath)
            ? $"Windows 实时字幕程序：已找到 {CaptionPath}。"
            : $"Windows 实时字幕程序：未找到 {CaptionPath}。";
        LanguageStatus.Text = "语言包：需用户确认。请点击打开 Windows 实时字幕，在设置中确认目标语音识别语言已下载并能正确显示原文。";

        var helperPresent = File.Exists(RelayPath) && File.Exists(RoutePath);
        HelperStatus.Text = !DependencyRequirements.RequiresCable(_source)
            ? "声音组件：默认系统整体声音无需安装 VB-CABLE。"
            : helperPresent
                ? "声音组件：已准备就绪，用于捕捉和转接所选声音。"
                : "声音组件：缺少必要文件，请修复 StudySub 安装。";
        HelperDetails.Text = helperPresent
            ? $"声音捕捉组件文件已找到：{RelayPath}；{RoutePath}。"
            : $"未找到：{RelayPath}；{RoutePath}。";
        const string cablePurpose = "VB-CABLE 用作虚拟音频转接设备。默认系统整体声音不需要它；单个程序、麦克风和浏览器标签页模式需要它。";
        CableDetails.Text = cablePurpose;
        CableStatus.Text = DependencyRequirements.RequiresCable(_source) ? "VB-CABLE：正在检查。" : "VB-CABLE：默认系统整体声音不需要安装。";

        DataPathStatus.Text = $"数据位置：{_paths.DataDirectory}（{(_paths.IsInstalledMode ? "安装模式" : "便携模式")}）";
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            var probe = Path.Combine(_paths.DataDirectory, ".setup-write-check-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(probe, "StudySub setup check");
            File.Delete(probe);
            _dataWritable = true;
            DataPathStatus.Text += "\n可写性：通过（临时探测文件已删除）。";
        }
        catch (Exception error) { DataPathStatus.Text += "\n可写性：失败 — " + error.Message; }

        var manifestPath = Path.Combine(AppContext.BaseDirectory, "com.studysub.captions.json");
        var manifestPresent = File.Exists(manifestPath);
        var hostPresent = File.Exists(Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe"));
        var extensionId = "未发现已保存 ID";
        if (manifestPresent)
        {
            try
            {
                using var json = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
                var origin = json.RootElement.GetProperty("allowed_origins")[0].GetString() ?? "";
                var match = System.Text.RegularExpressions.Regex.Match(origin, "^chrome-extension://([a-p]{32})/$");
                if (match.Success) extensionId = match.Groups[1].Value;
            }
            catch { extensionId = "组件清单存在但无法读取 ID"; }
        }
        ExtensionStatus.Text = $"本机组件：{(hostPresent ? "已找到" : "未找到")}；当前文件中的扩展 ID：{extensionId}。测试版固定 ID：{TestExtensionId}。\n文件存在不代表 Edge 或 Chrome 已连接。";

        try
        {
            var check = await _onboarding.CheckAsync(_source, _windowClosed.Token);
            _cableInventorySucceeded = DependencyRequirements.RequiresCable(_source) && check.CableFound.HasValue;
            _cableInventorySkipped = !DependencyRequirements.RequiresCable(_source) || !helperPresent;
            CableDetails.Text = check.InventoryMessage + Environment.NewLine + cablePurpose;
            _cableMissingAndActionable = DependencyRequirements.RequiresCable(_source) && helperPresent && check.CableFound == false &&
                check.Result.Missing.Any(item => item.Code == "vb-cable-playback");
            CablePackageStatus.Text = check.Result.Readiness switch
            {
                DependencyReadiness.Ready => "当前音源需要的组件已准备好。请再确认 Windows 实时字幕识别语言。",
                DependencyReadiness.NeedsSetup => "当前音源还需要完成组件准备，请按下方提示操作。",
                _ => "暂时无法确认组件状态。展开“查看声音组件详情”可查看原因。"
            };
            CableStatus.Text = _source == AudioSourceKind.SystemPlayback
                ? "VB-CABLE：默认系统整体声音不需要安装。"
                : check.CableFound == true ? "VB-CABLE：已安装并检测到。"
                : check.CableFound == false ? "VB-CABLE：尚未检测到。"
                : "VB-CABLE：状态暂时无法确认。";
            if (_source == AudioSourceKind.SystemPlayback)
                CablePackageStatus.Text = "系统整体声音不需要 VB-CABLE；语言包仍需你本人确认。";
            else if (check.CableFound == true)
                CablePackageStatus.Text = "已发现 VB-CABLE，不需要重新安装。";
            else if (check.CableFound is null)
                CablePackageStatus.Text = "设备状态未知。可重新检查或打开官网；不会把未知状态当成缺少驱动。";
            else if (!helperPresent)
                CablePackageStatus.Text = "音源 helper/controller 不完整，暂不能判断驱动是否缺失；请修复程序文件。";
            UpdateActionControls();
        }
        catch (OperationCanceledException) when (_windowClosed.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            _cableMissingAndActionable = false;
            CableStatus.Text = "VB-CABLE：检查失败。";
            CableDetails.Text = "详细错误：" + error.GetBaseException().Message + Environment.NewLine + cablePurpose;
            CablePackageStatus.Text = "检查未完成；请修复程序组件后重新检查。不会将未知状态当成缺少驱动。";
            UpdateActionControls();
        }
        if (_smokeMode)
        {
            var report = Environment.GetEnvironmentVariable("STUDYSUB_SETUP_SMOKE_OUTPUT");
            if (!string.IsNullOrWhiteSpace(report))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
                {
                    SetupWindowLoaded = true, RuntimeDataPath = _paths.DataDirectory,
                    InstalledMode = _paths.IsInstalledMode, LanguageRequiresUserConfirmation = true,
                    AudioCaptureStarted = false, RecoveryAttempted = false,
                    DataWritable = _dataWritable,
                    CableInventorySucceeded = _cableInventorySucceeded,
                    CableInventorySkipped = _cableInventorySkipped,
                    Windows = WindowsStatus.Text, LiveCaptions = CaptionStatus.Text,
                    Helper = HelperStatus.Text, CableInventory = CableStatus.Text, DataPath = DataPathStatus.Text,
                    Extension = ExtensionStatus.Text
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            Close();
        }
    }

    private async void RecheckClick(object sender, RoutedEventArgs e) => await CheckAsync();
    private async void PrepareExtensionClick(object sender, RoutedEventArgs e)
    {
        if (_checkingExtension) return;
        _checkingExtension = true; PrepareExtensionButton.IsEnabled = false; CheckExtensionButton.IsEnabled = false;
        ExtensionConnectionStatus.Text = "正在准备并验证本机连接，请稍候…";
        var exe = Path.Combine(_programDirectory, "StudySub.ExtensionHost.exe");
        var manifest = Path.Combine(_programDirectory, "com.studysub.captions.json");
        try
        {
            if (!File.Exists(exe) || !File.Exists(Path.Combine(ExtensionFolder.Text, "manifest.json"))) throw new InvalidOperationException("安装目录缺少本机组件或扩展文件，请修复安装。");
            var existing = await Task.Run(() => new[]
            {
                (Browser: BrowserKind.Edge, Path: NativeHostRegistration.ReadCurrentManifest(BrowserKind.Edge)),
                (Browser: BrowserKind.Chrome, Path: NativeHostRegistration.ReadCurrentManifest(BrowserKind.Chrome))
            });
            var conflicting = existing.Where(item => !string.IsNullOrWhiteSpace(item.Path) &&
                !string.Equals(Path.GetFullPath(item.Path), Path.GetFullPath(manifest), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (conflicting.Length > 0)
            {
                var oldPaths = string.Join("\n", conflicting.Select(item => $"{item.Browser}: {item.Path}"));
                var choice = MessageBox.Show(this, $"发现另一目录的本机连接：\n{oldPaths}\n\n切换到当前安装目录？\n{manifest}\n\n原目录将不再是默认连接。", "切换本机连接", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (choice != MessageBoxResult.Yes) { ExtensionConnectionStatus.Text = "保留原本机连接；当前安装尚未登记。"; return; }
            }
            var json = JsonSerializer.Serialize(new { name = "com.studysub.captions", description = "StudySub captions companion", path = exe, type = "stdio", allowed_origins = new[] { "chrome-extension://" + TestExtensionId + "/" } });
            await File.WriteAllTextAsync(manifest, json, new System.Text.UTF8Encoding(false));
            await Task.Run(() =>
            {
                NativeHostRegistration.RegisterAndVerify(manifest, BrowserKind.Edge);
                NativeHostRegistration.RegisterAndVerify(manifest, BrowserKind.Chrome);
            });
            ExtensionConnectionStatus.Text = "Edge 与 Chrome 的本机登记已验证。请在所用浏览器加载上方扩展文件夹，打开普通网页上的 StudySub 面板，再检查连接。";
            MessageBox.Show(this, "Edge 与 Chrome 本机连接已准备好。请在所用浏览器加载上方扩展文件夹，再点击“检查浏览器连接”。", "StudySub 连接准备成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) { ExtensionConnectionStatus.Text = "准备本机连接失败：" + error.GetBaseException().Message; }
        finally { _checkingExtension = false; PrepareExtensionButton.IsEnabled = true; CheckExtensionButton.IsEnabled = true; }
    }
    private void OpenExtensionManagementClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("msedge.exe", "edge://extensions") { UseShellExecute = true }); }
        catch { ExtensionConnectionStatus.Text = "无法打开 Edge，请在 Edge 地址栏输入 edge://extensions。"; }
    }
    private void OpenChromeExtensionManagementClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("chrome.exe", "chrome://extensions") { UseShellExecute = true }); }
        catch { ExtensionConnectionStatus.Text = "无法打开 Chrome，请在 Chrome 地址栏输入 chrome://extensions。"; }
    }
    private void CopyExtensionFolderClick(object sender, RoutedEventArgs e)
    {
        try { System.Windows.Clipboard.SetText(ExtensionFolder.Text); ExtensionConnectionStatus.Text = "扩展文件夹路径已复制；在 Edge 或 Chrome 的“加载解压缩的扩展”窗口粘贴。请保持此目录不移动。"; }
        catch (Exception error) { ExtensionConnectionStatus.Text = "复制失败：" + error.Message; }
    }
    private void OpenExtensionFolderClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(ExtensionFolder.Text) { UseShellExecute = true }); }
        catch (Exception error) { ExtensionConnectionStatus.Text = "无法打开文件夹：" + error.Message; }
    }
    private async void CheckExtensionConnectionClick(object sender, RoutedEventArgs e)
    {
        if (_checkingExtension) return;
        _checkingExtension = true; PrepareExtensionButton.IsEnabled = false; CheckExtensionButton.IsEnabled = false;
        try
        {
            ExtensionConnectionStatus.Text = "正在检查浏览器控制通道…";
            var client = new BrowserControlClient(_paths, _programDirectory);
            var connections = await client.DiscoverConnectionsAsync();
            if (connections.Count == 0) { ExtensionConnectionStatus.Text = "尚未发现当前安装的浏览器连接。请加载扩展并在普通网页打开 StudySub 面板后重试。"; return; }
            var verified = 0;
            var failures = new List<string>();
            foreach (var connection in connections)
            {
                try
                {
                    client.SelectConnection(connection.Generation);
                    var response = await client.RequestAsync("list_tabs");
                    if (!response.Ok) { failures.Add($"{connection.Label}：{response.Error}"); continue; }
                    var data = response.Data;
                    var id = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("extensionId", out var idElement) ? idElement.GetString() : null;
                    var version = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("extensionVersion", out var versionElement) ? versionElement.GetString() : null;
                    if (id == TestExtensionId && version == "0.4.6") verified++;
                    else failures.Add($"{connection.Label}：扩展 ID {id ?? "未知"}，版本 {version ?? "未知"}；请加载当前安装目录中的 0.4.6 扩展。");
                }
                catch (Exception error) { failures.Add($"{connection.Label}：{error.GetBaseException().Message}"); }
            }
            ExtensionConnectionStatus.Text = $"已验证 {verified}/{connections.Count} 个浏览器连接。" +
                (verified > 0 ? "控制通道可用；网页授权和声音依赖仍需单独完成。" : "") +
                (failures.Count > 0 ? "\n" + string.Join("\n", failures) : "");
        }
        catch (Exception error) { ExtensionConnectionStatus.Text = "浏览器连接检查未通过：" + error.GetBaseException().Message; }
        finally { _checkingExtension = false; PrepareExtensionButton.IsEnabled = true; CheckExtensionButton.IsEnabled = true; }
    }
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void ChooseDataPathClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 StudySub 用户数据文件夹",
            InitialDirectory = Directory.Exists(DataPathBox.Text) ? DataPathBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Multiselect = false
        };
        if (picker.ShowDialog(this) == true) DataPathBox.Text = picker.FolderName;
    }

    private async void SaveDataPathClick(object sender, RoutedEventArgs e)
    {
        try
        {
            RuntimePaths.SetConfiguredDataDirectory(_programDirectory, DataPathBox.Text, _localAppDataDirectory);
            _paths = RuntimePaths.Resolve(_programDirectory, _localAppDataDirectory);
            _onboarding.Dispose();
            _onboarding = new CableOnboardingService(_paths, _programDirectory);
            DataPathStatus.Text = "用户数据位置已保存：" + _paths.DataDirectory;
            DataPathNote.Text = "此安装将在下次启动时使用新位置；旧位置的数据不会自动移动。如果主程序仍开着，请先关闭并重新启动。";
            await CheckAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            DataPathStatus.Text = "未能保存数据位置：" + error.Message;
        }
    }
    private void OpenCaptionsClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(CaptionPath) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-closedcaptioning") { UseShellExecute = true }); }
    }
    private void OpenCablePageClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });

    private async void DownloadCableClick(object sender, RoutedEventArgs e)
    {
        if (_checking || _downloading || _installing || !_cableMissingAndActionable || _packageVerified) return;
        _downloading = true;
        _downloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowClosed.Token);
        UpdateActionControls();
        try
        {
            var progress = new Progress<string>(text => CablePackageStatus.Text = text);
            await _onboarding.DownloadAndVerifyAsync(progress, _downloadCancellation.Token);
            _packageVerified = true;
            InstallCableButton.IsEnabled = true;
        }
        catch (OperationCanceledException) when (_downloadCancellation.IsCancellationRequested)
        { CablePackageStatus.Text = "下载或验证已取消；未启动安装器。"; }
        catch (Exception error)
        { CablePackageStatus.Text = "下载或校验失败：" + error.GetBaseException().Message; }
        finally
        {
            _downloadCancellation.Dispose(); _downloadCancellation = null;
            _downloading = false; UpdateActionControls();
        }
    }

    private void CancelDownloadClick(object sender, RoutedEventArgs e) => _downloadCancellation?.Cancel();

    private async void InstallCableClick(object sender, RoutedEventArgs e)
    {
        if (_checking || _downloading || _installing || !_packageVerified || !_cableMissingAndActionable)
        { CablePackageStatus.Text = "请先检查所选音源；只有确认缺少 VB-CABLE 时才会启用安装入口。"; return; }
        var consent = MessageBox.Show(this,
            "将再次核对 ZIP、全部文件哈希和 VB-Audio 签名，然后由 Windows 显示权限确认并启动官方 VB-CABLE 安装程序。安装程序可能修改系统驱动；StudySub 不会静默安装、自动重启或更改默认设备。是否继续？",
            "确认启动 VB-CABLE 官方安装程序", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (consent != MessageBoxResult.Yes) return;
        _installing = true; UpdateActionControls();
        try
        {
            CablePackageStatus.Text = "正在再次核对缓存；随后会显示 Windows 权限确认。";
            var exitZero = await _onboarding.LaunchAfterExplicitConsentAsync(_windowClosed.Token);
            CablePackageStatus.Text = exitZero
                ? "官方安装程序已退出。正在重新枚举播放设备；发现设备不代表语言或字幕已就绪。"
                : "官方安装程序已退出（退出码非零）。正在重新枚举播放设备；请查看安装程序提示。";
            _installing = false;
            await CheckAsync();
        }
        catch (OperationCanceledException error)
        { CablePackageStatus.Text = error.Message; }
        catch (Exception error)
        { CablePackageStatus.Text = "没有完成安装程序启动或验证：" + error.GetBaseException().Message; }
        finally { _installing = false; UpdateActionControls(); }
    }

    private void UpdateActionControls()
    {
        if (DownloadCableButton is null) return;
        var busy = _checking || _downloading || _installing;
        RecheckButton.IsEnabled = !busy;
        DownloadCableButton.IsEnabled = !busy && _cableMissingAndActionable && !_packageVerified;
        InstallCableButton.IsEnabled = !busy && _cableMissingAndActionable && _packageVerified;
        CancelDownloadButton.IsEnabled = _downloading;
    }

    private void OpenCableLicenseClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://vb-audio.com/Services/licensing.htm") { UseShellExecute = true });
}
