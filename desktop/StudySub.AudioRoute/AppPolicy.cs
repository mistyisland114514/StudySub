using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed class AppPolicy : IDisposable
{
    [DllImport("combase.dll")] static extern int RoInitialize(uint mode);
    [DllImport("combase.dll")] static extern void RoUninitialize();
    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    static extern int WindowsCreateString(string text, uint length, out IntPtr value);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr value);
    [DllImport("combase.dll")] static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out uint length);
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ReadPreference(IntPtr self, uint pid, int flow, int role, out IntPtr endpoint);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int WritePreference(IntPtr self, uint pid, int flow, int role, IntPtr endpoint);
    readonly IntPtr factory;
    readonly bool initialized;

    static IntPtr HString(string? value)
    {
        if (value is null) return IntPtr.Zero;
        Marshal.ThrowExceptionForHR(WindowsCreateString(value, (uint)value.Length, out var result));
        return result;
    }
    public AppPolicy()
    {
        int hr = RoInitialize(1);
        // A host may already have initialized a different COM apartment.
        if (hr < 0 && hr != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(hr);
        initialized = hr >= 0;
        var name = HString("Windows.Media.Internal.AudioPolicyConfig");
        try
        {
            var iid = new Guid("ab3d4648-e242-459f-b02f-541c70306324");
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref iid, out factory));
        }
        catch { if (initialized) RoUninitialize(); throw; }
        finally { WindowsDeleteString(name); }
    }
    T Method<T>(int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), slot * IntPtr.Size));
    public string? Get(uint pid, int role)
    {
        IntPtr value = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Method<ReadPreference>(26)(factory, pid, 0, role, out value));
            if (value == IntPtr.Zero) return null;
            var chars = WindowsGetStringRawBuffer(value, out uint count);
            return Marshal.PtrToStringUni(chars, checked((int)count));
        }
        finally { WindowsDeleteString(value); }
    }
    public string?[] Snapshot(uint pid) => Enumerable.Range(0, 3).Select(role => Get(pid, role)).ToArray();
    // Only called with a live, owned Process handle by this experiment.
    public void Set(Process owned, int role, string? endpoint)
    {
        if (owned.HasExited) throw new InvalidOperationException("Owned worker exited before restoration");
        var value = HString(endpoint);
        try { Marshal.ThrowExceptionForHR(Method<WritePreference>(25)(factory, (uint)owned.Id, 0, role, value)); }
        finally { WindowsDeleteString(value); }
    }
    public void Dispose() { Marshal.Release(factory); if (initialized) RoUninitialize(); }
    public static string DevicePath(string endpoint)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(endpoint,
            @"^\{0\.0\.0\.00000000\}\.\{[0-9a-fA-F-]{36}\}$"))
            throw new ArgumentException("Expected playback endpoint ID");
        return @"\\?\SWD#MMDEVAPI#" + endpoint + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    }
}
