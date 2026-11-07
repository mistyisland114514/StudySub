using System.Security.Principal;
using System.IO;

namespace StudySub.Captions;

internal enum BrowserKind { Edge, Chrome }

internal static class NativeHostRegistration
{
    private static string RegistrationKey(BrowserKind browser) => browser switch
    {
        BrowserKind.Edge => @"Software\Microsoft\Edge\NativeMessagingHosts\com.studysub.captions",
        BrowserKind.Chrome => @"Software\Google\Chrome\NativeMessagingHosts\com.studysub.captions",
        _ => throw new ArgumentOutOfRangeException(nameof(browser))
    };

    public static string? ReadCurrentManifest(BrowserKind browser = BrowserKind.Edge)
    {
        var subkey = WindowsIdentity.GetCurrent().User!.Value + @"\" + RegistrationKey(browser);
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator")
            ?? throw new InvalidOperationException("Windows 注册服务不可用，无法核对现有连接。");
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic service = locator.ConnectServer(".", "root\\default");
        dynamic provider = service.Get("StdRegProv");
        dynamic input = provider.Methods_.Item("GetStringValue").InParameters.SpawnInstance_();
        input.Properties_.Item("hDefKey").Value = 2147483651d;
        input.Properties_.Item("sSubKeyName").Value = subkey;
        input.Properties_.Item("sValueName").Value = "";
        dynamic result = provider.ExecMethod_("GetStringValue", input);
        var code = Convert.ToUInt32(result.Properties_.Item("ReturnValue").Value);
        if (code == 2) return null;
        if (code != 0) throw new InvalidOperationException("无法核对当前用户的现有浏览器登记，错误码 " + code);
        return (string?)result.Properties_.Item("sValue").Value;
    }
    // Developer/app packaging can redirect HKCU writes. Use the independent
    // Windows registry provider against this exact user's hive and read back.
    // This never writes machine-level registration or browser policies.
    public static void RegisterAndVerify(string manifest, BrowserKind browser = BrowserKind.Edge)
    {
        var registrationKey = RegistrationKey(browser);
        var subkey = WindowsIdentity.GetCurrent().User!.Value + @"\" + registrationKey;
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator")
            ?? throw new InvalidOperationException("Windows 注册服务不可用。");
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic service = locator.ConnectServer(".", "root\\default");
        dynamic provider = service.Get("StdRegProv");
        object Invoke(string method, string? value = null)
        {
            dynamic input = provider.Methods_.Item(method).InParameters.SpawnInstance_();
            // SWbemObject properties must be accessed through Properties_,
            // rather than CLR dynamic property setters. VT_R8 preserves uint32.
            input.Properties_.Item("hDefKey").Value = 2147483651d;
            input.Properties_.Item("sSubKeyName").Value = subkey;
            if (method != "CreateKey") input.Properties_.Item("sValueName").Value = "";
            if (method == "SetStringValue") input.Properties_.Item("sValue").Value = value!;
            dynamic result = provider.ExecMethod_(method, input);
            var code = Convert.ToUInt32(result.Properties_.Item("ReturnValue").Value);
            if (code != 0) throw new InvalidOperationException("Windows 注册验证失败：" + method + "，错误码" + code);
            return result;
        }
        Invoke("CreateKey"); Invoke("SetStringValue", manifest);
        dynamic readback = Invoke("GetStringValue");
        if (!string.Equals((string?)readback.Properties_.Item("sValue").Value, manifest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("独立 Windows 注册服务读回的路径不一致，未确认注册成功。");
        // Keep the calling process's redirected view in sync as well.
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
            registrationKey);
        key.SetValue("", manifest, Microsoft.Win32.RegistryValueKind.String);
    }

    public static string ExplainCurrentBrowserRegistration(string expectedHostPath)
    {
        try
        {
            using var edgeKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistrationKey(BrowserKind.Edge));
            using var chromeKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistrationKey(BrowserKind.Chrome));
            var manifestPath = edgeKey?.GetValue("") as string ?? chromeKey?.GetValue("") as string;
            if (string.IsNullOrWhiteSpace(manifestPath))
                return "当前 Windows 用户尚未登记 StudySub 浏览器本机组件。请在“音源与组件”中点击“准备本机连接”。";
            if (!File.Exists(manifestPath))
                return "浏览器登记的本机组件清单已不存在。请从当前桌面程序重新准备本机连接。";

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            var registeredHost = root.TryGetProperty("path", out var pathElement) ? pathElement.GetString() : null;
            var extensionOrigin = root.TryGetProperty("allowed_origins", out var origins) && origins.ValueKind == System.Text.Json.JsonValueKind.Array && origins.GetArrayLength() > 0
                ? origins[0].GetString() : null;
            var expected = Path.GetFullPath(expectedHostPath);
            if (string.IsNullOrWhiteSpace(registeredHost) || !File.Exists(registeredHost))
                return "浏览器登记清单里的本机组件程序不存在。请从当前桌面程序重新准备本机连接。";
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(registeredHost), expected))
                return $"发现浏览器仍登记到另一份桌面程序。登记目标：{registeredHost}；当前运行目录：{expected}。请从当前程序重新准备本机连接，然后完全退出并重开浏览器。";
            return $"登记路径与当前桌面程序一致（扩展：{extensionOrigin ?? "未读到扩展 ID"}），但尚未建立控制通道。请确认所用浏览器已启用扩展，在普通网页点击 StudySub 工具栏图标打开面板，再回桌面点“刷新标签页”。刚注册后请完全重开浏览器。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            return "读取当前用户的浏览器登记信息失败。请打开“首次使用说明”，并从当前桌面程序重新核对本机连接。";
        }
    }
}
