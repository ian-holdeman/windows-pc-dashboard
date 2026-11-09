using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PcDashboard.Core;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private StackPanel DevicesPage()
    {
        var page = Page("Devices");
        var toolbar = new WrapPanel();
        toolbar.Children.Add(CompactButton("← Overview", () => Navigate("Overview")));
        toolbar.Children.Add(CompactButton("Drive reliability", () => Navigate("Drive reliability")));
        toolbar.Children.Add(CompactButton("Hardware events", () => Navigate("Hardware events"))); page.Children.Add(toolbar);
        if (vm.Inventory is not { } data) { page.Children.Add(Text(inventoryBusy ? "Loading inventory…" : "Use Refresh to load device inventory.", 12, false, true)); return page; }
        page.Children.Add(Text(data.OsDescription, 14, true));
        page.Children.Add(Text(data.RestartStatus, 12, false, true));
        var hardware = Table(("Hardware", "Kind", 100), ("Device", "Name", 330), ("Details", "Details", 260));
        hardware.Height = Math.Clamp(38 + data.Devices.Count * 36, 80, 300); hardware.ItemsSource = data.Devices; page.Children.Add(hardware);
        var inspect = CompactButton("Inspect selected device", () =>
        {
            if (hardware.SelectedItem is not DeviceInfo device) return;
            ShowReadOnlyDialog("Device information", Section(device.Name, device.Details, device.Quality + " · " + device.Source, "Checked " + device.CheckedUtc.ToLocalTime().ToString("g"), device.Id));
        }); inspect.IsEnabled = false; hardware.SelectionChanged += (_, _) => inspect.IsEnabled = hardware.SelectedItem is DeviceInfo; page.Children.Add(inspect);
        var volumeTitle = Text("Volumes", 17, true); volumeTitle.Margin = new Thickness(0, 16, 0, 3); page.Children.Add(volumeTitle);
        foreach (var volume in data.Volumes)
        {
            var row = new DockPanel();
            var history = CompactButton("Free-space history", () => ShowVolumeCapacity(volume)); DockPanel.SetDock(history, Dock.Right); row.Children.Add(history);
            row.Children.Add(Text(volume.Name + "  ·  " + Bytes(volume.FreeBytes) + " free / " + Bytes(volume.TotalBytes), 13)); page.Children.Add(row);
        }
        var coverage = new StackPanel();
        if (data.SecurityChecks.Count > 0)
        {
            bool securityCurrent = inventoryAcquiredAt.HasValue && clock.Elapsed(inventoryAcquiredAt.Value, clock.Timestamp) is var age && age >= TimeSpan.Zero && age <= TimeSpan.FromMinutes(15);
            coverage.Children.Add(Text((securityCurrent ? "Checked " : "Earlier check · refresh inventory · ") + data.CheckedUtc.ToLocalTime().ToString("g"), 12, false, true));
            var security = Table(("Windows Security", "Category", 180), ("Reported state", "Status", 170));
            security.Height = 42 + data.SecurityChecks.Count * 34; security.ItemsSource = data.SecurityChecks.Select(s => new { s.Category, Status = s.Status + (securityCurrent ? "" : " · earlier") }); coverage.Children.Add(security);
        }
        coverage.Children.Add(CompactButton("Windows Security ↗", () => OpenSettings("ms-settings:windowsdefender")));
        coverage.Children.Add(new Expander { Header = "Security provider details", Content = Text(data.SecurityStatus + "\nCategory state does not verify a clean malware scan.", 12, false, true) });
        coverage.Children.Add(Section("Windows updates", data.UpdateStatus, "Support / ESU: unverified"));
        coverage.Children.Add(Text(string.Join("\n", data.Limitations), 12, false, true));
        page.Children.Add(new Expander { Header = "Coverage & unavailable checks", Margin = new Thickness(0, 14, 0, 0), Content = coverage });
        return page;
    }
}
