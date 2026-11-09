using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using PcDashboard.Core;

namespace PcDashboard.App;
public sealed class TrendChart : FrameworkElement
{
    public IReadOnlyList<(DateTimeOffset Time, double? Value)> Points { get; set; } = Array.Empty<(DateTimeOffset, double?)>();
    public string Unit { get; set; } = "%";
    public double? FixedMaximum { get; set; }
    public Color? AccentColor { get; set; }
    public DateTimeOffset ReferenceTime { get; set; } = DateTimeOffset.UtcNow;
    public TimeSpan WindowDuration { get; set; } = TimeSpan.FromMinutes(3);
    public string WindowLabel { get; set; } = "recent 3 min";
    public TimeSpan MaximumConnectedGap { get; set; } = TimeSpan.FromSeconds(12);
    public TrendChart()
    {
        Height = 150; MinWidth = 100; Focusable = true;
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }
    protected override AutomationPeer OnCreateAutomationPeer() => new TrendChartAutomationPeer(this);
    public void SetTimeline(IEnumerable<TimelinePoint> timeline, IClock clock)
    {
        // Project elapsed acquisition time onto one display anchor. UTC clock adjustments must not distort the trend.
        long now = clock.Timestamp;
        ReferenceTime = clock.UtcNow;
        Points = timeline.Select(point => (ReferenceTime - clock.Elapsed(point.AcquiredTicks, now), point.Value)).ToArray();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var muted = (Brush)FindResource("MutedBrush");
        var line = new Pen((Brush)FindResource("BorderBrush"), 1);
        var color = SystemParameters.HighContrast ? SystemColors.HighlightColor : AccentColor ?? ((SolidColorBrush)FindResource("AccentBrush")).Color;
        var accent = new Pen(new SolidColorBrush(color), 2);
        if (IsKeyboardFocused)
            dc.DrawRectangle(null, new Pen(SystemColors.HighlightBrush, 2) { DashStyle = DashStyles.Dash },
                new Rect(1, 1, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 2)));
        double width = Math.Max(1, ActualWidth - 65), height = ActualHeight - 30;
        var end = ReferenceTime;
        double windowSeconds = Math.Max(1, WindowDuration.TotalSeconds);
        var visiblePoints = Points.Where(p => p.Time <= end && (end - p.Time).TotalSeconds <= windowSeconds).ToArray();
        var values = visiblePoints.Where(p => p.Value.HasValue).Select(p => p.Value!.Value).ToArray();
        double max = Math.Max(1, FixedMaximum ?? values.DefaultIfEmpty(1).Max() * 1.1);
        double min = FixedMaximum.HasValue ? 0 : Math.Min(0, values.DefaultIfEmpty(0).Min() * 1.1);
        double range = max - min;
        AutomationProperties.SetName(this, values.Length == 0 ? "No measurements in " + WindowLabel : $"{WindowLabel}, {Unit}. Minimum {values.Min():0.#}, maximum {values.Max():0.#}. Gaps indicate missing coverage.");
        for (int n = 0; n <= 2; n++)
        {
            double y = 10 + n * (height - 10) / 2;
            dc.DrawLine(line, new Point(52, y), new Point(52 + width, y));
            DrawText(dc, (max - range * n / 2).ToString("0.#", CultureInfo.CurrentCulture), muted, new Point(0, y - 7));
        }
        DrawText(dc, Unit + "  ·  " + WindowLabel, muted, new Point(52, height + 8));
        if (visiblePoints.Length == 0) { DrawText(dc, Points.Count == 0 ? "Waiting for fresh samples" : "No observations in this window", muted, new Point(66, 45)); return; }
        Point? previous = null; DateTimeOffset? previousTime = null;
        foreach (var item in visiblePoints)
        {
            double age = (end - item.Time).TotalSeconds;
            if (item.Value is null) { previous = null; continue; }
            var p = new Point(52 + width * Math.Clamp(1 - age / windowSeconds, 0, 1), height - Math.Clamp((item.Value.Value - min) / range, 0, 1) * (height - 10));
            var interval = previousTime.HasValue ? item.Time - previousTime.Value : TimeSpan.MaxValue;
            if (previous.HasValue && interval >= TimeSpan.Zero && interval <= MaximumConnectedGap)
            {
                var area = new StreamGeometry(); using (var ctx = area.Open()) { ctx.BeginFigure(new Point(previous.Value.X, height), true, true); ctx.LineTo(previous.Value, true, false); ctx.LineTo(p, true, false); ctx.LineTo(new Point(p.X, height), true, false); }
                if (!SystemParameters.HighContrast) dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(55, color.R, color.G, color.B), Color.FromArgb(3, color.R, color.G, color.B), 90), null, area);
                dc.DrawLine(accent, previous.Value, p);
            }
            dc.DrawEllipse(accent.Brush, null, p, 1.5, 1.5);
            previous = p; previousTime = item.Time;
        }
    }
    private void DrawText(DrawingContext dc, string text, Brush color, Point location) => dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, color, VisualTreeHelper.GetDpi(this).PixelsPerDip), location);

    private sealed class TrendChartAutomationPeer(TrendChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(TrendChart);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
        protected override string GetLocalizedControlTypeCore() => "chart";
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        protected override string GetNameCore()
        {
            string description = AutomationProperties.GetName(Owner);
            string label = AutomationProperties.GetLabeledBy(Owner) is { } labeledBy
                ? (UIElementAutomationPeer.FromElement(labeledBy) ?? UIElementAutomationPeer.CreatePeerForElement(labeledBy))?.GetName() ?? "" : "";
            return (string.IsNullOrWhiteSpace(label) ? "" : label + ". ")
                + (string.IsNullOrWhiteSpace(description) ? "Chart. No measurements available." : description);
        }
        protected override string GetHelpTextCore() => "Read-only sampled trend. Missing measurements are gaps, not zero.";
    }
}
