using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;
public partial class App : Application
{
    private Mutex? instanceMutex;
    internal DashboardHandoff? StartupHandoff { get; private set; }
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        int dataArgument = Array.IndexOf(e.Args, "--data-dir");
        string dataPath = DashboardLifecycle.DataDirectory(e.Args);
        if ((e.Args.Contains("--verify-lifecycle") || e.Args.Contains("--verify-ui") || IsSettingsVerification(e.Args)) && (dataArgument < 0 || dataPath.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcDashboard"), StringComparison.OrdinalIgnoreCase)))
        { MessageBox.Show("Verification requires an explicit isolated data folder.", "PC Dashboard"); Shutdown(2); return; }
        try
        {
            StartupHandoff = DashboardLifecycle.ReadHandoff(dataPath, e.Args);
            if (!DashboardLifecycle.AcknowledgeAndWaitForPredecessor(dataPath, e.Args, StartupHandoff)) { Shutdown(2); return; }
            instanceMutex = new Mutex(true, DashboardLifecycle.InstanceName(dataPath), out bool created);
            if (!created) { instanceMutex.Dispose(); instanceMutex = null; MessageBox.Show("PC Dashboard is already running for this data folder. Open its window or use its tray icon.", "PC Dashboard"); Shutdown(); return; }
        }
        catch (UnauthorizedAccessException) { MessageBox.Show("Another dashboard instance or Windows access rules prevent this data folder from opening. Close the existing instance and retry.", "PC Dashboard"); Shutdown(); return; }
        catch (Exception error) when (error is InvalidDataException or IOException or System.ComponentModel.Win32Exception)
        { MessageBox.Show("The dashboard handoff could not complete. Reopen PC Dashboard.\n\n" + error.Message, "PC Dashboard"); Shutdown(2); return; }
        DispatcherUnhandledException += (_, args) => {
            (MainWindow as PcDashboard.App.MainWindow)?.PauseMaintenanceAfterUnexpectedError(args.Exception);
            MessageBox.Show("An unexpected error occurred. Maintenance is paused. Reopen PC Dashboard and check History before retrying an action.\n\n" + args.Exception.GetType().Name, "PC Dashboard");
            args.Handled = true;
        };
        var window = new MainWindow(e.Args);
        MainWindow = window;
        window.Show();
    }
    internal static bool IsSettingsVerification(string[] args) => args.Contains("--verify-settings-save") || args.Contains("--verify-settings-load");
    protected override void OnExit(ExitEventArgs e)
    {
        if (instanceMutex is not null) { try { instanceMutex.ReleaseMutex(); } catch (ApplicationException) { } instanceMutex.Dispose(); }
        base.OnExit(e);
    }
    public static void ApplyTheme(string theme)
    {
        bool dark = theme == "Dark";
        if (theme == "System")
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        var colors = dark ? new[] { "#171C23", "#202731", "#E6EBF1", "#A8B3C1", "#35404E", "#79C9B9", "#29473F" }
            : new[] { "#F6F7F9", "#FFFFFF", "#202731", "#606B7A", "#DEE3EA", "#226B63", "#E1EFEC" };
        string[] names = { "BackgroundBrush", "SurfaceBrush", "TextBrush", "MutedBrush", "BorderBrush", "AccentBrush", "SelectionBrush" };
        for (int i = 0; i < names.Length; i++) Current.Resources[names[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        Current.Resources["SelectionTextBrush"] = Current.Resources["TextBrush"];
        if (SystemParameters.HighContrast)
        {
            Current.Resources["BackgroundBrush"] = SystemColors.WindowBrush;
            Current.Resources["SurfaceBrush"] = SystemColors.WindowBrush;
            Current.Resources["TextBrush"] = SystemColors.WindowTextBrush;
            Current.Resources["MutedBrush"] = SystemColors.WindowTextBrush;
            Current.Resources["BorderBrush"] = SystemColors.WindowTextBrush;
            Current.Resources["AccentBrush"] = SystemColors.HighlightBrush;
            Current.Resources["SelectionBrush"] = SystemColors.HighlightBrush;
            Current.Resources["SelectionTextBrush"] = SystemColors.HighlightTextBrush;
        }
        foreach (Window window in Current.Windows) ApplyTitleBar(window);
    }
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int enabled = !SystemParameters.HighContrast && Current.Resources["BackgroundBrush"] is SolidColorBrush background && background.Color.R < 100 ? 1 : 0;
        // Per-window chrome only. Older Windows builds may ignore this attribute.
        try { _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)); } catch (DllNotFoundException) { }
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
