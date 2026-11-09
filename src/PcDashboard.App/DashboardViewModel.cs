using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using PcDashboard.Core;

namespace PcDashboard.App;
public sealed class DashboardViewModel : INotifyPropertyChanged
{
    public MetricEngine Engine { get; }
    public UserPreferences Preferences { get; }
    public InventorySnapshot? Inventory { get; set; }
    public string CurrentPage { get; set; } = "Overview";
    public string ProviderStatus { get; set; } = "Connecting to Windows…";
    public bool IsCollecting { get; set; }
    public bool Investigating { get; set; }
    public string InvestigationStatus { get; set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public DashboardViewModel(IClock clock, UserPreferences preferences) { Preferences = preferences; Engine = new MetricEngine(clock, preferences); }
    public void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
