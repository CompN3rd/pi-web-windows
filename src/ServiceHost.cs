using System.Diagnostics;
using System.Security.Principal;
using static ServiceNative;
using static ServiceSecurity;

// One own-process SCM dispatcher per component. Only the service main thread publishes state.
internal static class ServiceHost
{
    static readonly TaskCompletionSource StopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    static readonly ControlCallback Handler = Control;

    internal static int Run(string name, string component)
    {
        Entry[] table = [new() { Name = name, Main = Main }, default];
        if (!StartServiceCtrlDispatcher(table)) throw Error("Connecting to the Service Control Manager");
        GC.KeepAlive(table);
        return 0;

        void Main(uint argc, IntPtr argv)
        {
            var handle = RegisterServiceCtrlHandlerEx(name, Handler, IntPtr.Zero);
            if (handle == IntPtr.Zero) return;
            uint checkpoint = 0;
            void Report(uint state, uint error = 0)
            {
                bool pending = state is Starting or Stopping;
                var status = new Status
                {
                    Type = OwnProcess, State = state, Error = error,
                    Accepted = state == Running ? 5u : 0u, // STOP | SHUTDOWN
                    Checkpoint = pending ? ++checkpoint : 0, WaitHint = pending ? 15000u : 0u
                };
                if (!SetServiceStatus(handle, ref status)) Environment.Exit(1);
            }

            uint result = 1067; // ERROR_PROCESS_ABORTED
            using var stop = new CancellationTokenSource();
            Task<int>? child = null;
            bool ready = false;
            RuntimeConfig? config = null;
            void Log(string message)
            {
                if (config == null) return;
                try { File.AppendAllText(Path.Combine(config.LogDir, component + ".log"), $"{DateTimeOffset.UtcNow:O} SCM: {message}\n"); }
                catch (Exception) { /* No exceptions across native callbacks. */ }
            }
            try
            {
                Report(Starting);
                using var identity = WindowsIdentity.GetCurrent();
                var sid = StandardUser(identity);
                var settings = RuntimeConfig.Load(ConfigPath);
                if (settings.Sid != sid.Value) throw new InvalidOperationException("Service identity changed.");
                config = settings;
                child = RuntimeHost.RunComponent(config, component, stop.Token);
                var timer = Stopwatch.StartNew();
                while (!child.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(75))
                {
                    if (RuntimeHost.Healthy(config, component).GetAwaiter().GetResult())
                    {
                        ready = true;
                        Report(Running);
                        Task.WhenAny(child, StopRequested.Task).GetAwaiter().GetResult();
                        // SCM failure actions apply to a crash, never an explicit stop or failed registration.
                        if (!StopRequested.Task.IsCompleted) Environment.Exit(1);
                        result = 0;
                        break;
                    }
                    Report(Starting);
                    Thread.Sleep(400);
                }
            }
            catch (Exception ex) { Log(ex.Message); result = 1067; } // Never unwind through the native callback.
            if (child?.Exception is { } failure) Log(failure.GetBaseException().Message);
            if (child != null && !child.IsCompleted)
            {
                if (ready) checkpoint = 0;
                Report(Stopping);
                _ = stop.CancelAsync();
                var timer = Stopwatch.StartNew();
                while (!child.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(40))
                {
                    Thread.Sleep(500);
                    Report(Stopping);
                }
                if (!child.IsCompleted) result = 1053;
            }
            Report(Stopped, result);
        }
    }

    static uint Control(uint control, uint eventType, IntPtr data, IntPtr context)
    {
        if (control is StopControl or ShutdownControl) StopRequested.TrySetResult();
        else if (control != InterrogateControl) return 120; // ERROR_CALL_NOT_IMPLEMENTED
        return 0;
    }
}
