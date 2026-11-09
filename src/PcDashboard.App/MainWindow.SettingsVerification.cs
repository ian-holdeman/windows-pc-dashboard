using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    // Two separate app invocations: save through the real settings controls, then
    // cold-load from the same isolated profile with a different working directory.
    private async Task RunSettingsRestartVerificationAsync(string[] args)
    {
        bool save = args.Contains("--verify-settings-save");
        var results = new List<object>(); bool passed = true;
        void Check(string name, bool condition)
        {
            results.Add(new { name, passed = condition }); passed &= condition;
        }
        Title = "PC Dashboard · Demo data · settings restart verification";
        try
        {
            var expected = new UserPreferences { Theme = "Dark", SizeUnits = "Decimal", MonitorInTray = true, RetentionDays = 21,
                CpuThreshold = 83, AvailableMemoryThresholdPercent = 7, SustainedSeconds = 60,
                ProtectedPaths = [Path.Combine(dataDirectory, "Protected fixture folder")], HeldUpdates = ["Demo.RestartHeld"],
                SkippedVersions = new() { ["Demo.RestartSkipped"] = "2.4.0" } };
            if (save)
            {
                vm.Preferences.HeldUpdates = expected.HeldUpdates.ToList();
                vm.Preferences.SkippedVersions = new(expected.SkippedVersions);
            }
            Navigate("Settings");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
            TextBox Field(string name) => VisualDescendants<TextBox>(content).Single(x => AutomationProperties.GetName(x) == name);
            var theme = VisualDescendants<RadioButton>(content).Single(x => x.Content?.ToString() == "Dark");
            var units = VisualDescendants<RadioButton>(content).Single(x => AutomationProperties.GetName(x) == "Decimal size units");
            var trayOption = VisualDescendants<CheckBox>(content).Single(x => x.Content?.ToString()?.StartsWith("Keep monitoring") == true);
            var protection = VisualDescendants<Expander>(content).Single(x => x.Header?.ToString() == "Protected locations"); protection.IsExpanded = true; UpdateLayout();
            if (save)
            {
                theme.IsChecked = true; units.IsChecked = true; trayOption.IsChecked = true;
                Field("History retention days").Text = "21"; Field("Sustained CPU threshold percent").Text = "83";
                Field("Memory usage threshold percent").Text = "93"; Field("Sustained duration seconds").Text = "60";
                Field("Protected locations").Text = expected.ProtectedPaths[0];
                var button = VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Save preferences");
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check("actual Save preferences reports a disk save", settingsSaveFeedback?.Text == "Saved to disk · custom profile" && store.IsPersistent);
            }
            var actual = vm.Preferences;
            Check("saved appearance and units survive cold startup", actual.Theme == expected.Theme && actual.SizeUnits == expected.SizeUnits && theme.IsChecked == true && units.IsChecked == true);
            Check("saved tray policy retention and thresholds survive cold startup", actual.MonitorInTray == expected.MonitorInTray && trayOption.IsChecked == true
                && actual.RetentionDays == expected.RetentionDays && actual.CpuThreshold == expected.CpuThreshold
                && actual.AvailableMemoryThresholdPercent == expected.AvailableMemoryThresholdPercent && actual.SustainedSeconds == expected.SustainedSeconds
                && Field("Sustained duration seconds").Text == "60" && Field("History retention days").Text == "21" && Field("Memory usage threshold percent").Text == "93");
            Check("protected paths and update decisions survive cold startup", actual.ProtectedPaths.SequenceEqual(expected.ProtectedPaths)
                && actual.HeldUpdates.SequenceEqual(expected.HeldUpdates) && actual.SkippedVersions.GetValueOrDefault("Demo.RestartSkipped") == "2.4.0");
            Check("custom profile identity remains visible and exact", !IsStandardProfile && dataDirectory == Path.GetFullPath(dataDirectory));
            if (save)
            {
                Field("Sustained duration seconds").Text = "invalid";
                VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Save preferences").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check("invalid edits cannot overwrite previously saved settings", settingsSaveFeedback?.Text.Contains("Use CPU") == true && store.LoadPreferences().SustainedSeconds == 60);
                Field("Sustained duration seconds").Text = "60"; Field("Memory usage threshold percent").Text = "10";
                VisualDescendants<Button>(content).Single(x => AutomationProperties.GetName(x) == "Save preferences").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check("memory usage validation preserves the equivalent saved availability threshold", settingsSaveFeedback?.Text.Contains("memory usage 70–99%") == true && store.LoadPreferences().AvailableMemoryThresholdPercent == 7);
            }
        }
        catch (Exception error) { passed = false; results.Add(new { name = "settings restart verification", passed = false, detail = error.ToString() }); }
        finally
        {
            File.WriteAllText(Path.Combine(dataDirectory, save ? "settings-save-verification.json" : "settings-load-verification.json"), JsonSerializer.Serialize(new {
                passed, stage = save ? "Save" : "Cold load", processId = Environment.ProcessId, workingDirectory = Environment.CurrentDirectory,
                dataDirectory, version = typeof(App).Assembly.GetName().Version?.ToString(), tests = results,
                scope = "Isolated generated profile only. No cleanup, installed-app change, actual notification or tray transition. No reboot simulated." }, new JsonSerializerOptions { WriteIndented = true }));
            Quit(); Environment.ExitCode = passed ? 0 : 1;
        }
    }
}
