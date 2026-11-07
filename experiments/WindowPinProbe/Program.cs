using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class Program
{
    static void Main()
    {
        var token = Guid.NewGuid().ToString("N");
        var own = CreateWindowEx(0, "STATIC", "StudySub 控制窗 [" + token + "]", 0xcf0000, 0, 0, 300, 100, 0, 0, 0, 0);
        var other = CreateWindowEx(0, "STATIC", "Synthetic unrelated window", 0xcf0000, 0, 0, 300, 100, 0, 0, 0, 0);
        if (own == 0 || other == 0) throw new Exception("Could not create synthetic windows");
        var checks = 0;
        void Check(bool condition) { checks++; if (!condition) throw new Exception("Check " + checks); }
        try
        {
            using (var production = new BrowserWindowPin())
            {
                try { production.Set(token, true); throw new Exception("Non-browser owner accepted"); }
                catch (InvalidOperationException) { checks++; }
            }
            using (var pin = new BrowserWindowPin(p => p.Id == Environment.ProcessId))
            {
                try { pin.Set("invalid", true); throw new Exception("Invalid capability accepted"); }
                catch (InvalidDataException) { checks++; }
                Check(pin.Set(token, true) && BrowserWindowPin.IsTopmost(own));
                Check(!BrowserWindowPin.IsTopmost(other));
                Check(!pin.Set(token, false) && !BrowserWindowPin.IsTopmost(own));
                Check(pin.Set(token, true));
            }
            Check(!BrowserWindowPin.IsTopmost(own));
            using (var pin = new BrowserWindowPin(p => p.Id == Environment.ProcessId))
            {
                try { pin.Set(Guid.NewGuid().ToString("N"), true); throw new Exception("Wrong window capability accepted"); }
                catch (InvalidOperationException) { checks++; }
            }
            Console.WriteLine(JsonSerializer.Serialize(new { checks, pinUnpinVerified = true, exitRestoreVerified = true, unrelatedWindowUntouched = true, browserOwnerCheck = true, audioOpened = false }));
        }
        finally { DestroyWindow(own); DestroyWindow(other); }
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(int exStyle, string className, string title, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
}
