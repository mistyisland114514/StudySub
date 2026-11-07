namespace StudySub.Captions.Core;

public static class UninstallMaintenanceGate
{
    public static bool IsBlocked(bool isInstalledMode, bool pendingMarkerExists) => isInstalledMode && pendingMarkerExists;
}
