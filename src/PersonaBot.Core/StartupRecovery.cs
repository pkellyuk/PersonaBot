namespace PersonaBot;

/// <summary>Deadlines measure progress separately from the total time spent starting.</summary>
public sealed class StartupDeadline(bool firstBoot, bool emulated, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly long _started = (clock ?? TimeProvider.System).GetTimestamp();
    private long _progress = (clock ?? TimeProvider.System).GetTimestamp();
    private long _bytes;
    public TimeSpan TotalLimit { get; } = firstBoot ? TimeSpan.FromMinutes(emulated ? 120 : 45) : TimeSpan.FromMinutes(emulated ? 5 : 2);
    public TimeSpan IdleLimit { get; } = firstBoot ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(emulated ? 3 : 1);
    public TimeSpan Elapsed => _clock.GetElapsedTime(_started);

    public string? Check(long bootLogBytes)
    {
        if (bootLogBytes != _bytes) { _bytes = bootLogBytes; _progress = _clock.GetTimestamp(); }
        if (Elapsed >= TotalLimit) return Loc.Text("The computer did not finish starting within its time limit.");
        if (firstBoot && _clock.GetElapsedTime(_progress) >= IdleLimit) return Loc.Text("Installation stopped reporting progress.");
        return null;
    }
}

public sealed class GuestStartupException(string stage, string message, string logPath, Exception? inner = null)
    : IOException(message, inner)
{
    public string Stage { get; } = stage;
    public string LogPath { get; } = logPath;
}

public sealed record RescueResult(string Summary, string ReportPath, string? RepairedDisk = null, string? SourceFingerprint = null);
