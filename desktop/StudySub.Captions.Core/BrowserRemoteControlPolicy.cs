namespace StudySub.Captions.Core;

public enum BrowserRemoteCancelAction
{
    ClearUnstartedRequest,
    ContinueMonitoring,
    ClearSavedSession,
    PreserveUnknown
}

/// <summary>Maps a cancel-pending reply to safe desktop UI behavior.</summary>
public static class BrowserRemoteControlPolicy
{
    public static bool IsUnstartedTerminalState(string? state) => state is
        BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed or BrowserControlPendingStates.FailedBeforeStart;

    public static BrowserRemoteCancelAction ResolveCancelPending(bool ok, string? state)
    {
        if (!ok || string.IsNullOrWhiteSpace(state)) return BrowserRemoteCancelAction.PreserveUnknown;
        return state switch
        {
            BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed or
                BrowserControlPendingStates.FailedBeforeStart => BrowserRemoteCancelAction.ClearUnstartedRequest,
            BrowserControlPendingStates.Claimed or BrowserControlPendingStates.Starting or
                BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or
                BrowserControlPendingStates.Unknown => BrowserRemoteCancelAction.ContinueMonitoring,
            BrowserControlPendingStates.Saved => BrowserRemoteCancelAction.ClearSavedSession,
            _ => BrowserRemoteCancelAction.PreserveUnknown
        };
    }
}
