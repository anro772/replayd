namespace Replayd.Services;

/// <summary>
/// A replay-buffer capture engine. Both the ffmpeg/ddagrab engine (<see cref="BufferEngine"/>) and the
/// native WGC engine (<see cref="Capture.NativeBufferEngine"/>) implement this, so App/UI treat them the
/// same. Both write the same on-disk segment ring, so <see cref="ClipSaver"/> works with either.
/// </summary>
public interface ICaptureEngine : IDisposable
{
    void Start();
    void Stop();
    bool IsRunning { get; }
    event Action? StateChanged;
}
