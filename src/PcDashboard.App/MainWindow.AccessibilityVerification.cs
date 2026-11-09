using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    /// <summary>In-process checks on the real Demo window. Never sends OS input or invokes maintenance commands.</summary>
    private async Task RunAccessibilityVerification(Action<string, bool, string> assert)
    {
        string originalPage = vm.CurrentPage, originalCategory = activityCategory;
        double originalWidth = Width, originalHeight = Height;
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            await Task.Delay(30);
            UpdateLayout();
        }
        static AutomationPeer? Peer(UIElement element) => UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        static string Name(UIElement element) => Peer(element)?.GetName() ?? "";
        static bool InTree(DependencyObject item, DependencyObject root)
        {
            for (DependencyObject? cursor = item; cursor != null; cursor = VisualTreeHelper.GetParent(cursor)) if (ReferenceEquals(cursor, root)) return true;
            return false;
        }
        bool InViewport(FrameworkElement element)
        {
            if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            var bounds = element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize));
            return bounds.Left >= -1 && bounds.Right <= ActualWidth + 1 && bounds.Top >= -1 && bounds.Bottom <= ActualHeight + 1;
        }
        async Task KeyCategory(Key key)
        {
            if (Keyboard.FocusedElement is not UIElement focused) throw new InvalidOperationException("Category keyboard focus was lost.");
            var source = PresentationSource.FromVisual(focused) ?? throw new InvalidOperationException("Demo focus is not attached to the window.");
            // Raise only this window's routed event: no SendInput, SendKeys or cross-application automation.
            focused.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
            await Settle();
        }
        try
        {
            Width = 800; Height = 600; activityCategory = "CPU"; Navigate("Activity"); Activate(); await Settle();
            var routeNames = new[] { "Overview", "Activity", "Updates", "Storage & Apps", "History", "Settings" };
            assert("UIA primary and secondary navigation exposes usable named invoke controls",
                routeNames.All(name => navigation.TryGetValue(name, out var button) && Name(button) == name
                    && Peer(button)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider && Peer(button)!.IsKeyboardFocusable()),
                "Actual WPF button peers were queried for names, keyboard focusability and Invoke providers; no navigation or host action was invoked through them.");

            var categoryControls = VisualDescendants<Button>(content).Where(b => AutomationProperties.GetName(b).EndsWith(" section", StringComparison.Ordinal)).ToArray();
            assert("UIA category controls have distinct names and are visible at 800 by 600",
                categoryControls.Length == ActivityCategories.Length && categoryControls.Select(Name).Distinct().Count() == ActivityCategories.Length
                    && categoryControls.All(b => Peer(b)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider && InViewport(b)),
                "The real category controls fit the minimum target viewport and expose individual Invoke providers.");

            var firstCategory = categoryControls.Single(b => AutomationProperties.GetName(b) == "CPU section");
            firstCategory.Focus(); await Settle();
            bool arrows = ReferenceEquals(Keyboard.FocusedElement, firstCategory);
            var visited = new List<string> { activityCategory };
            for (int i = 1; i < ActivityCategories.Length; i++)
            {
                await KeyCategory(Key.Right); visited.Add(activityCategory);
                arrows &= Keyboard.FocusedElement is Button selected && Name(selected) == ActivityCategories[i] + " section" && InTree(selected, content);
            }
            await KeyCategory(Key.Right); arrows &= activityCategory == "CPU" && Keyboard.FocusedElement is Button wrapped && Name(wrapped) == "CPU section";
            await KeyCategory(Key.Left); arrows &= activityCategory == ActivityCategories[^1] && Keyboard.FocusedElement is Button previous && Name(previous) == ActivityCategories[^1] + " section";
            assert("category arrow navigation preserves real focus through rebuilds and wraps",
                arrows && visited.SequenceEqual(ActivityCategories),
                "Right traversed all five categories, wrapped, and Left wrapped back using routed key events within this Demo window. No OS input was sent.");

            activityCategory = "CPU"; Navigate("Activity"); await Settle();
            var chart = VisualDescendants<TrendChart>(content).Single();
            var chartPeer = Peer(chart);
            assert("the rendered chart is a real named content and control UIA element",
                chartPeer != null && chartPeer.IsControlElement() && chartPeer.IsContentElement() && chartPeer.IsKeyboardFocusable()
                    && chartPeer.GetName().Contains(chart.WindowLabel, StringComparison.Ordinal)
                    && (chartPeer.GetName().Contains(chart.Unit, StringComparison.Ordinal) || chartPeer.GetName().Contains("No measurements", StringComparison.Ordinal))
                    && chartPeer.GetHelpText().Contains("gaps", StringComparison.Ordinal),
                "The chart's actual peer exposes its rendered units/window or no-data state and gap meaning, rather than only an attached label invisible to UIA.");

            var negativeChart = new TrendChart { Width = 400, Height = 150, Unit = "°C", AccentColor = Color.FromRgb(255, 0, 255), ReferenceTime = clock.UtcNow,
                Points = [(clock.UtcNow.AddSeconds(-120), -10), (clock.UtcNow.AddSeconds(-60), 0), (clock.UtcNow, 10)] };
            negativeChart.Measure(new Size(400, 150)); negativeChart.Arrange(new Rect(0, 0, 400, 150)); negativeChart.UpdateLayout();
            var bitmap = new RenderTargetBitmap(400, 150, 96, 96, PixelFormats.Pbgra32); bitmap.Render(negativeChart);
            bool HasPoint(int x, int y)
            {
                byte[] pixels = new byte[7 * 7 * 4]; bitmap.CopyPixels(new Int32Rect(x - 3, y - 3, 7, 7), pixels, 7 * 4, 0);
                for (int i = 0; i < pixels.Length; i += 4) if (pixels[i + 3] > 100 && pixels[i] > 100 && pixels[i + 1] < 30 && pixels[i + 2] > 100) return true;
                return false;
            }
            assert("rendered temperature chart separates negative values from zero",
                HasPoint(164, 115) && HasPoint(275, 65) && Peer(negativeChart)?.GetName().Contains("Minimum -10", StringComparison.Ordinal) == true,
                "A real WPF render of -10,0,+10°C places the negative point below the midrange zero point; previously both clamped to the same zero baseline. No sensor or hardware load was used.");

            Navigate("Settings"); await Settle();
            var editors = VisualDescendants<TextBox>(content).Where(t => t.IsVisible).ToArray();
            assert("UIA settings editors expose names and editable value patterns",
                editors.Length >= 4 && editors.All(t => !string.IsNullOrWhiteSpace(Name(t)) && Peer(t)?.GetPattern(PatternInterface.Value) is IValueProvider),
                "Actual visible retention/threshold TextBox peers expose names and Value providers; values were not changed.");
            var radios = VisualDescendants<RadioButton>(content).Where(t => t.IsVisible).ToArray();
            assert("UIA appearance and size options expose selection state",
                radios.Length >= 5 && radios.All(r => !string.IsNullOrWhiteSpace(Name(r)) && Peer(r)?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider),
                "Actual RadioButton peers expose selected-state patterns; this check does not change themes or system settings.");
            var start = VisualDescendants<Button>(this).First(b => AutomationProperties.GetName(b) == "Settings");
            var save = VisualDescendants<Button>(content).Single(b => AutomationProperties.GetName(b) == "Save preferences");
            start.Focus();
            bool reachedSave = false; var seen = new HashSet<IInputElement>();
            for (int i = 0; i < 150; i++)
            {
                if (Keyboard.FocusedElement is not UIElement current || !seen.Add(current)) break;
                if (ReferenceEquals(current, save)) { reachedSave = true; break; }
                if (!current.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next))) break;
                await Settle();
            }
            assert("keyboard Tab traversal reaches offscreen settings action at 800 by 600",
                reachedSave && InViewport(save),
                "WPF MoveFocus traversed real tab stops without activating any control, and the scroll host brought Save preferences into view.");

            Navigate("Processes"); await Settle();
            var grid = VisualDescendants<DataGrid>(content).Single(); var gridPeer = Peer(grid);
            assert("UIA process table exposes a named grid and scrolling",
                gridPeer != null && !string.IsNullOrWhiteSpace(gridPeer.GetName()) && gridPeer.GetPattern(PatternInterface.Grid) is IGridProvider
                    && gridPeer.GetPattern(PatternInterface.Scroll) is IScrollProvider,
                "Queried the real DataGrid's label and Grid/Scroll providers; no process control was performed.");
            var inspect = VisualDescendants<Button>(content).Single(b => AutomationProperties.GetName(b) == "Inspect selected");
            inspect.BringIntoView(); await Settle();
            assert("process inspection action remains reachable in the small layout", InViewport(inspect) && Peer(inspect)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
                "The actual 800×600 scroll host brings the inspection button fully into view; the action was not invoked.");
        }
        catch (Exception error) { assert("accessibility verification completed without an internal failure", false, error.Message); }
        finally
        {
            Width = originalWidth; Height = originalHeight; activityCategory = originalCategory;
            Navigate(originalPage); await Settle();
        }
    }
}
