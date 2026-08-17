using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace Replayd.Services.Fps;

/// <summary>
/// The elevated half of the FPS counter. Runs as a Windows service (or as a console for testing),
/// owns the ETW <see cref="PresentTracker"/>, and serves present rates to the non-elevated tray app
/// over a named pipe. See <see cref="FpsIpc"/> for the protocol and why the split exists.
/// </summary>
public sealed class FpsService : ServiceBase
{
    private readonly PresentTracker _tracker = new();
    private CancellationTokenSource? _cts;
    private Thread? _pipeThread;

    public FpsService() => ServiceName = FpsIpc.ServiceName;

    /// <summary>Shared state dir. ProgramData, deliberately: see <see cref="LogPath"/>.</summary>
    private static readonly string StateDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Replayd");

    /// <summary>
    /// Status log. As a service there's no console and no UI, so this file is the only way to find
    /// out why the counter isn't reporting.
    ///
    /// It must NOT live in %TEMP%: the service runs as LocalSystem, whose temp is under
    /// system32\config\systemprofile — so service-side entries landed somewhere the user never looks
    /// while install-side entries went to the user's temp. That split hid a failing service behind a
    /// log that appeared to be working.
    /// </summary>
    private static readonly string LogPath = Path.Combine(StateDir, "fps-service.log");

    /// <summary>
    /// Where the single-file bundle unpacks for the service. Pinned away from LocalSystem's temp:
    /// a hard-killed service leaves a partial extraction there, and the next version fails to start
    /// with "Bundle header version compatibility check failed". Install wipes this.
    /// </summary>
    public static readonly string BundleDir = Path.Combine(StateDir, "bundle");

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch { }
    }

    // ---------------- lifecycle ----------------

    protected override void OnStart(string[] args) => StartCore();
    protected override void OnStop() => StopCore();

    /// <summary>Runs the service body in the foreground; use from an elevated shell to test.</summary>
    public static int RunConsole()
    {
        var svc = new FpsService();
        if (!svc.StartCore())
        {
            Console.Error.WriteLine("FAILED: " + (svc._tracker.LastError ?? "unknown"));
            return 1;
        }
        Console.WriteLine($"ETW session up. Serving \\\\.\\pipe\\{FpsIpc.PipeName}. Ctrl+C to stop.");
        var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();
        svc.StopCore();
        return 0;
    }

    private bool StartCore()
    {
        if (!_tracker.Start())
        {
            Log("ETW session FAILED: " + (_tracker.LastError ?? "unknown"));
            return false;
        }
        Log($"ETW session started; serving \\\\.\\pipe\\{FpsIpc.PipeName}");
        _cts = new CancellationTokenSource();
        var server = new FpsPipeServer(FpsIpc.PipeName, _tracker.PresentsFor, Log)
        {
            PruneHook = () => _tracker.Prune(IsAlive),
        };
        _pipeThread = new Thread(() => server.Run(_cts.Token)) { IsBackground = true, Name = "replayd-fps-pipe" };
        _pipeThread.Start();
        return true;
    }

    private void StopCore()
    {
        try { _cts?.Cancel(); } catch { }
        try { _pipeThread?.Join(2000); } catch { }
        _tracker.Dispose();
        _cts?.Dispose();
        _cts = null;
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    // ---------------- install / uninstall ----------------

    /// <summary>Registers the service to run this same exe with --fps-service. Needs elevation.</summary>
    public static int Install(string exePath)
    {
        // sc.exe wants "key=" and its value as two separate argv entries — that's the real reason
        // for the well-known "space after the equals" rule. ArgumentList gets this right; a single
        // concatenated command line does not once the path contains spaces (Program Files).
        string bin = $"\"{exePath}\" --fps-service";

        // Fully stop any previous instance first. Reconfiguring or wiping the bundle dir underneath
        // a running service is what produced the corrupt extraction this fixes.
        StopAndWait();

        int rc = Sc("create", FpsIpc.ServiceName, "binPath=", bin, "start=", "auto",
                    "DisplayName=", FpsIpc.ServiceDisplayName);
        // 1073 = service already exists: reconfigure instead of failing, so upgrades are idempotent.
        if (rc == 1073)
            rc = Sc("config", FpsIpc.ServiceName, "binPath=", bin, "start=", "auto");
        if (rc != 0) { Log($"sc create/config failed rc={rc}"); return rc; }

        PrepareBundleDir();

        Sc("description", FpsIpc.ServiceName, "Measures game frame rate via ETW for the Replayd overlay.");
        // Restart automatically if the ETW session ever dies.
        Sc("failure", FpsIpc.ServiceName, "reset=", "300",
           "actions=", "restart/5000/restart/5000/restart/5000");

        // Start through ServiceController rather than `sc start` so we can wait for it to actually
        // reach Running and report the truth. `sc start` returns before the service has initialised,
        // which is how a service that never started still logged "installed and started".
        try
        {
            using var svc = new ServiceController(FpsIpc.ServiceName);
            if (svc.Status != ServiceControllerStatus.Running)
            {
                svc.Start();
                svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            Log("service installed and RUNNING");
            return 0;
        }
        catch (Exception ex)
        {
            Log("service failed to reach Running: " + ex.Message);
            return -1;
        }
    }

    /// <summary>Stop the service and wait for it to really be gone (no-op if not installed).</summary>
    private static void StopAndWait()
    {
        try
        {
            using var svc = new ServiceController(FpsIpc.ServiceName);
            if (svc.Status == ServiceControllerStatus.Stopped) return;
            try { svc.Stop(); } catch { }
            svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }
        catch { /* not installed yet, or already gone */ }
    }

    /// <summary>
    /// Give the service its own bundle-extraction directory and clear anything left there by a
    /// previous version. Without this the extraction lands in LocalSystem's temp, where a partial
    /// unpack from a hard-killed service permanently blocks the next version from starting.
    /// </summary>
    private static void PrepareBundleDir()
    {
        try
        {
            Directory.CreateDirectory(BundleDir);
            foreach (var stale in Directory.GetDirectories(BundleDir))
                try { Directory.Delete(stale, recursive: true); } catch { }

            // Service environment blocks live in the service's own registry key as REG_MULTI_SZ.
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{FpsIpc.ServiceName}", writable: true);
            key?.SetValue("Environment",
                new[] { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={BundleDir}" },
                Microsoft.Win32.RegistryValueKind.MultiString);
        }
        catch (Exception ex) { Log("bundle dir setup failed: " + ex.Message); }
    }

    public static int Uninstall()
    {
        Sc("stop", FpsIpc.ServiceName);
        int rc = Sc("delete", FpsIpc.ServiceName);
        try { if (Directory.Exists(BundleDir)) Directory.Delete(BundleDir, recursive: true); } catch { }
        return rc;
    }

    private static int Sc(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p is null) return -1;
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            if (p.ExitCode != 0) Log($"sc {args[0]} -> {p.ExitCode}: {outp.Trim()}");
            return p.ExitCode;
        }
        catch (Exception ex) { Log("sc failed: " + ex.Message); return -1; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tracker.Dispose();
        base.Dispose(disposing);
    }
}
