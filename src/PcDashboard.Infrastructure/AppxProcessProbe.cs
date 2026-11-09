using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

// C# 5 compatible: the identical embedded source runs in the fixed Windows PowerShell action host immediately before removal.
public static class DashboardPackageProcessProbe
{
    [StructLayout(LayoutKind.Sequential)] private struct Entry { public uint Session; public uint Id; public IntPtr Name; public IntPtr Sid; }
    public static int[] Check(string family) { return Check(family, ""); }
    public static int[] Check(string family, string packageRoot)
    {
        int matches = 0, unknown = 0, unknownOwner = 0;
        string owner;
        using (var identity = WindowsIdentity.GetCurrent()) { if (identity.User == null) return new int[] { 0, 1 }; owner = identity.User.Value; }
        IntPtr buffer; uint count;
        if (!WTSEnumerateProcessesW(IntPtr.Zero, 0, 1, out buffer, out count)) return new int[] { 0, 1 };
        uint session;
        if (!ProcessIdToSessionId((uint)Process.GetCurrentProcess().Id, out session)) { WTSFreeMemory(buffer); return new int[] { 0, 1 }; }
        try
        {
            int size = Marshal.SizeOf(typeof(Entry));
            for (int index = 0; index < count; index++)
            {
                object entryObject = Marshal.PtrToStructure(IntPtr.Add(buffer, index * size), typeof(Entry)) ?? new object();
                if (!(entryObject is Entry)) { unknown++; continue; }
                var entry = (Entry)entryObject;
                // Enumerating other session owners may be denied; they are outside this interactive-user operation.
                if (entry.Session != session || entry.Id == (uint)Process.GetCurrentProcess().Id) continue;
                if (entry.Sid == IntPtr.Zero) { unknownOwner++; continue; }
                if (new SecurityIdentifier(entry.Sid).Value != owner) continue;
                IntPtr handle = OpenProcess(0x1000, false, entry.Id);
                if (handle == IntPtr.Zero)
                {
                    try { using (var process = Process.GetProcessById((int)entry.Id)) { if (!process.HasExited) unknown++; } }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    continue;
                }
                try
                {
                    uint length = 0; int status = GetPackageFamilyNameLength(handle, ref length, IntPtr.Zero);
                    if (status == 15700) continue;
                    if (status != 122 || length == 0 || length > 512) { unknown++; continue; }
                    var name = new StringBuilder((int)length);
                    if (GetPackageFamilyName(handle, ref length, name) != 0) { unknown++; continue; }
                    if (name.ToString().Equals(family, StringComparison.Ordinal)) matches++;
                }
                finally { CloseHandle(handle); }
            }
        }
        finally { WTSFreeMemory(buffer); }
        if (unknownOwner > 0)
        {
            // Protected system owners are not assumed to be idle: query users of every file in this exact package.
            // No RmShutdown or RmRestart API is present in this helper.
            int resourceUsers = CheckResources(packageRoot);
            if (resourceUsers < 0) unknown += unknownOwner;
            else matches += resourceUsers;
        }
        return new int[] { matches, unknown };
    }
    public static int CheckResources(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root) || root.StartsWith("\\\\", StringComparison.Ordinal)) return -1;
        try
        {
            var ancestor = new DirectoryInfo(root);
            while (true)
            {
                if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0) return -1;
                var parent = ancestor.Parent; if (parent == null) break; ancestor = parent;
            }
            var files = new List<string>(); var pending = new Stack<string>(); pending.Push(Path.GetFullPath(root));
            var budget = Stopwatch.StartNew();
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return -1;
                foreach (string path in Directory.GetFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return -1;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path); else files.Add(path);
                    if (files.Count + pending.Count > 10000 || budget.Elapsed.TotalSeconds > 5) return -1;
                }
            }
            if (files.Count == 0) return -1;
            uint session; var key = new StringBuilder(33);
            if (RmStartSession(out session, 0, key) != 0) return -1;
            try
            {
                for (int offset = 0; offset < files.Count; offset += 256)
                {
                    string[] batch = files.GetRange(offset, Math.Min(256, files.Count - offset)).ToArray();
                    if (RmRegisterResources(session, (uint)batch.Length, batch, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return -1;
                }
                uint needed, count = 0, reasons;
                int status = RmGetList(session, out needed, ref count, IntPtr.Zero, out reasons);
                if (reasons != 0) return -1;
                if (status == 0 && needed == 0) return 0;
                if (status == 234 && needed > 0) return (int)Math.Min(needed, 100000);
                return -1;
            }
            finally { RmEndSession(session); }
        }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
        catch (System.Security.SecurityException) { return -1; }
    }
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSEnumerateProcessesW(IntPtr server, uint reserved, uint version, out IntPtr buffer, out uint count);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder name);
    [DllImport("kernel32.dll", EntryPoint = "GetPackageFamilyName", CharSet = CharSet.Unicode)] private static extern int GetPackageFamilyNameLength(IntPtr process, ref uint length, IntPtr name);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmRegisterResources(uint session, uint count, string[] files, uint applicationCount, IntPtr applications, uint serviceCount, IntPtr services);
    [DllImport("rstrtmgr.dll")] private static extern int RmGetList(uint session, out uint needed, ref uint count, IntPtr applications, out uint reasons);
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);
}
