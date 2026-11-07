// Bounded, user-authorized default-output priming experiment. No audio access.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace StudySub.AudioProbe
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class DeviceEnumerator { }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal interface IDevices
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr args, out IntPtr result);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out int state);
    }
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    internal class PolicyClient { }
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal delegate int SetDefault(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string device, int role);

    public static class EndpointRetentionGuard
    {
        private static string Get(int role)
        {
            IDevices devices = (IDevices)new DeviceEnumerator();
            IDevice device = null;
            IntPtr id = IntPtr.Zero;
            try
            {
                Marshal.ThrowExceptionForHR(devices.GetDefaultAudioEndpoint(0, role, out device));
                Marshal.ThrowExceptionForHR(device.GetId(out id));
                return Marshal.PtrToStringUni(id);
            }
            finally
            {
                if (id != IntPtr.Zero) Marshal.FreeCoTaskMem(id);
                if (device != null) Marshal.FinalReleaseComObject(device);
                Marshal.FinalReleaseComObject(devices);
            }
        }
        public static string[] Snapshot()
        {
            return new string[] { Get(0), Get(1), Get(2) };
        }
        private static void Set(string id, int role)
        {
            object client = Activator.CreateInstance(typeof(PolicyClient));
            IntPtr unknown = Marshal.GetIUnknownForObject(client), policy = IntPtr.Zero;
            Guid iid = new Guid("f8679f50-850a-41cf-9c72-430f290290c8");
            try
            {
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out policy));
                IntPtr address = Marshal.ReadIntPtr(Marshal.ReadIntPtr(policy), 13 * IntPtr.Size);
                SetDefault setter = Marshal.GetDelegateForFunctionPointer<SetDefault>(address);
                Marshal.ThrowExceptionForHR(setter(policy, id, role));
            }
            finally
            {
                if (policy != IntPtr.Zero) Marshal.Release(policy);
                Marshal.Release(unknown);
                Marshal.FinalReleaseComObject(client);
            }
        }
        private static void ValidateId(string id)
        {
            if (!Regex.IsMatch(id ?? "", @"^\{0\.0\.0\.00000000\}\.\{[0-9a-fA-F-]{36}\}$"))
                throw new ArgumentException("Unexpected playback endpoint ID");
        }
        public static string[] Prime(string physical, string cable, string snapshotPath, string releasePath, int seconds)
        {
            ValidateId(physical); ValidateId(cable);
            if (physical == cable || seconds < 1 || seconds > 180)
                throw new ArgumentException("Invalid distinct endpoints or time bound");
            if (File.Exists(releasePath)) throw new IOException("Release signal already exists");
            string[] before = Snapshot();
            if (before[0] != physical || before[1] != physical)
                throw new InvalidOperationException("Console/Multimedia must still use the expected physical output");
            // Fail before changing settings if the original snapshot cannot be saved.
            using (var file = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(file))
            {
                writer.WriteLine("Console=" + before[0]);
                writer.WriteLine("Multimedia=" + before[1]);
                writer.WriteLine("Communications=" + before[2]);
            }
            try
            {
                Set(cable, 0); Set(cable, 1);
                if (Get(0) != cable || Get(1) != cable) throw new InvalidOperationException("Temporary route did not apply");
                Console.WriteLine("CABLE_PRIMED: waiting for manual caption readiness; maximum " + seconds + " seconds.");
                long deadline = Environment.TickCount64 + seconds * 1000L;
                while (!File.Exists(releasePath) && Environment.TickCount64 < deadline) Thread.Sleep(200);
                Console.WriteLine(File.Exists(releasePath) ? "Release signal received; restoring output." : "Wait expired; restoring output.");
            }
            finally
            {
                Exception first = null;
                // Restore both changed roles even if one restoration fails. Do not
                // overwrite a different output the user chose during the experiment.
                for (int role = 0; role < 2; role++)
                {
                    try { if (Get(role) == cable) Set(before[role], role); }
                    catch (Exception error) { if (first == null) first = error; }
                }
                if (first != null) throw new InvalidOperationException("Output restoration needs attention", first);
            }
            string[] after = Snapshot();
            for (int role = 0; role < 3; role++)
                if (after[role] != before[role]) throw new InvalidOperationException("A default role differs from its snapshot; stop the test");
            Console.WriteLine("ALL_PLAYBACK_ROLES_RESTORED");
            return after;
        }
    }
}
