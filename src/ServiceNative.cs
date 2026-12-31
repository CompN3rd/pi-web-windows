using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Only the two fixed SERVICE_WIN32_OWN_PROCESS definitions use these SCM handles.
internal static class ServiceNative
{
    internal const uint Connect = 1, Create = 2;
    internal const uint QueryConfig = 1, QueryStatus = 4, Start = 16, Stop = 32, All = 0xf01ff;
    internal const uint OwnProcess = 16, Automatic = 2, NoChange = 0xffffffff;
    internal const uint Stopped = 1, Starting = 2, Stopping = 3, Running = 4;
    internal const uint StopControl = 1, InterrogateControl = 4, ShutdownControl = 5;
    internal const int NotFound = 1060, NotActive = 1062, AlreadyRunning = 1056;

    internal sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        internal uint Type, State, Accepted, Error, SpecificError, Checkpoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessStatus
    {
        internal Status Service;
        internal int ProcessId, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Definition
    {
        internal uint Type, StartType, ErrorControl;
        internal IntPtr Command, Group;
        internal uint Tag;
        internal IntPtr Dependencies, Account, DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FailureActions
    {
        internal uint ResetSeconds;
        internal IntPtr RebootMessage, Command;
        internal uint Count;
        internal IntPtr Actions;
    }

    internal delegate void MainCallback(uint argc, IntPtr argv);
    internal delegate uint ControlCallback(uint control, uint eventType, IntPtr data, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Entry
    {
        internal string? Name;
        internal MainCallback? Main;
    }

    internal static Win32Exception Error(string action, int? code = null)
    {
        int number = code ?? Marshal.GetLastWin32Error();
        return new Win32Exception(number, $"{action}: {new Win32Exception(number).Message} ({number})");
    }

    const string Advapi = "advapi32.dll";
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern Handle OpenSCManager(string? machine, string? database, uint access);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern Handle OpenService(Handle manager, string name, uint access);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern Handle CreateService(Handle manager, string name, string display, uint access,
        uint type, uint start, uint error, string command, string? group, IntPtr tag,
        string? dependencies, string account, IntPtr password);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool ChangeServiceConfig(Handle service, uint type, uint start, uint error,
        string? command, string? group, IntPtr tag, string? dependencies, string account, IntPtr password, string? display);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool ChangeServiceConfig2(Handle service, uint level, ref FailureActions actions);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool QueryServiceConfig(Handle service, IntPtr buffer, uint size, out uint required);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool SetServiceObjectSecurity(Handle service, uint information, byte[] descriptor);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool QueryServiceStatus(Handle service, out Status status);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool QueryServiceStatusEx(Handle service, int level, out ProcessStatus status, int size, out int required);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool StartService(Handle service, uint count, IntPtr arguments);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool ControlService(Handle service, uint control, out Status status);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool DeleteService(Handle service);
    [DllImport(Advapi)]
    static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool StartServiceCtrlDispatcher([In] Entry[] table);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr RegisterServiceCtrlHandlerEx(string name, ControlCallback callback, IntPtr context);
    [DllImport(Advapi, SetLastError = true)]
    internal static extern bool SetServiceStatus(IntPtr handle, ref Status status);
}
