using System.Runtime.InteropServices;

namespace StudySub.AudioProbe;

// Read-only Core Audio API. The production controller cannot change system defaults.
internal static class EndpointReader
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerator { }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    interface IDevices
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr args, out IntPtr result);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId(out IntPtr id);
    }
    static string Get(int role)
    {
        var devices = (IDevices)new Enumerator();
        IDevice? device = null; IntPtr id = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(devices.GetDefaultAudioEndpoint(0, role, out device));
            Marshal.ThrowExceptionForHR(device.GetId(out id));
            return Marshal.PtrToStringUni(id) ?? throw new InvalidOperationException("Missing default output ID");
        }
        finally
        {
            if (id != IntPtr.Zero) Marshal.FreeCoTaskMem(id);
            if (device is not null) Marshal.FinalReleaseComObject(device);
            Marshal.FinalReleaseComObject(devices);
        }
    }
    public static string[] Snapshot() => new[] { Get(0), Get(1), Get(2) };
}
