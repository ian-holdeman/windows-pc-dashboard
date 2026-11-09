using System.ComponentModel;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal sealed class OwnedBrowser : IDisposable
{
    private readonly SafeFileHandle job;
    private Cdp? cdp;
    private bool disposed, endpointVerified;
    internal bool ForcedTermination { get; private set; }
    private static int forcedTerminationCount;
    internal static int ForcedTerminationCount => Volatile.Read(ref forcedTerminationCount);
    internal bool GracefulExit { get; private set; }
    internal int BrowserPid { get; private set; }
    internal string ProductVersion { get; private set; } = "";
    internal uint ActiveProcesses
    {
        get
        {
            if (disposed) return 0;
            if (!Native.QueryInformationJobObject(job, 1, out var info, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return info.ActiveProcesses;
        }
    }
    internal OwnedBrowser(string executable, string profile)
    {
        Directory.CreateDirectory(profile);
        string portFile = Path.Combine(profile, "DevToolsActivePort");
        if (File.Exists(portFile)) File.Delete(portFile); // Only this generated, exclusively owned user-data directory.
        job = Native.CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limit = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE; no breakaway.
        if (!Native.SetInformationJobObject(job, 9, ref limit, (uint)Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception(Marshal.GetLastWin32Error());
        string[] arguments = ["--headless=new", "--enable-automation", "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
            "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check", "--disable-background-networking", "--disable-component-update",
            "--disable-sync", "--disable-domain-reliability", "--disable-client-side-phishing-detection", "--safebrowsing-disable-auto-update",
            "--disable-breakpad", "--disable-crash-reporter", "--no-proxy-server", "--disable-features=MediaRouter,OptimizationHints,AutofillServerCommunication",
            "--host-resolver-rules=MAP *.pcdashboard.test 127.0.0.1, MAP * ^NOTFOUND, EXCLUDE localhost", "about:blank"];
        var command = new StringBuilder(string.Join(' ', new[] { executable }.Concat(arguments).Select(Quote)));
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>(), Flags = 1, ShowWindow = 0 };
        ProcessInformation process = default;
        try
        {
            if (!Native.CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000004, IntPtr.Zero, profile, ref startup, out process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            // Assign while suspended: none of the new browser's descendants can escape into an untracked process tree.
            if (!Native.AssignProcessToJobObject(job, process.Process))
            {
                int error = Marshal.GetLastWin32Error();
                _ = Native.TerminateProcess(process.Process, 2); MarkForcedTermination();
                throw new Win32Exception(error);
            }
            if (Native.ResumeThread(process.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch { if (ActiveProcesses > 0) { MarkForcedTermination(); _ = Native.TerminateJobObject(job, 2); } job.Dispose(); disposed = true; throw; }
        finally { if (process.Thread != IntPtr.Zero) Native.CloseHandle(process.Thread); if (process.Process != IntPtr.Zero) Native.CloseHandle(process.Process); }
    }
    internal async Task ConnectAsync(string profile, CancellationToken ct)
    {
        string path = Path.Combine(profile, "DevToolsActivePort"); string[]? lines = null;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            ct.ThrowIfCancellationRequested();
            if (ActiveProcesses == 0) throw new InvalidOperationException("The generated browser exited before its debug endpoint became available.");
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length is > 0 and < 1024)
                {
                    lines = File.ReadAllLines(path); if (lines.Length == 2) break;
                }
            }
            catch (IOException) { }
            await Task.Delay(100, ct);
        }
        if (lines?.Length != 2 || !int.TryParse(lines[0], out int port) || port is < 1 or > 65535
            || !lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal) || !Guid.TryParse(lines[1][18..], out _))
            throw new InvalidOperationException("A bounded endpoint from the generated browser profile was not found.");
        cdp = new(); await cdp.ConnectAsync(new Uri("ws://127.0.0.1:" + port + lines[1]), ct);
        var processes = await cdp.CallAsync("SystemInfo.getProcessInfo", null, null, ct);
        var browser = processes.GetProperty("processInfo").EnumerateArray().Single(x => x.GetProperty("type").GetString() == "browser");
        BrowserPid = browser.GetProperty("id").GetInt32();
        using var current = Process.GetProcessById(BrowserPid);
        if (!Native.IsProcessInJob(current.Handle, job, out bool inJob) || !inJob) throw new InvalidOperationException("The debug endpoint is not owned by the generated browser job.");
        var command = await cdp.CallAsync("Browser.getBrowserCommandLine", null, null, ct);
        if (!command.GetProperty("arguments").EnumerateArray().Any(argument => argument.GetString() == "--user-data-dir=" + profile))
            throw new InvalidOperationException("The browser did not confirm the exact generated user-data directory.");
        endpointVerified = true;
        ProductVersion = (await cdp.CallAsync("Browser.getVersion", null, null, ct)).GetProperty("product").GetString() ?? "";
    }
    internal async Task<string> CreatePageAsync(CancellationToken ct)
    {
        EnsureOwned(); var target = await cdp!.CallAsync("Target.createTarget", new { url = "about:blank" }, null, ct);
        var attached = await cdp.CallAsync("Target.attachToTarget", new { targetId = target.GetProperty("targetId").GetString(), flatten = true }, null, ct);
        string session = attached.GetProperty("sessionId").GetString()!;
        await cdp.CallAsync("Page.enable", null, session, ct); return session;
    }
    internal async Task NavigateAsync(string session, Uri uri, CancellationToken ct)
    {
        EnsureOwned();
        if (uri.Scheme != "http" || !FixtureServer.Hosts.Contains(uri.Host)) throw new InvalidOperationException("Only the generated local fixture hosts may be navigated.");
        var result = await cdp!.CallAsync("Page.navigate", new { url = uri.AbsoluteUri }, session, ct);
        if (result.TryGetProperty("errorText", out _)) throw new InvalidOperationException("Local generated page navigation failed.");
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            string state = await EvaluateAsync(session, "location.href + '|' + document.readyState", ct);
            if (state == uri.AbsoluteUri + "|complete") return;
            await Task.Delay(75, ct);
        }
        throw new InvalidOperationException("The generated local page did not become ready.");
    }
    internal async Task<string> EvaluateAsync(string session, string expression, CancellationToken ct)
    {
        EnsureOwned();
        var result = await cdp!.CallAsync("Runtime.evaluate", new { expression, returnByValue = true }, session, ct);
        if (result.TryGetProperty("exceptionDetails", out _)) throw new InvalidOperationException("Generated fixture page evaluation failed.");
        return result.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : "";
    }
    internal async Task CloseGracefullyAsync(CancellationToken ct)
    {
        EnsureOwned();
        using var closeBound = CancellationTokenSource.CreateLinkedTokenSource(ct); closeBound.CancelAfter(TimeSpan.FromSeconds(5));
        try { await cdp!.CallAsync("Browser.close", null, null, closeBound.Token); }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException) { }
        var watch = Stopwatch.StartNew();
        while (ActiveProcesses != 0 && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(100, ct);
        GracefulExit = ActiveProcesses == 0;
        if (!GracefulExit) throw new InvalidOperationException("The generated browser did not close its complete process tree gracefully.");
        cdp?.Dispose(); cdp = null;
    }
    private void EnsureOwned() { if (!endpointVerified || cdp == null) throw new InvalidOperationException("Generated browser ownership was not verified."); }
    internal async Task<bool> StopFailedFixtureAsync()
    {
        if (disposed || ActiveProcesses == 0) return true;
        if (endpointVerified && cdp != null)
        {
            try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); await CloseGracefullyAsync(timeout.Token); return true; }
            catch { }
        }
        // Failure cleanup is restricted to the new suspended-and-assigned job. It can never target an existing user browser.
        MarkForcedTermination();
        if (!Native.TerminateJobObject(job, 2)) return false;
        var watch = Stopwatch.StartNew();
        while (ActiveProcesses != 0 && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(100);
        return ActiveProcesses == 0;
    }
    private void MarkForcedTermination() { if (!ForcedTermination) { ForcedTermination = true; Interlocked.Increment(ref forcedTerminationCount); } }
    public void Dispose() { if (disposed) return; if (ActiveProcesses != 0) MarkForcedTermination(); cdp?.Dispose(); job.Dispose(); disposed = true; }
    private static string Quote(string value)
    {
        var result = new StringBuilder("\""); int slashes = 0;
        foreach (char character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') { result.Append('\\', slashes * 2 + 1); result.Append('"'); }
            else { result.Append('\\', slashes); result.Append(character); }
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { public long PerProcess, PerJob; public uint Flags; public UIntPtr MinimumWorkingSet, MaximumWorkingSet; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { public BasicLimits Basic; public IoCounters Io; public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
    [StructLayout(LayoutKind.Sequential)] private struct Accounting { public long User, Kernel, PeriodUser, PeriodKernel; public uint Faults, TotalProcesses, ActiveProcesses, Terminated; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo { public uint Size; public string? Reserved, Desktop, Title; public uint X, Y, XSize, YSize, XChars, YChars, FillAttribute, Flags; public ushort ShowWindow, ReservedSize; public IntPtr ReservedBytes, StdInput, StdOutput, StdError; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, uint length, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsProcessInJob(IntPtr process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool inJob);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool TerminateJobObject(SafeFileHandle job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);
    }
}

internal sealed class Cdp : IDisposable
{
    private readonly ClientWebSocket socket = new(); private int sequence;
    internal Task ConnectAsync(Uri endpoint, CancellationToken ct) => socket.ConnectAsync(endpoint, ct);
    internal async Task<JsonElement> CallAsync(string method, object? parameters, string? session, CancellationToken ct)
    {
        int id = ++sequence;
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new { }, ["sessionId"] = session }.Where(pair => pair.Value != null).ToDictionary());
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, ct);
        byte[] buffer = new byte[32 * 1024];
        while (true)
        {
            using var data = new MemoryStream(); WebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer, ct);
                if (frame.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Generated browser debug endpoint closed.");
                if (data.Length + frame.Count > 1024 * 1024) throw new InvalidOperationException("Generated browser protocol response exceeded its bound.");
                data.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);
            using var message = JsonDocument.Parse(data.ToArray());
            if (!message.RootElement.TryGetProperty("id", out var found) || found.GetInt32() != id) continue;
            if (message.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException("Browser protocol rejected " + method + ": " + error.GetProperty("message").GetString());
            return message.RootElement.GetProperty("result").Clone();
        }
    }
    public void Dispose() => socket.Dispose();
}
