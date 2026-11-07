using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StudySub.Captions.Core;

public sealed record AudioSessionProcess(int Pid, long Created, string Name, bool Active);

/// <summary>Enumerates audio-session owners, including windowless player processes. Never captures audio.</summary>
public static class AudioSessionInventory
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static IReadOnlyList<AudioSessionProcess> Read()
    {
        var result = new Dictionary<int, AudioSessionProcess>();
        object? root = null; Devices? devices = null;
        try
        {
            root = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!);
            ((Enumerator)root!).EnumAudioEndpoints(0, 1, out devices);
            devices.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                Device? device = null; object? manager = null; Sessions? sessions = null;
                try
                {
                    devices.Item(i, out device);
                    var id = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
                    device.Activate(ref id, 23, IntPtr.Zero, out manager);
                    ((Manager)manager).GetSessionEnumerator(out sessions);
                    sessions.GetCount(out var n);
                    for (var j = 0; j < n; j++)
                    {
                        Control? control = null;
                        try
                        {
                            sessions.GetSession(j, out control);
                            control.GetState(out var state);
                            control.GetProcessId(out var pid);
                            if (pid == 0 || state == 2) continue;
                            using var process = Process.GetProcessById((int)pid);
                            if (process.HasExited || process.ProcessName.StartsWith("StudySub", StringComparison.OrdinalIgnoreCase) || process.ProcessName == "LiveCaptions") continue;
                            var entry = new AudioSessionProcess(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), process.ProcessName, state == 1);
                            if (!result.TryGetValue(entry.Pid, out var previous) || entry.Active || !previous.Active) result[entry.Pid] = entry;
                        }
                        catch (Exception e) when (e is COMException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        finally { Release(control); }
                    }
                }
                finally { Release(sessions); Release(manager); Release(device); }
            }
        }
        finally { Release(devices); Release(root); }
        return result.Values.OrderByDescending(p => p.Active).ThenBy(p => p.Name).ToArray();
    }
    static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Enumerator { void EnumAudioEndpoints(int flow, uint mask, out Devices devices); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Devices { void GetCount(out uint count); void Item(uint index, out Device device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Device { void Activate(ref Guid id, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object value); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Manager
    {
        void GetAudioSessionControl(IntPtr id, uint flags, out IntPtr value);
        void GetSimpleAudioVolume(IntPtr id, uint flags, out IntPtr value);
        void GetSessionEnumerator(out Sessions sessions);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Sessions { void GetCount(out int count); void GetSession(int index, out Control control); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Control
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr value); void SetDisplayName(IntPtr value, IntPtr context);
        void GetIconPath(out IntPtr value); void SetIconPath(IntPtr value, IntPtr context);
        void GetGroupingParam(out Guid value); void SetGroupingParam(ref Guid value, IntPtr context);
        void RegisterAudioSessionNotification(IntPtr value); void UnregisterAudioSessionNotification(IntPtr value);
        void GetSessionIdentifier(out IntPtr value); void GetSessionInstanceIdentifier(out IntPtr value);
        void GetProcessId(out uint pid);
    }
}
