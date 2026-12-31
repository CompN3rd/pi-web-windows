using System.Runtime.InteropServices;
using System.Security.Principal;

// Register for this SID only. Never modify a task just because its name matches.
internal static class UserTask
{
    internal static readonly string Sid = WindowsIdentity.GetCurrent().User!.Value;
    static string Name => $"PI WEB Windows - {Sid}";
    const string Marker = "PI WEB Windows sign-in supervisor v1";
    const int InteractiveToken = 3;
    const int CreateOnly = 2;
    static string Exe => Environment.ProcessPath!;

    static dynamic Root(out dynamic scheduler)
    {
        scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler.GetFolder(@"\");
    }

    static bool Owned(dynamic root)
    {
        dynamic task;
        try { task = root.GetTask(Name); }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002)) { return false; }
        catch (FileNotFoundException) { return false; }
        dynamic def = task.Definition;
        string user = def.Principal.UserId;
        var owner = user.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ? user :
            new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value;
        if (owner != Sid || def.Principal.LogonType != InteractiveToken || def.Principal.RunLevel != 0 ||
            def.RegistrationInfo.Description != Marker || def.Actions.Count != 1 ||
            !string.Equals((string)def.Actions[1].Path, Exe, StringComparison.OrdinalIgnoreCase) ||
            def.Actions[1].Arguments != "user-host")
            throw new InvalidOperationException($"Task '{Name}' belongs to another installation. Remove it with its original installer.");
        return true;
    }

    internal static bool Exists() => Owned(Root(out _));

    internal static void Register()
    {
        dynamic root = Root(out dynamic scheduler);
        if (Owned(root)) return;
        dynamic task = scheduler.NewTask(0);
        task.RegistrationInfo.Description = Marker;
        task.Principal.UserId = Sid;
        task.Principal.LogonType = InteractiveToken;
        task.Principal.RunLevel = 0;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.MultipleInstances = 2; // IgnoreNew
        task.Settings.Hidden = true;
        task.Settings.RestartInterval = "PT1M";
        task.Settings.RestartCount = 3;
        dynamic trigger = task.Triggers.Create(9); // TASK_TRIGGER_LOGON
        trigger.UserId = Sid;
        dynamic action = task.Actions.Create(0);
        action.Path = Exe;
        action.Arguments = "user-host";
        action.WorkingDirectory = Path.GetDirectoryName(Exe)!;
        root.RegisterTaskDefinition(Name, task, CreateOnly, Sid, null, InteractiveToken, null);
    }

    internal static void Remove()
    {
        dynamic root = Root(out _);
        if (Owned(root)) root.DeleteTask(Name, 0);
    }
}
