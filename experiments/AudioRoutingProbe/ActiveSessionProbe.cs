// Read-only Core Audio session metadata. Does not open a recording stream.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace StudySub.AudioProbe
{
    public static class ActiveSessionProbe
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerator { }
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumDevices(IntPtr self, int flow, int states, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Count(IntPtr self, out uint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Item(IntPtr self, uint index, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Activate(IntPtr self, ref Guid iid, int context, IntPtr parameters, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Sessions(IntPtr self, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Value(IntPtr self, out uint value);
        static T Call<T>(IntPtr self, int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), slot * IntPtr.Size));
        static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
        public static uint[] Read()
        {
            object instance = new Enumerator();
            IntPtr unknown = Marshal.GetIUnknownForObject(instance), devices = IntPtr.Zero, collection = IntPtr.Zero;
            var result = new HashSet<uint>();
            try
            {
                var iid = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
                Check(Marshal.QueryInterface(unknown, in iid, out devices));
                Check(Call<EnumDevices>(devices, 3)(devices, 0, 1, out collection));
                Check(Call<Count>(collection, 3)(collection, out uint count));
                for (uint index = 0; index < count; index++)
                {
                    IntPtr device = IntPtr.Zero, manager = IntPtr.Zero, sessions = IntPtr.Zero;
                    try
                    {
                        Check(Call<Item>(collection, 4)(collection, index, out device));
                        iid = new Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f");
                        Check(Call<Activate>(device, 3)(device, ref iid, 23, IntPtr.Zero, out manager));
                        Check(Call<Sessions>(manager, 5)(manager, out sessions));
                        Check(Call<Count>(sessions, 3)(sessions, out uint total));
                        for (uint n = 0; n < total; n++)
                        {
                            IntPtr control = IntPtr.Zero, extended = IntPtr.Zero;
                            try
                            {
                                Check(Call<Item>(sessions, 4)(sessions, n, out control));
                                Check(Call<Value>(control, 3)(control, out uint state));
                                if (state != 1) continue;
                                iid = new Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d");
                                Check(Marshal.QueryInterface(control, in iid, out extended));
                                Check(Call<Value>(extended, 14)(extended, out uint pid));
                                if (pid != 0) result.Add(pid);
                            }
                            finally { if (extended != IntPtr.Zero) Marshal.Release(extended); if (control != IntPtr.Zero) Marshal.Release(control); }
                        }
                    }
                    finally
                    {
                        if (sessions != IntPtr.Zero) Marshal.Release(sessions);
                        if (manager != IntPtr.Zero) Marshal.Release(manager);
                        if (device != IntPtr.Zero) Marshal.Release(device);
                    }
                }
            }
            finally
            {
                if (collection != IntPtr.Zero) Marshal.Release(collection);
                if (devices != IntPtr.Zero) Marshal.Release(devices);
                Marshal.Release(unknown); Marshal.FinalReleaseComObject(instance);
            }
            var values = new uint[result.Count]; result.CopyTo(values); return values;
        }
    }
}
