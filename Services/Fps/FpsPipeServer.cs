using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Replayd.Services.Fps;

/// <summary>
/// The named-pipe transport for the FPS counter: accepts one client at a time and streams
/// "FPS &lt;pid&gt; &lt;rate&gt;" for whatever process the client asks for via "PID &lt;pid&gt;".
///
/// Deliberately independent of how the rate is measured — it takes a <c>presentsFor</c> delegate — so
/// the transport can be exercised end to end with a synthetic counter, no ETW session and no elevation
/// required. That testability is the whole point of the split: the disconnect handling below was
/// wrong for two releases precisely because it could never be run outside an elevated service.
/// </summary>
public sealed class FpsPipeServer
{
    /// <summary>Spare accept slots so a lingering instance can never starve the next client.</summary>
    private const int MaxPipeInstances = 4;

    private readonly string _pipeName;
    private readonly Func<int, long> _presentsFor;
    private readonly Action<string> _log;

    public FpsPipeServer(string pipeName, Func<int, long> presentsFor, Action<string>? log = null)
    {
        _pipeName = pipeName;
        _presentsFor = presentsFor;
        _log = log ?? (_ => { });
    }

    /// <summary>Accept loop: serve one client, then loop to the next. Runs until <paramref name="ct"/> trips.</summary>
    public void Run(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                pipe.WaitForConnection();
                failures = 0;
                ServeClient(pipe, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Log the first failure then back off. Silence here is what let a wedged accept loop
                // masquerade as a healthy "Running" service.
                if (failures is 0 or 9 or 99) _log($"pipe accept failed (#{failures + 1}): {ex.Message}");
                failures++;
                Thread.Sleep(500);
            }
            catch { return; }
            finally
            {
                if (pipe is not null)
                {
                    try { if (pipe.IsConnected) pipe.Disconnect(); } catch { }
                    try { pipe.Dispose(); } catch { }
                }
            }
        }
    }

    private NamedPipeServerStream CreatePipe()
    {
        // The service runs as LocalSystem but the client is an ordinary user process, so the pipe
        // needs an explicit ACL — the default would deny the very app that has to read it.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            _pipeName, PipeDirection.InOut, MaxPipeInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    private void ServeClient(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = linked.Token;

        var reader = new StreamReader(pipe, Encoding.UTF8, false, 256, leaveOpen: true);
        var writer = new StreamWriter(pipe, new UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };

        int target = 0;
        var lastPrune = Stopwatch.StartNew();

        // Read PID requests independently of the publish cadence. Cancelling `linked` when the client
        // goes away is THE fix for the toggle wedge: when the last request was "PID 0", the publish
        // loop never writes, so NamedPipeServerStream.IsConnected never flips and the loop would spin
        // on a dead connection forever, so this instance would never be freed to accept the next
        // client. The reader is the only side that reliably sees the disconnect, so it must signal it.
        var rx = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line is null) break;   // client closed its end
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[0] == "PID" && int.TryParse(parts[1], out int pid))
                        Volatile.Write(ref target, pid);
                }
            }
            catch { /* cancelled or the pipe broke */ }
            finally { try { linked.Cancel(); } catch { } }   // <-- always tell the publish loop
        }, token);

        var window = new RateWindow(FpsIpc.WindowMs);
        int lastPid = -1;
        bool seenNonZero = false;
        long lastPublish = -FpsIpc.PublishMs;
        long lastHeartbeat = 0;
        var clock = Stopwatch.StartNew();

        try
        {
            while (!token.IsCancellationRequested && pipe.IsConnected)
            {
                Thread.Sleep(FpsIpc.PollMs);

                int pid = Volatile.Read(ref target);
                if (pid != lastPid)
                {
                    window.Reset();   // counters are per-process; a window must never span a switch
                    lastPid = pid;
                    seenNonZero = false;
                }

                long now = clock.ElapsedMilliseconds;

                if (pid <= 0)
                {
                    // Idle. Heartbeat once a second so a broken pipe surfaces as a failed write even
                    // when there's no data to send — belt-and-suspenders alongside the rx cancel above.
                    // The client ignores any sample whose pid isn't its current target, so "0 0" is inert.
                    if (now - lastHeartbeat >= 1000) { writer.WriteLine("FPS 0 0"); lastHeartbeat = now; }
                    continue;
                }

                window.Add(now, _presentsFor(pid));

                if (now - lastPublish < FpsIpc.PublishMs) continue;
                // Not enough history yet (just switched games) — stay silent rather than publish a zero.
                if (!window.TryRate(out int fps)) continue;

                // Until the first ETW flush lands the counter hasn't moved, so the honest rate is 0 —
                // but a 0 for the first second reads as a glitch. Stay quiet until it's real.
                if (fps == 0 && !seenNonZero) continue;
                if (fps > 0) seenNonZero = true;

                writer.WriteLine($"FPS {pid} {fps}");
                lastPublish = now;
                lastHeartbeat = now;

                if (lastPrune.Elapsed > TimeSpan.FromSeconds(30))
                {
                    PruneHook?.Invoke();
                    lastPrune.Restart();
                }
            }
        }
        catch (IOException) { /* client went away mid-write; release the instance */ }
        catch (ObjectDisposedException) { }
        finally
        {
            linked.Cancel();
            try { rx.Wait(1000); } catch { }
        }
    }

    /// <summary>Optional periodic housekeeping (e.g. drop counters for dead processes).</summary>
    public Action? PruneHook { get; set; }
}
