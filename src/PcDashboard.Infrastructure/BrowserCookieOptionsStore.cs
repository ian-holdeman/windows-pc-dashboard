using System.Security.Cryptography;
using System.Text.Json;

namespace PcDashboard.Infrastructure;

/// <summary>Stores only explicitly supplied keep domains/range; never stores discovered cookie contents or approval.</summary>
public sealed class BrowserCookieOptionsStore
{
    public const int MaximumFileBytes = 64 * 1024;
    private sealed record Envelope(int Version, BrowserCookieOptions Options);
    private readonly object gate = new();
    private BrowserCookieOptions options = new(BrowserCookieRange.AllTime, Array.Empty<string>());
    private bool loaded, persistent, usable;
    private string? expectedHash, notice;
    public string CachePath { get; }
    public bool IsPersistent { get { lock (gate) return persistent; } }
    public bool HasUsableOptions { get { lock (gate) return usable; } }
    public string? LastNotice { get { lock (gate) return notice; } }
    public BrowserCookieOptionsStore(string dataDirectory) => CachePath = Path.Combine(Path.GetFullPath(dataDirectory), "browser-cookie-controls.json");
    public BrowserCookieOptions Load()
    {
        lock (gate)
        {
            LoadOnce();
            if (persistent)
            {
                try { CheckPath(); if (ExistingHash() != expectedHash) throw new IOException("Cookie controls changed outside this session."); }
                catch (Exception error) when (Expected(error)) { Fallback(error); usable = false; }
            }
            return BrowserPrivacyManager.NormalizeOptions(options);
        }
    }
    public bool Save(BrowserCookieOptions value)
    {
        var normalized = BrowserPrivacyManager.NormalizeOptions(value);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, normalized));
        if (bytes.Length > MaximumFileBytes) throw new ArgumentException("Cookie controls exceed the 64 KiB storage limit.");
        lock (gate)
        {
            LoadOnce(); options = normalized; usable = true;
            if (!persistent) return false;
            string temporary = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                CheckPath(); if (ExistingHash() != expectedHash) throw new IOException("Cookie controls changed outside this session.");
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!); CheckPath();
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
                File.Move(temporary, CachePath, true); expectedHash = Convert.ToHexString(SHA256.HashData(bytes)); notice = null; return true;
            }
            catch (Exception error) when (Expected(error)) { Fallback(error); return false; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception error) when (Expected(error)) { } }
        }
    }
    private void LoadOnce()
    {
        if (loaded) return; loaded = true;
        try
        {
            CheckPath();
            if (File.Exists(CachePath))
            {
                using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumFileBytes) throw new InvalidDataException("Cookie controls exceed 64 KiB.");
                byte[] bytes = new byte[input.Length]; input.ReadExactly(bytes);
                var envelope = JsonSerializer.Deserialize<Envelope>(bytes, new JsonSerializerOptions { MaxDepth = 8 });
                if (envelope?.Version != 1 || envelope.Options is null) throw new InvalidDataException("Cookie control schema is unsupported.");
                options = BrowserPrivacyManager.NormalizeOptions(envelope.Options);
                expectedHash = Convert.ToHexString(SHA256.HashData(bytes));
            }
            persistent = usable = true;
        }
        catch (Exception error) when (Expected(error)) { Fallback(error); usable = false; }
    }
    private string? ExistingHash()
    {
        try
        {
            using var input = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumFileBytes) throw new InvalidDataException("Changed cookie controls exceed 64 KiB.");
            return Convert.ToHexString(SHA256.HashData(input));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private void CheckPath()
    {
        if (Directory.Exists(CachePath)) throw new IOException("Cookie controls path is a directory.");
        for (string? path = CachePath; path != null; path = Path.GetDirectoryName(path))
            if ((File.Exists(path) || Directory.Exists(path)) && StoragePathPolicy.UnsafeAttributes(File.GetAttributes(path)))
                throw new IOException("Cookie controls cannot use linked or cloud-placeholder storage.");
    }
    private void Fallback(Exception error) { persistent = false; notice = "Cookie controls are session-only; the existing file was preserved (" + error.GetType().Name + "). Review and save controls before cleaning cookies."; }
    private static bool Expected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or System.Security.SecurityException;
}
