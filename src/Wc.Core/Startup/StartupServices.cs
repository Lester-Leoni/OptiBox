using System.ComponentModel;
using System.Runtime.InteropServices;
using Wc.Core.Primitives;

namespace Wc.Core.Startup;

// Service control manager: query the accessible Win32 services, not drivers.
// Native enumeration can silently omit services without SERVICE_QUERY_STATUS.
internal static class StartupServices
{
    private const uint Enumerate = 4, Win32Services = 0x30, AllStates = 3;
    private const int MoreData = 234, PageSize = 256 * 1024, ConfigSize = 8192;

    [StructLayout(LayoutKind.Sequential)]
    private struct Record
    {
        public nint Name, Display;
        public ServiceNative.SERVICE_STATUS Status;
        public uint ProcessId, Flags;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(nint scm, int level, uint type, uint state, nint buffer,
        uint size, out uint bytesNeeded, out uint returned, ref uint resume, nint group);

    internal static void Read(StartupInventory.Reader reader)
    {
        var scm = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect | Enumerate);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int size = Marshal.SizeOf<Record>();
            var buffer = Marshal.AllocHGlobal(PageSize);
            try
            {
                uint resume = 0;
                for (int page = 0; page < 64; page++)
                {
                    reader.Check();
                    var previous = resume;
                    bool done = EnumServicesStatusExW(scm, 0, Win32Services, AllStates,
                        buffer, PageSize, out _, out uint count, ref resume, IntPtr.Zero);
                    var error = Marshal.GetLastWin32Error();
                    if (!done && error != MoreData) throw new Win32Exception(error);
                    if (count > PageSize / size) throw new InvalidDataException();
                    for (int i = 0; i < count; i++)
                    {
                        var entry = Marshal.PtrToStructure<Record>(buffer + i * size);
                        reader.TryRead(() => Inspect(scm, entry, reader));
                    }
                    if (done) return;
                    if (previous == resume || resume == 0 || count == 0) break;
                }
                reader.Skip();
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ServiceNative.CloseServiceHandle(scm); }
    }

    private static void Inspect(nint scm, Record row, StartupInventory.Reader reader)
    {
        var key = Marshal.PtrToStringUni(row.Name);
        if (string.IsNullOrEmpty(key)) throw new InvalidDataException();
        var handle = ServiceNative.OpenServiceW(scm, key, ServiceNative.ServiceQueryConfig);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var config = Marshal.AllocHGlobal(ConfigSize);
            try
            {
                if (!ServiceNative.QueryServiceConfigW(handle, config, ConfigSize, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var value = Marshal.PtrToStructure<ServiceNative.QUERY_SERVICE_CONFIG>(config);
                if (Build(key, Marshal.PtrToStringUni(row.Display), value.dwServiceType, value.dwStartType,
                    row.Status.dwCurrentState, Marshal.PtrToStringUni(value.lpBinaryPathName)) is { } item)
                    reader.Add(item);
            }
            finally { Marshal.FreeHGlobal(config); }
        }
        finally { ServiceNative.CloseServiceHandle(handle); }
    }

    internal static StartupItem? Build(string key, string? label, uint type, uint start, uint state, string? binary)
    {
        if ((type & Win32Services) == 0 || start != (uint)ServiceStartType.Automatic) return null;
        return new(StartupOrigin.Service, string.IsNullOrWhiteSpace(label) ? key : label, key,
            StartupInventory.ImageOnly(binary), StartupWhen.ServiceStart, StartupReach.Machine,
            StartupSetting.Automatic, state switch
            {
                ServiceNative.ServiceRunning => StartupObserved.Running,
                ServiceNative.ServiceStopped => StartupObserved.Stopped, _ => StartupObserved.Unknown
            });
    }
}
