using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private bool changingHost, exitToTray;
    private Task? collectionTask;
    private int lifecycleVerificationStage;
    private void InitializeLifecycle()
    {
        if (((App)Application.Current).StartupHandoff is not { } state) return;
        vm.Preferences.MonitorInTray = state.MonitorInTray;
        notificationsSnoozedUntil = state.NotificationsSnoozedUntilUtc;
        lifecycleVerificationStage = state.VerificationStage;
        vm.Engine.RestoreUnknownFindings(state.Findings, state.PendingNotifications);
        Log("Coverage", "Dashboard collector resumed", "Tray-to-window handoff is a coverage gap. Retained findings stay unknown until new acquisition evidence arrives.");
    }
    private async Task BeginTrayHandoffAsync()
    {
        if (changingHost || quitting || maintenanceBusy || !vm.Preferences.MonitorInTray) return;
        changingHost = true; IsEnabled = false; watchdog.Stop(); vm.Engine.SetMonitoring(false, "Transferring collector · coverage gap");
        try
        {
            bool ready = await DashboardLifecycle.PrepareSuccessorAsync(true, dataDirectory, vm.Preferences.MonitorInTray,
                notificationsSnoozedUntil, vm.Engine.Findings, lifetime.Token, lifecycleVerificationStage, vm.Engine.PendingNotifications, vm.Preferences);
            if (ready) { exitToTray = true; Quit(); }
            else operationNotice = "The tray component could not start. This window and its collector remain open.";
        }
        catch (Exception error) { operationNotice = "Tray handoff failed; this window remains open. " + error.Message; }
        finally { changingHost = false; if (!quitting) { IsEnabled = true; vm.Engine.SetMonitoring(true); watchdog.Start(); RefreshVisible(); } }
    }
    private async Task VerifyLifecycleAsync(string[] args)
    {
        if (lifecycleVerificationStage == 0)
        {
            if (!args.Contains("--verify-lifecycle") || DashboardLifecycle.Argument(args, "--data-dir") is null) return;
            lifecycleVerificationStage = 1; vm.Preferences.MonitorInTray = true;
            vm.Preferences.HeldUpdates.Add("Demo.LifecycleHeld"); vm.Preferences.SkippedVersions["Demo.LifecycleSkipped"] = "2.0.0";
            notificationsSnoozedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            vm.Engine.RestoreUnknownFindings([new("demo:handoff-critical", "Demo retained condition", "Synthetic lifecycle verification; no hardware event.", Severity.Critical, "Devices", DateTimeOffset.UtcNow, true)]);
            var firstAcquisition = Stopwatch.StartNew();
            while (!vm.IsCollecting && firstAcquisition.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
            File.WriteAllText(Path.Combine(dataDirectory, "lifecycle-first-window.json"), JsonSerializer.Serialize(new { sessionId = activitySummaries?.SessionId, processId = Environment.ProcessId }));
            await BeginTrayHandoffAsync();
            return;
        }
        if (lifecycleVerificationStage != 2) return;
        var limit = Stopwatch.StartNew();
        while (!vm.IsCollecting && limit.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
        var state = ((App)Application.Current).StartupHandoff!;
        bool parentExited;
        try { using var predecessor = Process.GetProcessById(state.ParentId); parentExited = predecessor.HasExited; } catch (ArgumentException) { parentExited = true; }
        using var trayReport = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDirectory, "lifecycle-tray.json")));
        using var initialReport = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDirectory, "lifecycle-first-window.json")));
        string? firstSession = initialReport.RootElement.GetProperty("sessionId").GetString(), traySession = trayReport.RootElement.GetProperty("summarySessionId").GetString();
        var persistedSessions = store.ReadActivitySummaries(limit: 500).Select(s => s.SessionId).Distinct().ToArray();
        bool summariesSaved = persistedSessions.Contains(firstSession) && persistedSessions.Contains(traySession);
        bool retained = vm.Engine.Findings.Any(f => f.Id == "demo:handoff-critical" && f.CurrentUnknown);
        bool passed = parentExited && vm.IsCollecting && vm.Preferences.MonitorInTray && notificationsSnoozedUntil == state.NotificationsSnoozedUntilUtc
            && retained && summariesSaved && vm.Preferences.HeldUpdates.Contains("Demo.LifecycleHeld") && vm.Preferences.SkippedVersions.GetValueOrDefault("Demo.LifecycleSkipped") == "2.0.0"
            && trayReport.RootElement.GetProperty("parentExitedBeforeCollection").GetBoolean() && trayReport.RootElement.GetProperty("acceptedBatches").GetInt64() > 0
            && trayReport.RootElement.GetProperty("retainedUnknownCritical").GetBoolean() && !trayReport.RootElement.GetProperty("wpfLoaded").GetBoolean();
        File.WriteAllText(Path.Combine(dataDirectory, "lifecycle-verification.json"), JsonSerializer.Serialize(new { passed, parentExitedBeforeCollection = parentExited,
            resumedFreshCollection = vm.IsCollecting, unknownCriticalRetained = retained, notificationsTransferred = notificationsSnoozedUntil == state.NotificationsSnoozedUntilUtc,
            partialSummariesPersistedAcrossBothHandoffs = summariesSaved, firstWindowProcessId = initialReport.RootElement.GetProperty("processId").GetInt32(), finalWindowProcessId = Environment.ProcessId,
            sessionPolicyPreferencesRetained = vm.Preferences.HeldUpdates.Contains("Demo.LifecycleHeld") && vm.Preferences.SkippedVersions.GetValueOrDefault("Demo.LifecycleSkipped") == "2.0.0",
            tray = trayReport.RootElement.Clone(), fixtureOnly = true, limitations = "Actual process handoff and read-only collectors; no settings persisted, maintenance actions, OS suspend/lock or real notification popup exercised." }, new JsonSerializerOptions { WriteIndented = true }));
        Quit();
    }
}
