using System.Net;
using System.Net.Sockets;
using System.Text;

internal sealed class FixtureServer : IAsyncDisposable
{
    internal static readonly string[] Hosts = ["keep.pcdashboard.test", "sub.keep.pcdashboard.test", "remove.pcdashboard.test"];
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cancellation = new();
    private readonly string token = "generated_" + Guid.NewGuid().ToString("N");
    private readonly Task worker;
    internal int Port { get; }
    internal int Requests { get; private set; }
    internal FixtureServer() { listener.Start(); Port = ((IPEndPoint)listener.LocalEndpoint).Port; worker = ServeAsync(); }
    internal Uri Url(string host, string path) => new("http://" + host + ":" + Port + path);
    private async Task ServeAsync()
    {
        while (!cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancellation.Token); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) when (cancellation.IsCancellationRequested) { break; }
            using (client)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token); deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    var stream = client.GetStream(); var incoming = new List<byte>(); byte[] buffer = new byte[1024];
                    while (incoming.Count < 32768)
                    {
                        int read = await stream.ReadAsync(buffer, deadline.Token); if (read == 0) break;
                        incoming.AddRange(buffer.Take(read));
                        if (Encoding.ASCII.GetString(incoming.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                    }
                    string[] lines = Encoding.ASCII.GetString(incoming.ToArray()).Split("\r\n");
                    string requestPath = lines[0].Split(' ').ElementAtOrDefault(1) ?? "";
                    string host = lines.FirstOrDefault(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?[5..].Trim().Split(':')[0] ?? "";
                    bool known = Hosts.Contains(host), bootstrap = requestPath == "/bootstrap" && known;
                    string cookies = lines.FirstOrDefault(line => line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))?[7..] ?? "";
                    bool authenticated = bootstrap || cookies.Split(';').Any(cookie => cookie.Trim() == "pcd_session=" + token);
                    string body = known ? "<!doctype html><html><head><meta charset=utf-8><title>Generated PC Dashboard acceptance</title></head><body data-fixture=\"pcdashboard-generated-only\" data-auth=\"" + (authenticated ? "yes" : "no") + "\">Local generated acceptance page. No account or external resource.</body></html>" : "Unknown local fixture host";
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    string header = "HTTP/1.1 " + (known ? "200 OK" : "404 Not Found") + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + data.Length
                        + "\r\nConnection: close\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\n"
                        + (bootstrap ? "Set-Cookie: pcd_session=" + token + "; Max-Age=86400; Path=/; HttpOnly; SameSite=Lax\r\n" : "") + "\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), deadline.Token); await stream.WriteAsync(data, deadline.Token); Requests++;
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or SocketException) { }
            }
        }
    }
    public async ValueTask DisposeAsync() { cancellation.Cancel(); listener.Stop(); try { await worker; } catch (OperationCanceledException) { } cancellation.Dispose(); }
}
