using System.Windows;
using System.Windows.Controls;

namespace StudySub.Captions;

public partial class TranslationSettingsWindow : Window
{
    private readonly TranslationSettingsStore _store;
    private readonly TranslationSettings _original;
    public TranslationSettings? Saved { get; private set; }
    public string SavedKey { get; private set; } = "";
    public TranslationSettingsWindow(TranslationSettingsStore store)
    {
        InitializeComponent(); _store = store; ThemeService.BindSelector(ThemeSelector, this);
        try { _original = store.Load(); }
        catch { _original = new(); ResultText.Text = "原设置无法读取，请重新填写。"; }
        EndpointBox.Text = _original.Endpoint; ModelBox.Text = _original.Model;
        IdleMinutesBox.Text = _original.IdleStopMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProviderBox.SelectedIndex = _original.Provider == "compatible" ? 1 : 0;
        Loaded += (_, _) => { SaveButton.Focus(); SettingsScroller.ScrollToTop(); Activate(); };
        try
        {
            var manifest = System.IO.Path.Combine(AppContext.BaseDirectory, "com.studysub.captions.json");
            if (System.IO.File.Exists(manifest))
            {
                using var json = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(manifest));
                var origin = json.RootElement.GetProperty("allowed_origins")[0].GetString() ?? "";
                var match = System.Text.RegularExpressions.Regex.Match(origin, "^chrome-extension://([a-p]{32})/$");
                if (match.Success) ExtensionIdBox.Text = match.Groups[1].Value;
            }
        }
        catch (Exception) { /* Initial configuration can start with an empty ID. */ }
    }
    private async void RegisterExtensionClick(object sender, RoutedEventArgs e)
    {
        var id = ExtensionIdBox.Text.Trim();
        var exe = System.IO.Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe");
        try
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-p]{32}$")) throw new InvalidOperationException("请粘贴浏览器扩展管理页中32位的 StudySub ID。");
            if (!System.IO.File.Exists(exe)) throw new InvalidOperationException("本机组件文件不完整，请解压完整组件目录后重试。");
        }
        catch (Exception error)
        {
            NativeRegistrationStatus.Text = "注册未完成：" + error.Message;
            MessageBox.Show(this, error.Message, "StudySub 本机组件注册", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"将为当前 Windows 用户的 Edge 和 Chrome 注册 StudySub 本机组件，并允许扩展 ID：\n{id}\n\n此操作不会验证扩展是否已成功连接。是否继续？",
            "确认注册浏览器扩展", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        RegisterExtensionButton.IsEnabled = false;
        ExtensionIdBox.IsEnabled = false;
        NativeRegistrationStatus.Text = "正在注册当前用户的 Edge 与 Chrome 本机组件…";
        await System.Windows.Threading.Dispatcher.Yield();
        try
        {
            await Task.Run(() =>
            {
            var manifest = System.IO.Path.Combine(AppContext.BaseDirectory, "com.studysub.captions.json");
            var json = System.Text.Json.JsonSerializer.Serialize(new { name = "com.studysub.captions", description = "StudySub captions companion", path = exe, type = "stdio", allowed_origins = new[] { "chrome-extension://" + id + "/" } });
            System.IO.File.WriteAllText(manifest, json, new System.Text.UTF8Encoding(false));
            NativeHostRegistration.RegisterAndVerify(manifest, BrowserKind.Edge);
            NativeHostRegistration.RegisterAndVerify(manifest, BrowserKind.Chrome);
            });
            NativeRegistrationStatus.Text = "注册成功：已验证当前用户的 Edge 与 Chrome 注册项。请回到所用浏览器的扩展管理页重新加载 StudySub，再检查连接。此提示不代表扩展已经连通。";
            MessageBox.Show(this,
                "StudySub 本机组件已为 Edge 与 Chrome 注册。\n\n请在所用浏览器重新加载 StudySub 扩展，再检查本地连接。",
                "注册成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error)
        {
            NativeRegistrationStatus.Text = "注册未完成：" + error.Message;
            MessageBox.Show(this, "StudySub 本机组件注册未完成：\n" + error.Message, "注册失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RegisterExtensionButton.IsEnabled = true;
            ExtensionIdBox.IsEnabled = true;
        }
    }
    private void SetupClick(object sender, RoutedEventArgs e) => new SetupWindow { Owner = this }.ShowDialog();
    private void OpenRecognitionLanguageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            ResultText.Text = "请在 Windows 字幕齿轮菜单选择与音频一致的识别语言；完成后返回本窗口。";
        }
        catch (Exception error) { ResultText.Text = "无法打开 Windows 字幕，请按 Win + Ctrl + L。" + error.Message; }
    }
    private void ProviderChanged(object sender, SelectionChangedEventArgs e)
    { if (ApiPanel is not null) ApiPanel.IsEnabled = ProviderBox.SelectedIndex == 1; }
    private (TranslationSettings Settings, string Key) Draft()
    {
        if (!int.TryParse(IdleMinutesBox.Text.Trim(), out var idleMinutes) || idleMinutes is < 0 or > 1440)
            throw new InvalidOperationException("无新字幕自动停止时间请输入 0 至 1440 的整数；0 表示关闭。");
        var settings = new TranslationSettings(ProviderBox.SelectedIndex == 1 ? "compatible" : "google", EndpointBox.Text.Trim(), ModelBox.Text.Trim(), idleMinutes);
        settings.Validate();
        var key = KeyBox.Password.Trim();
        if (settings.Provider == "google") return (settings, "");
        if (key.Length == 0)
        {
            if (!string.Equals(settings.Endpoint, _original.Endpoint, StringComparison.Ordinal))
                throw new InvalidOperationException("更换接口地址时，请重新输入该服务的密钥。");
            key = _store.ReadKey();
        }
        if (key.Length == 0) throw new InvalidOperationException("请输入 API 密钥。");
        return (settings, key);
    }
    private void SaveClick(object sender, RoutedEventArgs e)
    {
        try { var draft = Draft(); _store.Save(draft.Settings, draft.Key); Saved = draft.Settings; SavedKey = draft.Key; DialogResult = true; }
        catch (Exception error) { ResultText.Text = error.Message; }
    }
    private async void TestClick(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = SaveButton.IsEnabled = false;
        try
        {
            var draft = Draft(); using var service = new TranslationService(); service.Configure(draft.Settings, draft.Key);
            ResultText.Text = "正在测试固定短句…";
            var result = await service.TranslateAsync("A neural network learns patterns from training data.", "zh-CN", CancellationToken.None);
            // Provider output is untrusted; never display a response that echoes the key.
            var safe = draft.Key.Length > 0 ? result.Replace(draft.Key, "[密钥已隐藏]") : result;
            ResultText.Text = "连接成功：" + safe[..Math.Min(80, safe.Length)];
        }
        catch (Exception error) { ResultText.Text = error.Message; }
        finally { TestButton.IsEnabled = SaveButton.IsEnabled = true; }
    }
    private void ForgetClick(object sender, RoutedEventArgs e)
    { try { _store.ForgetKey(); KeyBox.Clear(); ResultText.Text = "已删除本机保存的密钥。使用 API 前须重新填写并保存。"; }
        catch { ResultText.Text = "清除失败，请检查设置文件是否可写。"; } }
}
