using System.Diagnostics;

namespace KaraokeToMp4;

/// <summary>
/// Running conversion work below normal priority (<see cref="ConversionOptions.LowPriority"/>), so an app
/// playing or recording at the same time always goes first. Priority only matters when the CPU is busy: on
/// an idle machine the work runs as fast as ever. Works where the platform allows it, and is silently
/// skipped where it doesn't (e.g. thread priority on Linux needs privileges).
/// </summary>
public static class BackgroundPriority
{
    /// <summary>Puts a started process (ffmpeg) below normal priority.</summary>
    public static void Lower(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException or NotSupportedException)
        {
            // Already exited, not allowed, or not supported here: it just runs at normal priority.
        }
    }

    /// <summary>
    /// Runs the calling thread below normal priority until disposed (then restores it), when
    /// <paramref name="lower"/>. Use around synchronous heavy work (rendering frames, synthesising audio):
    /// a thread-pool thread must be given back as it was.
    /// </summary>
    public static IDisposable Thread(bool lower) => lower ? new Lowered() : NoOp.Instance;

    private sealed class Lowered : IDisposable
    {
        private readonly System.Threading.Thread _thread = System.Threading.Thread.CurrentThread;
        private readonly ThreadPriority? _before;

        public Lowered()
        {
            try
            {
                _before = _thread.Priority;
                if (_before > ThreadPriority.BelowNormal) _thread.Priority = ThreadPriority.BelowNormal;
                else _before = null;
            }
            catch (Exception ex) when (ex is ThreadStateException or PlatformNotSupportedException or System.Security.SecurityException)
            {
                _before = null;
            }
        }

        public void Dispose()
        {
            if (_before is not { } before) return;
            try
            {
                _thread.Priority = before;
            }
            catch (Exception ex) when (ex is ThreadStateException or PlatformNotSupportedException or System.Security.SecurityException)
            {
            }
        }
    }

    private sealed class NoOp : IDisposable
    {
        public static readonly NoOp Instance = new();
        public void Dispose() { }
    }
}
