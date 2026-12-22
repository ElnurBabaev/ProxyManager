using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Text.Json;
using ProxyManager.Core.Models;

namespace ProxyManager.Core.Network;

public sealed class ProxyHealthChecker
{
    public async Task<ProxyCheckResult> CheckAsync(
        ProxyProfile profile,
        string checkUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        RemoteCertificateValidationCallback? upstreamCertificateValidationCallback = null,
        RemoteCertificateValidationCallback? targetCertificateValidationCallback = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!Uri.TryCreate(checkUrl, UriKind.Absolute, out var checkUri) ||
            (checkUri.Scheme != Uri.UriSchemeHttp && checkUri.Scheme != Uri.UriSchemeHttps))
        {
            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.Unreachable,
                ErrorMessage = $"Некорректный URL проверки: {checkUrl}",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var handler = CreateHandler(profile, checkUri, upstreamCertificateValidationCallback, targetCertificateValidationCallback);
            using var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            using var request = new HttpRequestMessage(HttpMethod.Get, checkUri);
            request.Headers.UserAgent.ParseAdd("ProxyManager/1.0");
            request.Headers.ConnectionClose = true;

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            stopwatch.Stop();

            if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                return new ProxyCheckResult
                {
                    Status = ProxyHealthStatus.AuthFailed,
                    LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                    ErrorMessage = "Ошибка авторизации (HTTP 407): проверьте логин и пароль.",
                    CheckedAt = DateTimeOffset.UtcNow
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ProxyCheckResult
                {
                    Status = ProxyHealthStatus.Unreachable,
                    LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                    ErrorMessage = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                    CheckedAt = DateTimeOffset.UtcNow
                };
            }

            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var externalIp = ExtractExternalIp(body);

            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.Online,
                LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                ExternalIp = externalIp,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
        catch (ProxyAuthenticationException ex)
        {
            stopwatch.Stop();
            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.AuthFailed,
                LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                ErrorMessage = ex.Message,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
        catch (HttpRequestException ex) when (ex.InnerException is ProxyAuthenticationException authEx)
        {
            stopwatch.Stop();
            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.AuthFailed,
                LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                ErrorMessage = authEx.Message,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.Unreachable,
                ErrorMessage = $"Превышен таймаут ожидания ({timeout.TotalSeconds:0.#} с).",
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new ProxyCheckResult
            {
                Status = ProxyHealthStatus.Unreachable,
                ErrorMessage = ex.InnerException?.Message ?? ex.Message,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private static SocketsHttpHandler CreateHandler(
        ProxyProfile profile,
        Uri checkUri,
        RemoteCertificateValidationCallback? upstreamCertCallback,
        RemoteCertificateValidationCallback? targetCertCallback)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false
        };

        if (targetCertCallback is not null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = targetCertCallback;
        }

        // For plain HTTP via HTTP/HTTPS upstream proxy, send the absolute-form GET directly through the proxy
        // (some HTTP proxies reject CONNECT to port 80).
        if (checkUri.Scheme == Uri.UriSchemeHttp && profile.Protocol is ProxyProtocol.Http or ProxyProtocol.Https)
        {
            var scheme = profile.Protocol == ProxyProtocol.Https ? "https" : "http";
            var proxyUri = new Uri($"{scheme}://{profile.DisplayEndpoint}");
            ICredentials? credentials = profile.HasCredentials
                ? new NetworkCredential(profile.Username ?? string.Empty, profile.Password ?? string.Empty)
                : null;

            handler.UseProxy = true;
            handler.Proxy = new StaticWebProxy(proxyUri, credentials);

            if (profile.Protocol == ProxyProtocol.Https && upstreamCertCallback is not null)
            {
                handler.ConnectCallback = async (context, ct) =>
                {
                    var (_, stream) = await UpstreamConnector.OpenUpstreamStreamAsync(
                        profile,
                        ct,
                        upstreamCertCallback).ConfigureAwait(false);
                    return stream;
                };
            }

            return handler;
        }

        // For HTTPS targets or SOCKS5 proxies, establish a tunnel via UpstreamConnector.
        handler.UseProxy = false;
        handler.ConnectCallback = async (context, ct) =>
        {
            var tunnel = await UpstreamConnector.OpenTunnelAsync(
                profile,
                context.DnsEndPoint.Host,
                context.DnsEndPoint.Port,
                ct,
                upstreamCertCallback).ConfigureAwait(false);

            return new OwnedTunnelStream(tunnel);
        };

        return handler;
    }

    private static string? ExtractExternalIp(string responseBody)
    {
        var trimmed = responseBody?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                foreach (var propertyName in new[] { "ip", "query", "origin" })
                {
                    if (doc.RootElement.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var candidate = value.GetString()?.Split(',')[0].Trim();
                        if (!string.IsNullOrEmpty(candidate) && IPAddress.TryParse(candidate, out var parsed))
                        {
                            return parsed.ToString();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to plain-text parsing below.
            }
        }

        var firstToken = trimmed.Split(['\r', '\n', ' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!string.IsNullOrEmpty(firstToken) && IPAddress.TryParse(firstToken, out var plainIp))
        {
            return plainIp.ToString();
        }

        return null;
    }

    private sealed class StaticWebProxy : IWebProxy
    {
        private readonly Uri _proxyUri;

        public StaticWebProxy(Uri proxyUri, ICredentials? credentials)
        {
            _proxyUri = proxyUri;
            Credentials = credentials;
        }

        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => _proxyUri;

        public bool IsBypassed(Uri host) => false;
    }

    private sealed class OwnedTunnelStream : Stream
    {
        private readonly UpstreamTunnel _tunnel;
        private readonly ReadOnlyMemory<byte> _leftover;
        private int _leftoverOffset;

        public OwnedTunnelStream(UpstreamTunnel tunnel)
        {
            _tunnel = tunnel;
            _leftover = tunnel.LeftoverBytes;
        }

        public override bool CanRead => _tunnel.Stream.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _tunnel.Stream.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _tunnel.Stream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _tunnel.Stream.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_leftoverOffset < _leftover.Length)
            {
                var toCopy = Math.Min(count, _leftover.Length - _leftoverOffset);
                _leftover.Slice(_leftoverOffset, toCopy).Span.CopyTo(buffer.AsSpan(offset, toCopy));
                _leftoverOffset += toCopy;
                return toCopy;
            }

            return _tunnel.Stream.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_leftoverOffset < _leftover.Length)
            {
                var toCopy = Math.Min(buffer.Length, _leftover.Length - _leftoverOffset);
                _leftover.Slice(_leftoverOffset, toCopy).CopyTo(buffer);
                _leftoverOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return _tunnel.Stream.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => _tunnel.Stream.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _tunnel.Stream.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _tunnel.Stream.WriteAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tunnel.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
