namespace Replayd.Services.Fps;

/// <summary>
/// Wire contract between the elevated FPS service and the tray app.
///
/// The service holds the ETW session but runs in session 0, where it cannot see which window the
/// user has in front. So direction of knowledge is: the app decides the target process, the service
/// reports that process's present rate.
///
///   app -> service :  "PID &lt;processId&gt;"      (0 = nothing to watch)
///   service -> app :  "FPS &lt;processId&gt; &lt;fps&gt;"  (once a second; fps is an integer)
/// </summary>
public static class FpsIpc
{
    public const string PipeName = "replayd_fps_v1";

    /// <summary>Windows service key name, as registered by --install-fps-service.</summary>
    public const string ServiceName = "ReplaydFps";
    public const string ServiceDisplayName = "Replayd FPS Counter";

    /// <summary>How often the service snapshots the cumulative present counter.</summary>
    public const int PollMs = 100;

    /// <summary>
    /// Length of the sliding window the rate is measured over. Must be at least 1000 ms: ETW
    /// real-time sessions flush on a timer whose minimum is one second, so events arrive in ~1s
    /// bursts. A shorter window lands entirely inside or entirely between bursts, which reads as
    /// alternating double-rate and zero rather than a steady number.
    /// </summary>
    public const int WindowMs = 1000;

    /// <summary>How often a value is pushed to the overlay.</summary>
    public const int PublishMs = 1000;
}
