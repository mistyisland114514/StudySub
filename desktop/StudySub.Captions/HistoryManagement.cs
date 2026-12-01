using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow
{
    private void HistorySearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (SessionBox?.ItemsSource is null) return;
        var query = HistorySearch.Text.Trim();
        System.Windows.Data.CollectionViewSource.GetDefaultView(SessionBox.ItemsSource).Filter =
            value => value is CaptionSession session && (query.Length == 0 || session.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        RefreshSessionSummary();
    }
    private void RefreshSessionSummary()
    {
        if (SessionSummary is null) return;
        SessionSummary.Text = Selected is { } session
            ? $"共 {_sessions.Count} 次翻译 · 当前开始：{session.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · 结束：{(session.EndedAt is { } end ? end.ToLocalTime().ToString("HH:mm:ss") : "尚无结束时间")}\n{session.SourceLabel} · {session.Records.Count} 条 · 编号 {session.Id[..Math.Min(8, session.Id.Length)]}"
            : $"共 {_sessions.Count} 次翻译。可按名称或日期筛选，再选择一次翻译进行编辑、删除或导出。";
    }
    private bool? _historyHeaderCollapsed;
    private void UpdateCourseControlsVisibility()
    {
        if (CourseControls is null || WorkspaceHeading is null || MainTabs is null) return;
        var history = ReferenceEquals(MainTabs.SelectedItem, HistoryTab);
        WorkspaceHeading.Visibility = history && _historyHeaderCollapsed == true ? Visibility.Collapsed : Visibility.Visible;
        CourseControls.Visibility = _historyOnly || history && (_historyHeaderCollapsed == true || _historyHeaderCollapsed is null && !_running && !_starting) ? Visibility.Collapsed : Visibility.Visible;
        if (HistoryHeaderToggle is not null)
        {
            HistoryHeaderToggle.Content = _historyHeaderCollapsed == true ? "显示上方区域" : "收起上方区域";
            HistoryHeaderToggle.ToolTip = _historyHeaderCollapsed == true ? "显示实时翻译标题和声音来源" : "收起实时翻译标题与声音来源，扩大历史记录显示空间";
        }
    }
    private void ToggleHistoryHeaderClick(object sender, RoutedEventArgs e)
    {
        _historyHeaderCollapsed = _historyHeaderCollapsed != true;
        UpdateCourseControlsVisibility();
    }
    private void MainTabChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, MainTabs)) UpdateCourseControlsVisibility();
    }
    private string? _historySetupError;
    private string HistoryPreferencePath => Path.Combine(_paths.ConfigDirectory, "history-location.json");
    private SessionStore LoadHistoryStore()
    {
        try
        {
            var path = _paths.DataDirectory;
            if (File.Exists(HistoryPreferencePath))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(HistoryPreferencePath));
                path = json.RootElement.GetProperty("Directory").GetString() ?? throw new InvalidDataException("历史目录设置无效。");
                if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("历史目录必须是完整路径。");
            }
            return new SessionStore(Path.GetFullPath(path));
        }
        catch (Exception error)
        {
            _historySetupError = "历史目录无法打开，请在历史管理页重新选择：" + error.Message;
            StatusText.Text = _historySetupError;
            return new SessionStore(_paths.DataDirectory);
        }
    }
    private bool HistoryReady(bool chooseDirectory = false)
    {
        if (_running || _starting || _stopping || _pumping) { StatusText.Text = "请先停止翻译并等待补译完成，再管理历史。"; return false; }
        if (_historySetupError is not null && !chooseDirectory) { StatusText.Text = _historySetupError; return false; }
        HistoryGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true);
        HistoryGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        return true;
    }
    private void RefreshHistoryLocation()
    {
        HistoryLocationText.Text = _historySetupError ?? "历史保存位置：" + _store.DirectoryPath;
    }
    private void SaveHistoryClick(object sender, RoutedEventArgs e)
    {
        if (!HistoryReady() || Selected is null) return;
        try
        {
            if (string.IsNullOrWhiteSpace(HistoryTitleBox.Text)) throw new InvalidOperationException("请输入翻译名称。");
            Selected.Title = HistoryTitleBox.Text.Trim(); _store.Save(Selected);
            SessionBox.Items.Refresh(); StatusText.Text = "翻译名称和字幕修改已保存。";
        }
        catch (Exception error) { StatusText.Text = error.Message; }
    }
    private void DeleteHistoryClick(object sender, RoutedEventArgs e)
    {
        if (!HistoryReady() || Selected is null) return;
        var selected = Selected;
        if (MessageBox.Show(this, $"将“{selected.Title}”移到历史目录的“已删除”文件夹？可用“恢复最近删除”找回。", "删除翻译记录", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            _store.Archive(selected); _sessions.Remove(selected); if (_active == selected) _active = null;
            if (_sessions.Count > 0) SessionBox.SelectedIndex = 0;
            StatusText.Text = "记录已移到“已删除”目录，可恢复。需要释放空间时，可打开该目录自行清理。";
        }
        catch (Exception error) { StatusText.Text = "删除失败，记录已保留：" + error.Message; }
    }
    private void RestoreHistoryClick(object sender, RoutedEventArgs e)
    {
        if (!HistoryReady()) return;
        try { var session = _store.RestoreLatest(); _sessions.Insert(0, session); SessionBox.SelectedItem = session; StatusText.Text = "已恢复最近删除的记录。"; }
        catch (Exception error) { StatusText.Text = "恢复未完成：" + error.Message; }
    }
    private void OpenHistoryFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            if (Selected is not null && File.Exists(_store.FilePath(Selected))) start.Arguments = "/select,\"" + _store.FilePath(Selected) + "\"";
            else start.ArgumentList.Add(_store.DirectoryPath);
            System.Diagnostics.Process.Start(start);
        }
        catch (Exception error) { StatusText.Text = "目录无法打开：" + error.Message; }
    }
    private void ChooseHistoryFolderClick(object sender, RoutedEventArgs e)
    {
        if (!HistoryReady(chooseDirectory: true)) return;
        var dialog = new OpenFolderDialog { Title = "选择历史保存目录（也可选择旧版的 data 文件夹载入记录）", InitialDirectory = _store.DirectoryPath };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var path = Path.GetFullPath(dialog.FolderName);
            if (string.Equals(path.TrimEnd('\\'), _store.DirectoryPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && _historySetupError is null) return;
            var destination = new SessionStore(path);
            var choice = MessageBox.Show(this, "是否将当前目录的翻译记录复制到新目录？\n\n是：复制后切换，旧目录保留。\n否：仅切换并载入新目录原有记录。\n取消：不切换。\n\n“已删除”目录不会复制。", "选择历史目录", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes)
            {
                if (_historySetupError is not null) throw new InvalidOperationException("原目录不可用，请选择仅切换；原记录会留在原位置。");
                foreach (var session in _sessions) _store.Save(session);
                _store.CopyTo(destination);
            }
            // Verify destination is writable before remembering it.
            var probe = Path.Combine(path, ".studysub-write-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { } File.Delete(probe);
            var loaded = destination.Load(message => StatusText.Text = message).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPreferencePath)!);
            File.WriteAllText(HistoryPreferencePath + ".tmp", JsonSerializer.Serialize(new { Directory = path }), Encoding.UTF8);
            File.Move(HistoryPreferencePath + ".tmp", HistoryPreferencePath, true);
            _store = destination; _active = null; _sessions.Clear();
            foreach (var session in loaded.OrderByDescending(s => s.StartedAt)) _sessions.Add(session);
            SessionBox.SelectedIndex = _sessions.Count > 0 ? 0 : -1;
            _historySetupError = null; RefreshHistoryLocation();
            StatusText.Text = "历史目录已切换；以后新翻译保存到这里，旧目录没有删除。";
        }
        catch (Exception error) { StatusText.Text = "切换未完成，仍使用原历史目录：" + error.Message; }
    }
}
