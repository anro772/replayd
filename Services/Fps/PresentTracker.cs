using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace Replayd.Services.Fps;

/// <summary>
/// Counts Present() calls per process from ETW, which is how PresentMon/RTSS-class tools measure a
/// game's true frame rate. Unlike screen capture this sees frames the game renders but the display
/// never shows, so it reads correctly above the monitor's refresh rate.
///
/// Requires an elevated host — creating a real-time ETW session needs administrator rights, which is
/// why this runs inside the Windows service rather than the tray app.
/// </summary>
public sealed class PresentTracker : IDisposable
{
    /// <summary>ETW sessions outlive the process that made them, so the name must be stable to reclaim it.</summary>
    public const string SessionName = "ReplaydFpsSession";

    // Microsoft-Windows-DXGI: one event per IDXGISwapChain::Present — covers D3D9/10/11/12.
    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const ulong DxgiKeywordAnalytic = 0x1;

    // Microsoft-Windows-DxgKrnl: the kernel-side present, which also catches Vulkan and OpenGL
    // titles that never touch DXGI. Counted separately and reconciled in Fps() below.
    private static readonly Guid DxgKrnlProvider = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    private const ulong DxgKrnlKeywordPresent = 0x1;

    private readonly ConcurrentDictionary<int, long> _dxgi = new();
    private readonly ConcurrentDictionary<int, long> _kernel = new();

    private TraceEventSession? _session;
    private Thread? _pump;
    private volatile bool _running;

    /// <summary>Null until <see cref="Start"/> fails, then the reason.</summary>
    public string? LastError { get; private set; }

    public bool IsRunning => _running;

    public bool Start()
    {
        try
        {
            if (TraceEventSession.IsElevated() != true)
            {
                LastError = "not elevated - an ETW session needs administrator rights";
                return false;
            }

            // A crashed predecessor can leave the session running and hold the name.
            try { TraceEventSession.GetActiveSession(SessionName)?.Dispose(); } catch { }

            _session = new TraceEventSession(SessionName) { StopOnDispose = true };
            // NB: a real-time session's flush timer is not settable through TraceEventSession, and
            // its floor is one second — events therefore arrive in ~1s bursts and the counters below
            // step rather than climb. Consumers must average over at least that long; see
            // FpsIpc.WindowMs, which exists for exactly this reason.
            _session.EnableProvider(DxgiProvider, TraceEventLevel.Informational, DxgiKeywordAnalytic);
            _session.EnableProvider(DxgKrnlProvider, TraceEventLevel.Informational, DxgKrnlKeywordPresent);
            _session.Source.Dynamic.All += OnEvent;

            _running = true;
            _pump = new Thread(() =>
            {
                try { _session.Source.Process(); }
                catch (Exception ex) { LastError = ex.Message; }
                finally { _running = false; }
            })
            { IsBackground = true, Name = "replayd-etw" };
            _pump.Start();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _running = false;
            return false;
        }
    }

    private void OnEvent(TraceEvent e)
    {
        // One increment per present. Opcode Start is the call going in; counting Stop as well would
        // double it, and MultiplaneOverlay is a different (rare) API that would too.
        if (e.Opcode != TraceEventOpcode.Start) return;

        string task = e.TaskName;
        if (task.Length == 0 || !task.StartsWith("Present", StringComparison.Ordinal)) return;
        if (task.Contains("MultiplaneOverlay", StringComparison.Ordinal)) return;

        int pid = e.ProcessID;
        if (pid <= 0) return;

        if (e.ProviderGuid == DxgiProvider) _dxgi.AddOrUpdate(pid, 1, static (_, v) => v + 1);
        else if (e.ProviderGuid == DxgKrnlProvider) _kernel.AddOrUpdate(pid, 1, static (_, v) => v + 1);
    }

    /// <summary>Total presents seen for a process since the session started.</summary>
    public long PresentsFor(int pid)
    {
        _dxgi.TryGetValue(pid, out long a);
        _kernel.TryGetValue(pid, out long b);
        // A DX11/12 game trips both providers at roughly the same rate, so summing would double it.
        // A Vulkan/OpenGL game trips only the kernel one. Max is right in both cases.
        return Math.Max(a, b);
    }

    /// <summary>Drop counters for processes that have exited, so the dictionaries don't grow forever.</summary>
    public void Prune(Func<int, bool> isAlive)
    {
        foreach (var pid in _dxgi.Keys) if (!isAlive(pid)) _dxgi.TryRemove(pid, out _);
        foreach (var pid in _kernel.Keys) if (!isAlive(pid)) _kernel.TryRemove(pid, out _);
    }

    public void Dispose()
    {
        _running = false;
        try { _session?.Dispose(); } catch { }   // StopOnDispose tears the ETW session down
        _session = null;
        try { _pump?.Join(1500); } catch { }
        _pump = null;
    }
}
