using System;
using System.Threading;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private bool maintenancePaused;
    private CancellationTokenSource? activeActionCancellation;
    private const string MaintenancePausedMessage = "Maintenance is paused after an unexpected error. Reopen PC Dashboard and review History before trying again.";

    internal void PauseMaintenanceAfterUnexpectedError(Exception error)
    {
        maintenancePaused = true;
        // One broken cancellation callback must not prevent the other operations from stopping.
        foreach (var source in new[] { activeActionCancellation, cleanupCancellation, scanCancellation, updateCancellation })
            try { source?.Cancel(); } catch (Exception cancellationError) when (cancellationError is AggregateException or ObjectDisposedException) { }
        ClearCleanupAnalysis();
        operationNotice = MaintenancePausedMessage;
        Log("Application", "Unexpected error · maintenance paused", error.GetType().Name + ". Remaining work cancelled; check recorded outcomes before restarting.");
    }
}
