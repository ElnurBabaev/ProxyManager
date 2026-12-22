using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ProxyManager.Core.Models;
using ProxyManager.Core.Network;

namespace ProxyManager.Core.Tests;

internal static class TestProxyServers
{
    public static X509Certificate2 CreateSelfSignedCert(string commonName = "127.0.0.1")
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(commonName, out var ip))
        {
            san.AddIpAddress(ip);
        }
        else
        {
            san.AddDnsName(commonName);
        }
        req.CertificateExtensions.Add(san.Build());
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        // Round-trip via PFX so SslStream can use the private key consistently across platforms.
        var pfx = cert.Export(X509ContentType.Pfx);
        return new X509Certificate2(pfx);
    }

    public sealed class MockHttpTargetServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<HttpHeaderBlock, string, (int Status, string Body)> _handler;

        public MockHttpTargetServer(Func<HttpHeaderBlock, string, (int Status, string Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(RunAsync);
        }

        public int Port { get; }
        public int RequestCount { get; private set; }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var header = await HttpHeaderReader.ReadAsync(stream, _cts.Token);
                        if (header is null) return;

                        RequestCount++;
                        var bodyText = await ReadBodyAsync(stream, header, _cts.Token);
                        var (status, responseBody) = _handler(header, bodyText);
                        var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                        var reason = status == 200 ? "OK" : "Error";
                        var respHeader = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 {status} {reason}\r\n" +
                            "Content-Type: application/json; charset=utf-8\r\n" +
                            $"Content-Length: {bodyBytes.Length}\r\n" +
                            "Connection: close\r\n\r\n");

                        await stream.WriteAsync(respHeader, _cts.Token);
                        await stream.WriteAsync(bodyBytes, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    public sealed class MockHttpProxyServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly string _expectedAuthHeader;
        private readonly X509Certificate2? _tlsCert;

        public MockHttpProxyServer(string expectedUser, string expectedPass, X509Certificate2? tlsCert = null)
        {
            _expectedAuthHeader = UpstreamConnector.BuildBasicProxyAuthHeader(expectedUser, expectedPass)!;
            _tlsCert = tlsCert;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(RunAsync);
        }

        public int Port { get; }
        public int HitCount { get; private set; }
        public string? LastReceivedProxyAuth { get; private set; }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        Stream stream = client.GetStream();
                        SslStream? ssl = null;
                        try
                        {
                            if (_tlsCert is not null)
                            {
                                ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                                await ssl.AuthenticateAsServerAsync(_tlsCert);
                                stream = ssl;
                            }

                            var header = await HttpHeaderReader.ReadAsync(stream, _cts.Token);
                            if (header is null) return;

                            HitCount++;
                            var auth = header.GetHeader("Proxy-Authorization");
                            LastReceivedProxyAuth = auth;
                            if (!string.Equals(auth, _expectedAuthHeader, StringComparison.Ordinal))
                            {
                                var resp407 = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                                    "Proxy-Authenticate: Basic realm=\"MockProxy\"\r\n" +
                                    "Content-Length: 0\r\n" +
                                    "Connection: close\r\n\r\n");
                                await stream.WriteAsync(resp407, _cts.Token);
                                await stream.FlushAsync(_cts.Token);
                                return;
                            }

                            var parts = header.StartLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length < 3) return;

                            if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                            {
                                var (host, port) = ParseHostPort(parts[1], 443);
                                using var target = new TcpClient { NoDelay = true };
                                await target.ConnectAsync(host, port, _cts.Token);
                                using var targetStream = target.GetStream();

                                await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), _cts.Token);
                                await stream.FlushAsync(_cts.Token);

                                if (!header.LeftoverBytes.IsEmpty)
                                {
                                    await targetStream.WriteAsync(header.LeftoverBytes, _cts.Token);
                                }

                                await RelayBidirectionalAsync(stream, targetStream, _cts.Token);
                            }
                            else
                            {
                                var uri = new Uri(parts[1]);
                                using var target = new TcpClient { NoDelay = true };
                                await target.ConnectAsync(uri.Host, uri.Port, _cts.Token);
                                using var targetStream = target.GetStream();

                                var sb = new StringBuilder();
                                sb.Append(parts[0]).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(parts[2]).Append("\r\n");
                                foreach (var kv in header.Headers)
                                {
                                    if (kv.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                                        kv.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }
                                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                                }
                                sb.Append("\r\n");

                                await targetStream.WriteAsync(Encoding.Latin1.GetBytes(sb.ToString()), _cts.Token);
                                if (!header.LeftoverBytes.IsEmpty)
                                {
                                    await targetStream.WriteAsync(header.LeftoverBytes, _cts.Token);
                                }
                                await targetStream.FlushAsync(_cts.Token);

                                await RelayBidirectionalAsync(stream, targetStream, _cts.Token);
                            }
                        }
                        catch
                        {
                            // Ignore mock client disconnect errors.
                        }
                        finally
                        {
                            ssl?.Dispose();
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    public sealed class MockSocks5ProxyServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly string _expectedUser;
        private readonly string _expectedPass;

        public MockSocks5ProxyServer(string expectedUser, string expectedPass)
        {
            _expectedUser = expectedUser;
            _expectedPass = expectedPass;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(RunAsync);
        }

        public int Port { get; }
        public int HitCount { get; private set; }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var greet = new byte[2];
                            await ReadExactAsync(stream, greet, _cts.Token);
                            var methods = new byte[greet[1]];
                            await ReadExactAsync(stream, methods, _cts.Token);

                            HitCount++;
                            if (!methods.Contains((byte)0x02))
                            {
                                await stream.WriteAsync(new byte[] { 0x05, 0xFF }, _cts.Token);
                                return;
                            }

                            // Require username/password auth (RFC 1929)
                            await stream.WriteAsync(new byte[] { 0x05, 0x02 }, _cts.Token);

                            var authVerLen = new byte[2];
                            await ReadExactAsync(stream, authVerLen, _cts.Token);
                            var userBytes = new byte[authVerLen[1]];
                            await ReadExactAsync(stream, userBytes, _cts.Token);
                            var passLenBuf = new byte[1];
                            await ReadExactAsync(stream, passLenBuf, _cts.Token);
                            var passBytes = new byte[passLenBuf[0]];
                            await ReadExactAsync(stream, passBytes, _cts.Token);

                            var user = Encoding.UTF8.GetString(userBytes);
                            var pass = Encoding.UTF8.GetString(passBytes);
                            if (user != _expectedUser || pass != _expectedPass)
                            {
                                await stream.WriteAsync(new byte[] { 0x01, 0x01 }, _cts.Token);
                                return;
                            }

                            await stream.WriteAsync(new byte[] { 0x01, 0x00 }, _cts.Token);

                            var req = new byte[4];
                            await ReadExactAsync(stream, req, _cts.Token);
                            string host;
                            if (req[3] == 0x01)
                            {
                                var ipBytes = new byte[4];
                                await ReadExactAsync(stream, ipBytes, _cts.Token);
                                host = new IPAddress(ipBytes).ToString();
                            }
                            else if (req[3] == 0x03)
                            {
                                var lenBuf = new byte[1];
                                await ReadExactAsync(stream, lenBuf, _cts.Token);
                                var domainBytes = new byte[lenBuf[0]];
                                await ReadExactAsync(stream, domainBytes, _cts.Token);
                                host = Encoding.ASCII.GetString(domainBytes);
                            }
                            else
                            {
                                var ip6Bytes = new byte[16];
                                await ReadExactAsync(stream, ip6Bytes, _cts.Token);
                                host = new IPAddress(ip6Bytes).ToString();
                            }

                            var portBuf = new byte[2];
                            await ReadExactAsync(stream, portBuf, _cts.Token);
                            var port = (portBuf[0] << 8) | portBuf[1];

                            using var target = new TcpClient { NoDelay = true };
                            await target.ConnectAsync(host, port, _cts.Token);
                            using var targetStream = target.GetStream();

                            // Reply succeeded with bound 127.0.0.1:0
                            await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, _cts.Token);
                            await stream.FlushAsync(_cts.Token);

                            await RelayBidirectionalAsync(stream, targetStream, _cts.Token);
                        }
                        catch
                        {
                            // Ignore mock errors.
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    private static async Task<string> ReadBodyAsync(Stream stream, HttpHeaderBlock header, CancellationToken ct)
    {
        var lenStr = header.GetHeader("Content-Length");
        if (!int.TryParse(lenStr, out var contentLength) || contentLength <= 0)
        {
            return Encoding.UTF8.GetString(header.LeftoverBytes.Span);
        }

        var buffer = new byte[contentLength];
        var copied = Math.Min(header.LeftoverBytes.Length, contentLength);
        header.LeftoverBytes.Slice(0, copied).Span.CopyTo(buffer);

        var offset = copied;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, contentLength - offset), ct);
            if (read == 0) break;
            offset += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, offset);
    }

    private static (string Host, int Port) ParseHostPort(string authority, int defaultPort)
    {
        var idx = authority.LastIndexOf(':');
        return idx > 0
            ? (authority[..idx].Trim('[', ']'), int.Parse(authority[(idx + 1)..]))
            : (authority.Trim('[', ']'), defaultPort);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private static async Task RelayBidirectionalAsync(Stream a, Stream b, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t1 = PumpAsync(a, b, cts.Token);
        var t2 = PumpAsync(b, a, cts.Token);
        await Task.WhenAny(t1, t2);
        await Task.Delay(50, CancellationToken.None);
        cts.Cancel();
        try { await Task.WhenAll(t1, t2); } catch { }
    }

    private static async Task PumpAsync(Stream src, Stream dst, CancellationToken ct)
    {
        var buf = new byte[8192];
        try
        {
            while (true)
            {
                var read = await src.ReadAsync(buf, ct);
                if (read == 0) break;
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                await dst.FlushAsync(ct);
            }
        }
        catch
        {
            // Ignore shutdown.
        }
    }
}
