using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static ServiceNative;

internal static class ServiceSecurity
{
    static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Installer = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    internal static string Exe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "PI WEB Windows", "pi-web-windows.exe");
    static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PiWebWindows");
    internal static string ConfigPath => Path.Combine(Root, "service.json");

    internal static bool Elevated(WindowsIdentity identity) => identity.IsSystem || new WindowsPrincipal(identity).IsInRole(Admins);

    internal static SecurityIdentifier StandardUser(WindowsIdentity identity)
    {
        if (!GetTokenInformation(identity.AccessToken, 18, out int elevation, sizeof(int), out _))
            throw Error("Checking token elevation");
        // TokenElevationTypeLimited is a filtered administrator, not a standard account.
        if (identity.User is not { } sid || !sid.IsAccountSid() || Elevated(identity) || elevation == 3)
            throw new InvalidOperationException("Boot services require a standard user, not an administrator (even unelevated).");
        return sid;
    }

    internal static void VerifyMachineHost()
    {
        if (!LocalPath(Exe) || !string.Equals(Environment.ProcessPath, Exe, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Install the machine MSI under Program Files first.");
        var file = new FileInfo(Exe);
        var directory = file.Directory!;
        VerifyProtected(directory.Parent!, null);
        VerifyProtected(directory, null);
        VerifyProtected(file, null);
    }

    static bool LocalPath(string path) => Path.IsPathFullyQualified(path) && path[1] == ':' && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;

    static void VerifyProtected(FileSystemInfo item, SecurityIdentifier? reader)
    {
        // ProgramData permits creating directories. Pin the leaf itself against replacement while
        // checking its owner/DACL, even if a different user won the initial directory-creation race.
        using var pin = reader != null && item is DirectoryInfo
            ? CreateFile(item.FullName, 0x80, FileShare.Read, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero) // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            : null;
        if (pin?.IsInvalid == true) throw Error("Securing the ProgramData directory");
        item.Refresh();
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Refusing a redirected machine path: {item.FullName}");
        FileSystemSecurity acl = item is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        bool Trusted(SecurityIdentifier? sid) => sid == Admins || sid == SystemSid || sid == Installer;
        if (!Trusted(descriptor.Owner) || descriptor.DiscretionaryAcl == null)
            throw new UnauthorizedAccessException($"Untrusted owner or missing permissions: {item.FullName}");
        const int readOnly = (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize) | 0x20000000; // GENERIC_EXECUTE
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is QualifiedAce rule && (rule.AceQualifier == AceQualifier.AccessDenied || Trusted(rule.SecurityIdentifier) ||
                ((reader == null || rule.SecurityIdentifier == reader) && (rule.AccessMask & ~(readOnly | int.MinValue)) == 0))) continue;
            throw new UnauthorizedAccessException($"Unsafe access permissions: {item.FullName}");
        }
    }

    internal static void PrepareSettings(SecurityIdentifier sid)
    {
        var root = new DirectoryInfo(Root);
        if (!LocalPath(Root) || (root.Parent!.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("A local, non-redirected ProgramData directory is required.");
        if (!root.Exists)
        {
            var acl = new DirectorySecurity();
            acl.SetOwner(Admins);
            acl.SetAccessRuleProtection(true, false);
            foreach (var owner in new[] { Admins, SystemSid, sid })
                acl.AddAccessRule(new FileSystemAccessRule(owner, owner == sid ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            root.Create(acl);
            root.Refresh();
        }
        VerifyProtected(root, sid);
        if (File.Exists(ConfigPath)) VerifyProtected(new FileInfo(ConfigPath), sid);
    }

    // Create a fresh file under the verified directory. Never truncate an existing path (including hard links).
    internal static void WriteSettings(SecurityIdentifier sid, byte[] bytes)
    {
        var temp = new FileInfo(Path.Combine(Root, Path.GetRandomFileName()));
        var acl = new FileSecurity();
        acl.SetOwner(Admins);
        acl.SetAccessRuleProtection(true, false);
        foreach (var owner in new[] { Admins, SystemSid, sid })
            acl.AddAccessRule(new FileSystemAccessRule(owner, owner == sid ? FileSystemRights.Read : FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using (var stream = temp.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl))
                stream.Write(bytes);
            File.Move(temp.FullName, ConfigPath, true);
        }
        finally { File.Delete(temp.FullName); }
    }

    internal static void RemoveSettings()
    {
        File.Delete(ConfigPath);
        if (!Directory.EnumerateFileSystemEntries(Root).Any()) Directory.Delete(Root);
    }

    internal static void GrantControl(Handle service, SecurityIdentifier sid)
    {
        // Authenticated users can detect the installation. Only the owner may start/stop, never reconfigure.
        var dacl = new RawSecurityDescriptor($"D:(A;;0xf01ff;;;SY)(A;;0xf01ff;;;BA)(A;;CCLC;;;AU)(A;;CCLCRPWPLO;;;{sid})");
        var buffer = new byte[dacl.BinaryLength];
        dacl.GetBinaryForm(buffer, 0);
        if (!SetServiceObjectSecurity(service, 4, buffer)) throw Error("Protecting service controls");
    }

    internal static IntPtr ReadPassword(string account)
    {
        bool redirected = Console.IsInputRedirected;
        if (redirected && GetFileType(GetStdHandle(-10)) != 3) // FILE_TYPE_PIPE
            throw new InvalidOperationException("Enter the service password at the console, not from a file.");
        if (!redirected) Console.Write($"Windows password for {account} (not a Hello PIN): ");
        IntPtr password = Marshal.AllocHGlobal(514);
        int count = 0;
        try
        {
            while (true)
            {
                int c = redirected ? Console.In.Read() : Console.ReadKey(true).KeyChar;
                if (c is '\r' or '\n' or -1) break;
                if (!redirected && c == '\b') { if (count > 0) count--; continue; }
                if (c == 0 || count == 256) throw new InvalidOperationException("Invalid password input.");
                Marshal.WriteInt16(password, count++ * 2, (short)c);
            }
            if (!redirected) Console.WriteLine();
            if (count == 0) throw new InvalidOperationException("A nonempty Windows password is required.");
            Marshal.WriteInt16(password, count * 2, 0);
            return password;
        }
        catch { ClearPassword(password); throw; }
    }

    internal static void ClearPassword(IntPtr password)
    {
        Marshal.Copy(new byte[514], 0, password, 514);
        Marshal.FreeHGlobal(password);
    }

    internal static void VerifyLogon(string account, SecurityIdentifier sid, IntPtr password, bool service)
    {
        var parts = account.Split('\\');
        if (parts.Length != 2) throw new InvalidOperationException("Use a Windows local or domain user account.");
        if (!LogonUser(parts[1], parts[0], password, service ? 5 : 2, 0, out var token))
            throw Error(service ? "Service logon denied. Check local/domain policy" : "Checking the Windows password and interactive logon");
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            if (StandardUser(identity) != sid) throw new InvalidOperationException("Service logon SID did not match the configuring account.");
    }

    // Record whether the account already held this right so a failed registration can undo only its own grant.
    internal static bool ServiceLogonRight(SecurityIdentifier sid, bool add)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var attributes = new ObjectAttributes { Length = (uint)Marshal.SizeOf<ObjectAttributes>() };
        Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x810, out var policy)); // LOOKUP_NAMES | CREATE_ACCOUNT
        const string name = "SeServiceLogonRight";
        try
        {
            if (add)
            {
                uint result = LsaEnumerateAccountRights(policy, bytes, out var rights, out uint count);
                if (result != 0xc0000034) // STATUS_OBJECT_NAME_NOT_FOUND: no rights yet
                {
                    Check(result);
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var right = Marshal.PtrToStructure<LsaString>(rights + i * Marshal.SizeOf<LsaString>());
                            if (Marshal.PtrToStringUni(right.Buffer, right.Length / 2) == name) return false;
                        }
                    }
                    finally { LsaFreeMemory(rights); }
                }
            }
            var value = new LsaString { Length = (ushort)(name.Length * 2), Maximum = (ushort)(name.Length * 2 + 2), Buffer = Marshal.StringToHGlobalUni(name) };
            try { Check(add ? LsaAddAccountRights(policy, bytes, ref value, 1) : LsaRemoveAccountRights(policy, bytes, false, ref value, 1)); }
            finally { Marshal.FreeHGlobal(value.Buffer); }
            return true;
        }
        finally { LsaClose(policy); }

        static void Check(uint status)
        {
            if (status != 0) throw Error("Configuring Log on as a service", LsaNtStatusToWinError(status));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ObjectAttributes { internal uint Length; internal IntPtr Root, Name; internal uint Flags; internal IntPtr Security, Quality; }
    [StructLayout(LayoutKind.Sequential)]
    struct LsaString { internal ushort Length, Maximum; internal IntPtr Buffer; }
    const string Advapi = "advapi32.dll";
    [DllImport(Advapi, SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int required);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
    [DllImport(Advapi, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LogonUser(string name, string domain, IntPtr password, int type, int provider, out SafeAccessTokenHandle token);
    [DllImport(Advapi)] static extern uint LsaOpenPolicy(IntPtr system, ref ObjectAttributes attrs, uint access, out IntPtr policy);
    [DllImport(Advapi)] static extern uint LsaEnumerateAccountRights(IntPtr policy, byte[] sid, out IntPtr rights, out uint count);
    [DllImport(Advapi)] static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, ref LsaString right, uint count);
    [DllImport(Advapi)] static extern uint LsaRemoveAccountRights(IntPtr policy, byte[] sid, [MarshalAs(UnmanagedType.U1)] bool all, ref LsaString right, uint count);
    [DllImport(Advapi)] static extern int LsaNtStatusToWinError(uint status);
    [DllImport(Advapi)] static extern uint LsaFreeMemory(IntPtr memory);
    [DllImport(Advapi)] static extern uint LsaClose(IntPtr policy);
}
