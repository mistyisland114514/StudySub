using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class BrowserWindowPin : IDisposable
{
    private readonly Func<Process, bool> _allowed;
    private nint _window;
    private string? _title;
    private int _pid;
    private long _created;
    private bool _original;
    internal BrowserWindowPin(Func<Process, bool>? allowed = null) => _allowed = allowed ?? (p =>
        p.SessionId == Process.GetCurrentProcess().SessionId && p.ProcessName is "msedge" or "chrome");
    internal bool Set(string token, bool enabled)
    {
        if (!Guid.TryParseExact(token, "N", out _)) throw new InvalidDataException("无效浮窗标识。");
        var title = "StudySub 控制窗 [" + token + "]";
        if (_window != 0 && _title != title) throw new InvalidOperationException("本连接已绑定另一个浮窗。");
        nint found = 0;
        EnumWindows((h, _) =>
        {
            if (!Matches(h, title)) return true;
            GetWindowThreadProcessId(h, out var id);
            try { using var process = Process.GetProcessById((int)id); if (_allowed(process)) found = h; }
            catch (ArgumentException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            return found == 0;
        }, 0);
        if (found == 0) throw new InvalidOperationException("没有找到本次浏览器浮窗，请重新打开浮窗后重试。");
        if (_window == 0)
        {
            _window = found; _title = title; GetWindowThreadProcessId(found, out var id); _pid = (int)id;
            using var process = Process.GetProcessById(_pid); _created = process.StartTime.ToUniversalTime().ToFileTimeUtc();
            _original = IsTopmost(found);
        }
        if (!SameWindow()) throw new InvalidOperationException("原浮窗已关闭，请重新打开。");
        if (!SetWindowPos(_window, enabled ? new nint(-1) : new nint(-2), 0, 0, 0, 0, 0x13))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (IsTopmost(_window) != enabled) throw new InvalidOperationException("置顶状态未生效。");
        return enabled;
    }
    private bool SameWindow()
    {
        if (_window == 0 || _title is null || !Matches(_window, _title)) return false;
        GetWindowThreadProcessId(_window, out var id); if (id != _pid) return false;
        try { using var process = Process.GetProcessById(_pid); return process.StartTime.ToUniversalTime().ToFileTimeUtc() == _created; }
        catch (ArgumentException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }
    internal static bool IsTopmost(nint window) => (GetWindowLong(window, -20) & 8) != 0;
    private static bool Matches(nint window, string title)
    {
        var buffer = new StringBuilder(512); GetWindowText(window, buffer, buffer.Capacity);
        var text = buffer.ToString();
        return text == title || text.StartsWith(title + " - ", StringComparison.Ordinal) || text.StartsWith(title + " — ", StringComparison.Ordinal);
    }
    public void Dispose()
    {
        if (SameWindow()) SetWindowPos(_window, _original ? new nint(-1) : new nint(-2), 0, 0, 0, 0, 0x13);
        _window = 0;
    }
    private delegate bool EnumProc(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
}
