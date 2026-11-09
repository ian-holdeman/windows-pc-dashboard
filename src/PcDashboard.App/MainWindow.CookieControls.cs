using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private BrowserCookieOptionsStore? cookieOptionsStore;
    private BrowserPrivacyManager? cookieManager;
    private readonly Dictionary<string, BrowserCookieSource[]> cookieSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CookieAnalysisEntry>> cookieAnalyses = new(StringComparer.Ordinal);
    private readonly HashSet<string> analyzedCleanupCategories = new(StringComparer.Ordinal);
    private sealed record CookieAnalysisEntry(string CategoryId, BrowserCookieSource Source, BrowserCookieAnalysis Analysis);
    private sealed record CookieRangeChoice(BrowserCookieRange Value, string Label);
    private BrowserCookieOptionsStore CookieControlsStore => cookieOptionsStore ??= new(dataDirectory);

    private void ConfigureCookieCleanup(IEnumerable<CleanupCategory> categories, ICleanupProcessGuard guard)
    {
        cookieManager = new(guard); cookieSources.Clear(); cookieAnalyses.Clear(); analyzedCleanupCategories.Clear();
        foreach (var category in categories.Where(BrowserCookieFiles.IsCookieCategory))
        {
            cookieSources[category.Id] = category.Targets.Where(t => t.ExactFile && BrowserCookieFiles.IsDatabase(t.Path))
                .Select(t => new BrowserCookieSource(category.Id + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t.Path)))[..12],
                    category.Name, category.ApplicationKey == "firefox" ? BrowserCookieFamily.Firefox : BrowserCookieFamily.Chromium, t.Path, category)).ToArray();
        }
    }
    private CookieAnalysisEntry[] SelectedCookiePlans() => cookieAnalyses.Where(pair => cleanupSelected.Contains(pair.Key))
        .SelectMany(pair => pair.Value).Where(row => row.Analysis.Supported && row.Analysis.Plan is { Summary.SelectedCookies: > 0 }).ToArray();
    private string? CookieCategoryStatus(string categoryId)
    {
        if (!cookieAnalyses.TryGetValue(categoryId, out var analyses)) return null;
        int selected = analyses.Sum(x => x.Analysis.Plan?.Summary.SelectedCookies ?? 0);
        bool held = analyses.Any(x => !x.Analysis.Supported);
        return CookieCountLabel(selected) + " · " + (held ? selected > 0 ? "Partial" : "Held" : "Ready");
    }
    private static string CookieCountLabel(int count) => count.ToString("N0") + (count == 1 ? " cookie" : " cookies");
    private async Task AnalyzeSelectedCookiesAsync(IEnumerable<string> categoryIds, CancellationToken ct)
    {
        var options = CookieControlsStore.Load();
        int sourcesChecked = 0, recordsRetained = 0;
        foreach (string categoryId in categoryIds.Where(cookieSources.ContainsKey))
        {
            ct.ThrowIfCancellationRequested(); var entries = new List<CookieAnalysisEntry>(); cookieAnalyses[categoryId] = entries;
            foreach (var source in cookieSources[categoryId])
            {
                ct.ThrowIfCancellationRequested();
                var analysis = sourcesChecked >= 32 || recordsRetained >= 100000
                    ? new BrowserCookieAnalysis(false, "Cookie analysis limit reached; select fewer profiles for this run.", null)
                    : CookieControlsStore.HasUsableOptions
                    ? await cookieManager!.AnalyzeAsync(source, options, ct, vm.Preferences.ProtectedPaths.ToArray())
                    : new BrowserCookieAnalysis(false, "Cookie controls are unavailable or changed. Open Cookie controls, review the keep list and save before analysis.", null);
                sourcesChecked++;
                if (analysis.Plan is { } plan)
                {
                    if (recordsRetained + plan.Summary.TotalCookies > 100000) analysis = new(false, "Cookie record limit reached; select fewer profiles for this run.", null);
                    else recordsRetained += plan.Summary.TotalCookies;
                }
                entries.Add(new(categoryId, source, analysis));
            }
            analyzedCleanupCategories.Add(categoryId);
        }
    }
    private void ClearCleanupAnalysis()
    {
        cleanupScan = null; cleanupFiles.Clear(); cookieAnalyses.Clear(); analyzedCleanupCategories.Clear();
    }
    private static string CookieRangeLabel(BrowserCookieRange range) => range switch {
        BrowserCookieRange.LastHour => "Past hour", BrowserCookieRange.Last24Hours => "Past 24 hours",
        BrowserCookieRange.Last7Days => "Past 7 days", BrowserCookieRange.Last4Weeks => "Past 4 weeks", _ => "All time"
    };
    private void EditCookieControls()
    {
        if (cleanupDiscovering || cleanupCancellation is not null || maintenanceBusy) return;
        var current = CookieControlsStore.Load();
        var dialog = new Window { Title = "Cookie controls", Owner = this, Width = 560, Height = 510, MinWidth = 460, MinHeight = 430, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush"); dialog.SourceInitialized += (_, _) => App.ApplyTitleBar(dialog);
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(Text("Cookies created", 12, false, true));
        var range = new ComboBox { ItemsSource = Enum.GetValues<BrowserCookieRange>().Select(value => new CookieRangeChoice(value, CookieRangeLabel(value))),
            DisplayMemberPath = "Label", SelectedValuePath = "Value", SelectedValue = current.Range, Margin = new Thickness(0, 4, 0, 12) };
        AutomationProperties.SetName(range, "Cookie creation time range"); body.Children.Add(range);
        body.Children.Add(Text("Keep cookies for", 12, false, true));
        var keep = Input("Domains whose cookies must be kept", string.Join(Environment.NewLine, current.KeepDomains));
        keep.AcceptsReturn = true; keep.Height = 150; keep.MaxLength = 32768; keep.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; body.Children.Add(keep);
        var help = Text("One domain per line, such as example.com. Subdomains are included. This applies to cookie records only; cache and history choices are separate.", 12, false, true); help.TextWrapping = TextWrapping.Wrap; body.Children.Add(help);
        var error = Text(CookieControlsStore.LastNotice ?? "", 12); error.TextWrapping = TextWrapping.Wrap; body.Children.Add(error);
        var controls = new WrapPanel();
        controls.Children.Add(CompactButton("Save controls", () => {
            try
            {
                var options = new BrowserCookieOptions((BrowserCookieRange)range.SelectedValue,
                    keep.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                bool saved = CookieControlsStore.Save(options);
                ClearCleanupAnalysis(); cleanupStatus = saved ? "Cookie controls saved · analyze your selection again." : CookieControlsStore.LastNotice ?? "Cookie controls are session-only.";
                dialog.Close(); RefreshCleanupPage();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException) { error.Text = ex.Message; }
        }));
        controls.Children.Add(CompactButton("Cancel", () => dialog.Close())); body.Children.Add(controls);
        dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; dialog.ShowDialog();
    }
    private void AddCookieCategoryDetails(StackPanel body, CleanupCategory category)
    {
        if (!cookieSources.ContainsKey(category.Id)) return;
        var options = CookieControlsStore.Load();
        body.Children.Add(Text("Created: " + CookieRangeLabel(options.Range) + " · " + options.KeepDomains.Count + " domains kept (including subdomains)", 13, true));
        if (cookieAnalyses.TryGetValue(category.Id, out var analyses))
            foreach (var entry in analyses)
            {
                var summary = entry.Analysis.Plan?.Summary;
                body.Children.Add(Text(summary is null ? "Held · " + entry.Analysis.Detail
                    : $"{summary.SelectedCookies:N0} selected · {summary.KeptByDomain:N0} kept by domain · {summary.OutsideTimeRange:N0} outside range · {summary.UnsupportedCookies:N0} preserved as unknown", 12, false, true));
                if (summary is not null) body.Children.Add(Text(entry.Analysis.Detail, 12, false, true));
            }
        else body.Children.Add(Text("Analyze to count matching cookie records. Unknown schemas and in-use databases stay held.", 12, false, true));
    }
    private void AddCookiePlanReview(StackPanel body, CookieAnalysisEntry[] cookies)
    {
        if (cookies.Length == 0) return;
        body.Children.Add(Text("Cookie records", 15, true));
        var options = cookies[0].Analysis.Plan!.Options;
        var description = Text("Created: " + CookieRangeLabel(options.Range) + " · Keep: " + (options.KeepDomains.Count == 0 ? "no domain exclusions" : string.Join(", ", options.KeepDomains))
            + ". Selected cookies are removed permanently and may sign you out. Other records remain. Database size may not decrease.", 12, false, true);
        description.TextWrapping = TextWrapping.Wrap; body.Children.Add(description);
        var rows = cookies.Select(entry => new { Profile = entry.Source.Label, Selected = entry.Analysis.Plan!.Summary.SelectedCookies,
            Kept = entry.Analysis.Plan.Summary.TotalCookies - entry.Analysis.Plan.Summary.SelectedCookies, Database = entry.Source.DatabasePath }).ToArray();
        var table = Table(("Profile", "Profile", 240), ("Remove", "Selected", 70), ("Preserve", "Kept", 80), ("Database", "Database", 260));
        table.Height = Math.Clamp(42 + rows.Length * 34, 80, 170); table.ItemsSource = rows; body.Children.Add(table);
        var exactPath = Text("", 12, false, true); exactPath.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetName(exactPath, "Selected cookie database");
        table.SelectionChanged += (_, _) => { int selectedIndex = table.SelectedIndex; exactPath.Text = selectedIndex >= 0 ? rows[selectedIndex].Database : ""; };
        table.SelectedIndex = 0; body.Children.Add(exactPath);
    }
    private bool CurrentCookieControlsMatch(BrowserCookiePlan plan)
    {
        var current = CookieControlsStore.Load();
        return CookieControlsStore.HasUsableOptions && current.Range == plan.Options.Range && current.KeepDomains.SequenceEqual(plan.Options.KeepDomains, StringComparer.Ordinal);
    }
}
