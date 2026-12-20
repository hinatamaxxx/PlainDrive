using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>The states of a package's startup task (Windows.ApplicationModel.StartupTaskState).</summary>
public enum StartupTaskState { Disabled = 0, DisabledByUser = 1, Enabled = 2, DisabledByPolicy = 3, EnabledByPolicy = 4 }

/// <summary>
/// Starting at sign-in for the Store's package: the startup task its manifest declares (windows.startupTask,
/// <see cref="MsixPackage.StartupTaskId"/>, on by default), turned on and off with Windows.ApplicationModel.StartupTask.
/// A shortcut in the Startup folder would point into the package's versioned folder under WindowsApps, which the next
/// Store update replaces. The task shows in Windows Settings (Apps &gt; Startup) and Task Manager, where the user can turn
/// it off (<see cref="StartupTaskState.DisabledByUser"/>): only they can turn it on again there. Also tells whether this
/// start came from the task (AppInstance.GetActivatedEventArgs, ActivationKind.StartupTask), so it starts in the
/// notification area. Every call runs on a thread-pool thread and waits there (a few milliseconds).
/// </summary>
public static class PackageStartupTask
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The task's state; null when there is none (not the Store's package, or Windows did not give it).</summary>
    public static StartupTaskState? State
    {
        get
        {
            try
            {
                return OnThreadPool(() =>
                {
                    var task = GetTask();
                    try { return (StartupTaskState)WinRt.CallForInt32(task, Startup.TaskState, "StartupTask.State"); }
                    finally { WinRt.Release(task); }
                });
            }
            catch (Exception error) when (error is COMException or TimeoutException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Could not read the startup task: {error.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Turns the task on (RequestEnableAsync: Windows leaves it off when the user turned it off in Settings) or off; the
    /// state afterwards.
    /// </summary>
    public static StartupTaskState Set(bool enabled) => OnThreadPool(() =>
    {
        var task = GetTask();
        try
        {
            if (!enabled)
            {
                WinRt.Call(task, Startup.TaskDisable, "StartupTask.Disable");
                return (StartupTaskState)WinRt.CallForInt32(task, Startup.TaskState, "StartupTask.State");
            }
            var operation = WinRt.CallForPointer(task, Startup.TaskRequestEnableAsync, "StartupTask.RequestEnableAsync");
            return (StartupTaskState)WinRt.WaitForInt32(operation, Timeout, CancellationToken.None, "StartupTask.RequestEnableAsync");
        }
        finally { WinRt.Release(task); }
    });

    /// <summary>Whether this process was started by the package's startup task (at sign-in); false when not known.</summary>
    public static bool LaunchedAtSignIn()
    {
        if (MsixPackage.CurrentFullName() is null) return false;
        try
        {
            return OnThreadPool(() =>
            {
                var statics = WinRt.Factory(Startup.AppInstanceClass, Startup.AppInstanceStatics);
                try
                {
                    var args = WinRt.CallForPointer(statics, Startup.GetActivatedEventArgs, "AppInstance.GetActivatedEventArgs");
                    if (args == 0) return false;
                    try { return WinRt.CallForInt32(args, Startup.ActivatedKind, "IActivatedEventArgs.Kind") == Startup.ActivationKindStartupTask; }
                    finally { WinRt.Release(args); }
                }
                finally { WinRt.Release(statics); }
            });
        }
        catch (Exception error) when (error is COMException or TimeoutException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not tell how {AppBrand.Name} was started: {error.Message}");
            return false;
        }
    }

    /// <summary>The package's task (StartupTask.GetAsync(id)), released by the caller.</summary>
    private static nint GetTask()
    {
        if (MsixPackage.CurrentFullName() is null) throw new InvalidOperationException($"The startup task needs the Store's package (this {AppBrand.Name} has no package identity).");
        var statics = WinRt.Factory(Startup.TaskClass, Startup.TaskStatics);
        try
        {
            var operation = WinRt.CallForPointer(statics, Startup.TaskStaticsGetAsync, MsixPackage.StartupTaskId, "StartupTask.GetAsync");
            var task = WinRt.WaitForPointer(operation, Timeout, CancellationToken.None, "StartupTask.GetAsync");
            if (task == 0) throw new COMException("StartupTask.GetAsync returned null.");
            return task;
        }
        finally { WinRt.Release(statics); }
    }

    private static T OnThreadPool<T>(Func<T> work)
    {
        var running = System.Threading.Tasks.Task.Run(() =>
        {
            using var com = new WinRt.ComScope();
            return work();
        });
        // (the work's own exception, not an AggregateException, so the callers' filters see it)
        try { if (!running.Wait(Timeout + TimeSpan.FromSeconds(2))) throw new TimeoutException("The startup task did not answer."); }
        catch (AggregateException) { }
        return running.GetAwaiter().GetResult();
    }

    /// <summary>The interfaces, as the Windows SDK's windows.applicationmodel.idl and windows.applicationmodel.activation.idl declare them.</summary>
    private static class Startup
    {
        public const string TaskClass = "Windows.ApplicationModel.StartupTask";
        public static readonly Guid TaskStatics = new("ee5b60bd-a148-41a7-b26e-e8b88a1e62f8"); // IStartupTaskStatics: GetForCurrentPackageAsync, GetAsync
        public const int TaskStaticsGetAsync = WinRt.FirstMethod + 1;
        // IStartupTask {f75c23c8-b5f2-4f6c-88dd-36cb1d599d17}: RequestEnableAsync, Disable, State, TaskId.
        public const int TaskRequestEnableAsync = WinRt.FirstMethod;
        public const int TaskDisable = WinRt.FirstMethod + 1;
        public const int TaskState = WinRt.FirstMethod + 2;
        public const string AppInstanceClass = "Windows.ApplicationModel.AppInstance";
        // IAppInstanceStatics: RecommendedInstance, GetActivatedEventArgs, FindOrRegisterInstanceForKey, Unregister, GetInstances.
        public static readonly Guid AppInstanceStatics = new("9d11e77f-9ea6-47af-a6ec-46784c5ba254");
        public const int GetActivatedEventArgs = WinRt.FirstMethod + 1;
        // IActivatedEventArgs {cf651713-cd08-4fd8-b697-a281b6544e2e}: Kind, PreviousExecutionState, SplashScreen.
        public const int ActivatedKind = WinRt.FirstMethod;
        public const int ActivationKindStartupTask = 1020;
    }
}
