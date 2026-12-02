using Microsoft.Win32;

namespace LloydsTracker;

/// <summary>Tracks whether the workstation is locked, via SystemEvents.SessionSwitch, and reports
/// sleep / wake via SystemEvents.PowerModeChanged. Windows equivalent of the macOS screenIsLocked /
/// screenIsUnlocked and NSWorkspace willSleep / didWake notifications.</summary>
internal sealed class SessionMonitor : IDisposable
{
    public bool IsLocked { get; private set; }
    public DateTime? LockedAt { get; private set; }

    /// <summary>Raised (on the UI thread) whenever the lock state changes.</summary>
    public event Action? Changed;

    /// <summary>Raised (on a system thread — the engine marshals it) when the computer goes to
    /// sleep (<c>true</c>) or wakes up (<c>false</c>).</summary>
    public event Action<bool>? PowerChanged;

    public SessionMonitor()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) PowerChanged?.Invoke(true);
        else if (e.Mode == PowerModes.Resume) PowerChanged?.Invoke(false);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                IsLocked = true;
                LockedAt = DateTime.Now;
                Changed?.Invoke();
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                IsLocked = false;
                Changed?.Invoke();
                break;
        }
    }

    /// <summary>Moves the lock moment earlier (the engine knows the computer slept before the
    /// event arrived — see TrackerEngine.LockTickGap).</summary>
    public void BackdateLock(DateTime at)
    {
        if (IsLocked && LockedAt is DateTime lockedAt && at < lockedAt) LockedAt = at;
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
