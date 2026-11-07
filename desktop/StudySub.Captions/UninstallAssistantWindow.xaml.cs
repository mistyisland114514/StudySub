using System.Windows;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class UninstallAssistantWindow : Window
{
    private readonly RuntimePaths _paths;
    private readonly IReadOnlyList<UninstallHistoryPreview> _histories;
    private bool _historyClearAvailable;

    public UninstallAssistantWindow()
    {
        InitializeComponent();
        _paths = RuntimePaths.Resolve(AppContext.BaseDirectory);
        var blocker = UninstallMaintenance.CheckNoActivity(_paths, Environment.ProcessId);
        ActivityStatus.Text = blocker is null
            ? "未发现此安装仍在运行的字幕主程序、Native Host、伴随程序或音源控制器；捕获互斥锁当前可用。"
            : blocker;

        var hasLocation = UninstallMaintenance.TryGetHistoryDirectory(_paths, out var historyPath, out var locationError);
        _histories = hasLocation
            ? new[] { historyPath, _paths.DataDirectory }.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new UninstallHistoryPreview(path, UninstallHistoryPolicy.Inspect(path))).ToArray()
            : Array.Empty<UninstallHistoryPreview>();
        _historyClearAvailable = hasLocation && _histories.All(item => item.Inspection.SafeToInspect);
        ClearHistoryCheck.IsEnabled = _historyClearAvailable;
        HistoryStatus.Text = $"StudySub 数据文件夹：{_paths.DataDirectory}{Environment.NewLine}" + (!hasLocation
            ? $"历史位置设置无法安全读取（{locationError}）。历史将保留，清空选项不可用。"
            : string.Join(Environment.NewLine, _histories.Select(item => item.Inspection.SafeToInspect
                ? $"历史位置：{item.Path}\n可识别记录：{item.Inspection.RecognizedFiles} 个，约 {item.Inspection.RecognizedBytes:N0} 字节；其他项目 {item.Inspection.UnrecognizedEntries} 个会保留。"
                : $"历史位置：{item.Path}\n无法安全检查（{item.Inspection.Failure}）；历史将保留，清空选项不可用.")));

        var cable = UninstallMaintenance.InspectCableDriverIdentity();
        CableStatus.Text = cable.Message;
        RemoveCableCheck.IsChecked = false;
        RemoveCableCheck.IsEnabled = cable.CanOpenOfficialPack45;
        ContinueButton.IsEnabled = blocker is null;
    }

    private async void ContinueClick(object sender, RoutedEventArgs e)
    {
        var blocker = UninstallMaintenance.CheckNoActivity(_paths, Environment.ProcessId);
        if (blocker is not null)
        {
            ActivityStatus.Text = blocker;
            ContinueButton.IsEnabled = false;
            return;
        }
        if (ClearHistoryCheck.IsChecked == true &&
            (!_historyClearAvailable || _histories.Any(item => !UninstallHistoryPolicy.Inspect(item.Path).SafeToInspect)))
        {
            ErrorStatus.Text = "历史目录状态已变化，清空操作被取消。请重新运行卸载程序并再次检查。";
            ContinueButton.IsEnabled = false;
            return;
        }
        if (RemoveCableCheck.IsChecked == true)
        {
            var initialIdentity = await Task.Run(UninstallMaintenance.InspectCableDriverIdentity);
            CableStatus.Text = initialIdentity.Message;
            if (!initialIdentity.CanOpenOfficialPack45)
            {
                RemoveCableCheck.IsEnabled = false;
                ErrorStatus.Text = "设备驱动状态已变化，官方卸载入口关闭。请重新运行卸载程序再检查。";
                return;
            }
            var scope = initialIdentity.Devices.Count == 1 ? "1 个设备实例" : $"{initialIdentity.Devices.Count} 个设备实例";
            if (MessageBox.Show(this,
                $"已核实 {scope} 正在使用与官方 Pack45 完全相同的驱动文件（3.3.1.7）。该虚拟声卡可能被其他软件共用。下一步会从 VB-Audio 官方站点下载并核验安装器，再以可见窗口启动；你自行选择 Remove 和管理员确认。是否继续？",
                "确认打开 VB-CABLE 官方程序", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            ContinueButton.IsEnabled = false;
            ClearHistoryCheck.IsEnabled = false;
            RemoveCableCheck.IsEnabled = false;
            try
            {
                using var service = new CableOnboardingService(_paths);
                var progress = new Progress<string>(message => CableStatus.Text = message);
                await service.DownloadAndVerifyAsync(progress);
                var beforeLaunch = await Task.Run(UninstallMaintenance.InspectCableDriverIdentity);
                CableStatus.Text = beforeLaunch.Message;
                if (!beforeLaunch.CanOpenOfficialPack45)
                {
                    if (!AskToContinueWithoutCable("驱动状态在下载期间发生变化，StudySub 不会启动官方程序。")) return;
                    RemoveCableCheck.IsChecked = false;
                }
                else
                {
                    CableStatus.Text = "官方包及驱动绑定已复核。正在打开 VB-Audio 官方程序；请自行选择 Remove。";
                    var setupExitedSuccessfully = await service.LaunchAfterExplicitConsentAsync();
                    var afterSetup = await Task.Run(UninstallMaintenance.InspectCableDriverIdentity);
                    CableStatus.Text = afterSetup.Message;
                    if (setupExitedSuccessfully && afterSetup.State == CableDriverIdentityState.Absent)
                    {
                        MessageBox.Show(this,
                            "Windows 当前未再列出该标准 VB-CABLE 设备。若官方程序要求重启，请稍后自行重启；StudySub 不会自动重启。",
                            "设备状态已更新", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else if (!AskToContinueWithoutCable("官方程序已关闭，但 Windows 仍报告该驱动，或当前状态无法确认。程序退出码不能证明驱动已卸载。"))
                    {
                        return;
                    }
                    else
                    {
                        RemoveCableCheck.IsChecked = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (!AskToContinueWithoutCable("你取消了 Windows 管理员确认；StudySub 未确认驱动已卸载。")) return;
                RemoveCableCheck.IsChecked = false;
            }
            catch (Exception error)
            {
                if (!AskToContinueWithoutCable("无法启动并核验 VB-Audio 官方程序（" + error.GetType().Name + "）。")) return;
                RemoveCableCheck.IsChecked = false;
            }
            finally
            {
                ContinueButton.IsEnabled = true;
                ClearHistoryCheck.IsEnabled = _historyClearAvailable;
                RemoveCableCheck.IsEnabled = UninstallMaintenance.InspectCableDriverIdentity().CanOpenOfficialPack45;
            }
        }

        var result = 10 + (ClearHistoryCheck.IsChecked == true ? 1 : 0) + (RemoveCableCheck.IsChecked == true ? 2 : 0);
        Application.Current.Shutdown(result);
    }

    private bool AskToContinueWithoutCable(string reason) => MessageBox.Show(this,
        reason + "\n\n是否只卸载 StudySub，并保留/稍后自行处理 VB-CABLE？",
        "继续卸载 StudySub", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
}
