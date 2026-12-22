using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using ProxyManager.Core.Models;

namespace ProxyManager.Core.Network;

public sealed class LocalProxyBridge : IAsyncDisposable
{
    private const int RelayBufferSize = 16 * 1024;
    private static readonly TimeSpan HalfCloseDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly RemoteCertificateValidationCallback? _upstreamCertificateValidationCallback;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private ProxyProfile _activeProfile;
    private BypassMatcher _bypassMatcher;

    private long _activeConnections;
    private long _totalConnections;
    private long _totalBytesSent;
    private long _totalBytesReceived;

    public LocalProxyBridge(
        ProxyProfile initialProfile,
        string? bypassList = null,
        RemoteCertificateValidationCallback? upstreamCertificateValidationCallback = null)
    {
        ArgumentNullException.ThrowIfNull(initialProfile);
        _activeProfile = initialProfile.Clone();
        _bypassMatcher = new BypassMatcher(bypassList);
        _upstreamCertificateValidationCallback = upstreamCertificateValidationCallback;
    }

    public bool IsRunning => _listener is not null;
    public int BoundPort { get; private set; }

    public event Action<string>? LogReceived;

    public void Start(int port)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("Локальный прокси-мост уже запущен.");
        }

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(backlog: 128);

        _listener = listener;
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);

        var profile = Volatile.Read(ref _activeProfile);
        Log($"Локальный прокси-мост запущен на 127.0.0.1:{BoundPort} → {profile.ToMaskedUri()}");
    }

    public void UpdateProfile(ProxyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var clone = profile.Clone();
        Volatile.Write(ref _activeProfile, clone);
        Log($"Активный профиль переключён на \"{clone.Name}\" ({clone.ToMaskedUri()})");
    }

    public void UpdateBypassRules(string? bypassList)
    {
        var matcher = new BypassMatcher(bypassList);
        Volatile.Write(ref _bypassMatcher, matcher);
        Log("Список исключений (bypass) обновлён.");
    }

    public ProxyBridgeStats GetStats()
    {
        return new ProxyBridgeStats(
            ActiveConnections: Interlocked.Read(ref _activeConnections),
            TotalConnections: Interlocked.Read(ref _totalConnections),
            TotalBytesSent: Interlocked.Read(ref _totalBytesSent),
            TotalBytesReceived: Interlocked.Read(ref _totalBytesReceived));
    }

    public async Task StopAsync()
    {
        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener is null)
        {
            return;
        }

        var cts = Interlocked.Exchange(ref _cts, null);
        var acceptTask = Interlocked.Exchange(ref _acceptLoopTask, null);

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors.
        }

        try
        {
            listener.Stop();
        }
        catch
        {
            // Ignore stop errors.
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore accept loop termination exceptions.
            }
        }

        cts?.Dispose();
        Log("Локальный прокси-мост остановлен.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            client.NoDelay = true;
            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeConnections);
        Interlocked.Increment(ref _totalConnections);

        using (client)
        {
            var clientStream = client.GetStream();
            try
            {
                var header = await HttpHeaderReader.ReadAsync(clientStream, cancellationToken).ConfigureAwait(false);
                if (header is null || string.IsNullOrWhiteSpace(header.StartLine))
                {
                    return;
                }

                var startParts = header.StartLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (startParts.Length < 3)
                {
                    await SendErrorResponseAsync(clientStream, 400, "Bad Request", "Некорректный HTTP-запрос.", cancellationToken).ConfigureAwait(false);
                    return;
                }

                var method = startParts[0];
                var target = startParts[1];
                var httpVersion = startParts[2];

                var profile = Volatile.Read(ref _activeProfile);
                var bypass = Volatile.Read(ref _bypassMatcher);

                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleConnectAsync(client, clientStream, target, header.LeftoverBytes, profile, bypass, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await HandleHttpForwardAsync(client, clientStream, method, target, httpVersion, header, profile, bypass, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (ProxyAuthenticationException ex)
            {
                Log($"Ошибка авторизации прокси: {ex.Message}");
                await TrySendErrorAsync(clientStream, 502, "Bad Gateway", "Ошибка авторизации на удалённом прокси-сервере.").ConfigureAwait(false);
            }
            catch (ProxyConnectionException ex)
            {
                Log($"Ошибка соединения с прокси: {ex.Message}");
                await TrySendErrorAsync(clientStream, 502, "Bad Gateway", ex.Message).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Bridge shutting down.
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
            {
                // Expected on abrupt client/server disconnects.
            }
            catch (Exception ex)
            {
                Log($"Непредвиденная ошибка обработки соединения: {ex.Message}");
                await TrySendErrorAsync(clientStream, 502, "Bad Gateway", "Внутренняя ошибка локального прокси-моста.").ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeConnections);
            }
        }
    }

    private async Task HandleConnectAsync(
        TcpClient client,
        NetworkStream clientStream,
        string target,
        ReadOnlyMemory<byte> clientLeftover,
        ProxyProfile profile,
        BypassMatcher bypass,
        CancellationToken cancellationToken)
    {
        if (!TryParseAuthority(target, 443, out var host, out var port))
        {
            await SendErrorResponseAsync(clientStream, 400, "Bad Request", "Некорректный адрес в CONNECT.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (bypass.ShouldBypass(host))
        {
            using var directClient = new TcpClient { NoDelay = true };
            await directClient.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            using var directStream = directClient.GetStream();

            await SendEstablishedAsync(clientStream, cancellationToken).ConfigureAwait(false);
            await RelayAsync(
                client,
                clientStream,
                clientLeftover,
                directClient,
                directStream,
                ReadOnlyMemory<byte>.Empty,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        using var tunnel = await UpstreamConnector.OpenTunnelAsync(
            profile,
            host,
            port,
            cancellationToken,
            _upstreamCertificateValidationCallback).ConfigureAwait(false);

        await SendEstablishedAsync(clientStream, cancellationToken).ConfigureAwait(false);
        await RelayAsync(
            client,
            clientStream,
            clientLeftover,
            tunnel.TcpClient,
            tunnel.Stream,
            tunnel.LeftoverBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleHttpForwardAsync(
        TcpClient client,
        NetworkStream clientStream,
        string method,
        string requestTarget,
        string httpVersion,
        HttpHeaderBlock header,
        ProxyProfile profile,
        BypassMatcher bypass,
        CancellationToken cancellationToken)
    {
        if (!TryExtractHttpTarget(requestTarget, header, out var targetHost, out var targetPort, out var originForm, out var absoluteUri))
        {
            await SendErrorResponseAsync(clientStream, 400, "Bad Request", "Не удалось определить целевой хост.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var isUpgrade = header.GetHeader("Upgrade") is not null;
        var shouldBypass = bypass.ShouldBypass(targetHost);

        if (shouldBypass || profile.Protocol == ProxyProtocol.Socks5)
        {
            if (shouldBypass)
            {
                using var directClient = new TcpClient { NoDelay = true };
                await directClient.ConnectAsync(targetHost, targetPort, cancellationToken).ConfigureAwait(false);
                using var directStream = directClient.GetStream();

                var outgoingHeaders = BuildOriginRequestBytes(method, originForm, httpVersion, header, targetHost, targetPort, isUpgrade);
                await SendRequestAndRelayAsync(client, clientStream, directClient, directStream, outgoingHeaders, header.LeftoverBytes, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var tunnel = await UpstreamConnector.OpenTunnelAsync(
                    profile,
                    targetHost,
                    targetPort,
                    cancellationToken,
                    _upstreamCertificateValidationCallback).ConfigureAwait(false);

                var outgoingHeaders = BuildOriginRequestBytes(method, originForm, httpVersion, header, targetHost, targetPort, isUpgrade);
                await SendRequestAndRelayAsync(client, clientStream, tunnel.TcpClient, tunnel.Stream, outgoingHeaders, header.LeftoverBytes, tunnel.LeftoverBytes, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // HTTP / HTTPS upstream proxy: keep absolute URI and inject saved Proxy-Authorization.
        var (upstreamClient, upstreamStream) = await UpstreamConnector.OpenUpstreamStreamAsync(
            profile,
            cancellationToken,
            _upstreamCertificateValidationCallback).ConfigureAwait(false);

        using (upstreamClient)
        using (upstreamStream)
        {
            var outgoingHeaders = BuildProxyRequestBytes(method, absoluteUri, httpVersion, header, profile, isUpgrade);
            await upstreamStream.WriteAsync(outgoingHeaders, cancellationToken).ConfigureAwait(false);
            if (!header.LeftoverBytes.IsEmpty)
            {
                await upstreamStream.WriteAsync(header.LeftoverBytes, cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _totalBytesSent, header.LeftoverBytes.Length);
            }
            await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var responseHeader = await HttpHeaderReader.ReadAsync(upstreamStream, cancellationToken).ConfigureAwait(false);
            if (responseHeader is null)
            {
                await SendErrorResponseAsync(clientStream, 502, "Bad Gateway", "Удалённый прокси не вернул ответ.", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (responseHeader.ParseStatusCode() == 407)
            {
                Log($"Ошибка авторизации прокси {profile.DisplayEndpoint}: HTTP 407.");
                await SendErrorResponseAsync(clientStream, 502, "Bad Gateway", "Ошибка авторизации на удалённом прокси-сервере (HTTP 407).").ConfigureAwait(false);
                return;
            }

            await clientStream.WriteAsync(responseHeader.RawHeaderBytes, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _totalBytesReceived, responseHeader.RawHeaderBytes.Length);
            if (!responseHeader.LeftoverBytes.IsEmpty)
            {
                await clientStream.WriteAsync(responseHeader.LeftoverBytes, cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _totalBytesReceived, responseHeader.LeftoverBytes.Length);
            }
            await clientStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            await RelayAsync(
                client,
                clientStream,
                ReadOnlyMemory<byte>.Empty,
                upstreamClient,
                upstreamStream,
                ReadOnlyMemory<byte>.Empty,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendRequestAndRelayAsync(
        TcpClient client,
        NetworkStream clientStream,
        TcpClient upstreamClient,
        Stream upstreamStream,
        byte[] outgoingHeaderBytes,
        ReadOnlyMemory<byte> clientLeftover,
        ReadOnlyMemory<byte> upstreamLeftover,
        CancellationToken cancellationToken)
    {
        await upstreamStream.WriteAsync(outgoingHeaderBytes, cancellationToken).ConfigureAwait(false);
        await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        await RelayAsync(
            client,
            clientStream,
            clientLeftover,
            upstreamClient,
            upstreamStream,
            upstreamLeftover,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RelayAsync(
        TcpClient client,
        Stream clientStream,
        ReadOnlyMemory<byte> clientLeftover,
        TcpClient upstream,
        Stream upstreamStream,
        ReadOnlyMemory<byte> upstreamLeftover,
        CancellationToken cancellationToken)
    {
        if (!clientLeftover.IsEmpty)
        {
            await upstreamStream.WriteAsync(clientLeftover, cancellationToken).ConfigureAwait(false);
            await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _totalBytesSent, clientLeftover.Length);
        }

        if (!upstreamLeftover.IsEmpty)
        {
            await clientStream.WriteAsync(upstreamLeftover, cancellationToken).ConfigureAwait(false);
            await clientStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _totalBytesReceived, upstreamLeftover.Length);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linkedCts.Token;

        var clientToUpstream = CopyPumpAsync(clientStream, upstreamStream, upstream, isOutbound: true, ct);
        var upstreamToClient = CopyPumpAsync(upstreamStream, clientStream, client, isOutbound: false, ct);

        var firstFinished = await Task.WhenAny(clientToUpstream, upstreamToClient).ConfigureAwait(false);
        var remaining = ReferenceEquals(firstFinished, clientToUpstream) ? upstreamToClient : clientToUpstream;

        if (!remaining.IsCompleted)
        {
            var delayTask = Task.Delay(HalfCloseDrainTimeout, ct);
            var completed = await Task.WhenAny(remaining, delayTask).ConfigureAwait(false);
            if (!ReferenceEquals(completed, remaining))
            {
                linkedCts.Cancel();
            }
        }

        try
        {
            await Task.WhenAll(clientToUpstream, upstreamToClient).ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown/disconnect errors.
        }
    }

    private async Task CopyPumpAsync(
        Stream source,
        Stream destination,
        TcpClient destinationTcp,
        bool isOutbound,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[RelayBufferSize];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

                if (isOutbound)
                {
                    Interlocked.Add(ref _totalBytesSent, read);
                }
                else
                {
                    Interlocked.Add(ref _totalBytesReceived, read);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // Stream closed or cancelled.
        }
        finally
        {
            try
            {
                if (destinationTcp.Connected)
                {
                    destinationTcp.Client.Shutdown(SocketShutdown.Send);
                }
            }
            catch
            {
                // Ignore half-close errors (e.g., SslStream or already reset sockets).
            }
        }
    }

    private static byte[] BuildOriginRequestBytes(
        string method,
        string originForm,
        string httpVersion,
        HttpHeaderBlock header,
        string targetHost,
        int targetPort,
        bool isUpgrade)
    {
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(originForm).Append(' ').Append(httpVersion).Append("\r\n");

        var hasHost = false;
        foreach (var kv in header.Headers)
        {
            if (kv.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!isUpgrade && kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                hasHost = true;
            }

            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }

        if (!hasHost)
        {
            var hostHeader = targetPort == 80 ? targetHost : UpstreamConnector.FormatHostPort(targetHost, targetPort);
            sb.Append("Host: ").Append(hostHeader).Append("\r\n");
        }

        if (!isUpgrade)
        {
            sb.Append("Connection: close\r\n");
        }

        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static byte[] BuildProxyRequestBytes(
        string method,
        string absoluteUri,
        string httpVersion,
        HttpHeaderBlock header,
        ProxyProfile profile,
        bool isUpgrade)
    {
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(absoluteUri).Append(' ').Append(httpVersion).Append("\r\n");

        foreach (var kv in header.Headers)
        {
            if (kv.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!isUpgrade &&
                (kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }

        var authHeader = UpstreamConnector.BuildBasicProxyAuthHeader(profile.Username, profile.Password);
        if (authHeader is not null)
        {
            sb.Append("Proxy-Authorization: ").Append(authHeader).Append("\r\n");
        }

        if (!isUpgrade)
        {
            sb.Append("Connection: close\r\n");
            sb.Append("Proxy-Connection: close\r\n");
        }

        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static bool TryExtractHttpTarget(
        string requestTarget,
        HttpHeaderBlock header,
        out string host,
        out int port,
        out string originForm,
        out string absoluteUri)
    {
        host = string.Empty;
        port = 80;
        originForm = "/";
        absoluteUri = requestTarget;

        if (Uri.TryCreate(requestTarget, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            host = uri.Host;
            port = uri.Port;
            originForm = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
            absoluteUri = requestTarget;
            return !string.IsNullOrWhiteSpace(host);
        }

        var hostHeader = header.GetHeader("Host");
        if (string.IsNullOrWhiteSpace(hostHeader) || !TryParseAuthority(hostHeader, 80, out host, out port))
        {
            return false;
        }

        originForm = requestTarget.StartsWith('/') ? requestTarget : "/" + requestTarget;
        var hostPart = port == 80 ? host : UpstreamConnector.FormatHostPort(host, port);
        absoluteUri = $"http://{hostPart}{originForm}";
        return true;
    }

    private static bool TryParseAuthority(string authority, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = defaultPort;

        var trimmed = authority.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed.StartsWith('['))
        {
            var closeIdx = trimmed.IndexOf(']');
            if (closeIdx <= 1)
            {
                return false;
            }

            host = trimmed[1..closeIdx];
            if (closeIdx + 1 < trimmed.Length && trimmed[closeIdx + 1] == ':')
            {
                if (!int.TryParse(trimmed[(closeIdx + 2)..], out port) || port is < 1 or > 65535)
                {
                    return false;
                }
            }
            return true;
        }

        var colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx > 0 && colonIdx == trimmed.IndexOf(':'))
        {
            host = trimmed[..colonIdx].Trim();
            if (!int.TryParse(trimmed[(colonIdx + 1)..], out port) || port is < 1 or > 65535)
            {
                return false;
            }
        }
        else
        {
            host = trimmed;
        }

        return !string.IsNullOrWhiteSpace(host);
    }

    private static async Task SendEstablishedAsync(Stream clientStream, CancellationToken ct)
    {
        var bytes = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
        await clientStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await clientStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendErrorResponseAsync(
        Stream clientStream,
        int statusCode,
        string reasonPhrase,
        string message,
        CancellationToken ct = default)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");

        await clientStream.WriteAsync(header, ct).ConfigureAwait(false);
        await clientStream.WriteAsync(body, ct).ConfigureAwait(false);
        await clientStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task TrySendErrorAsync(Stream clientStream, int statusCode, string reasonPhrase, string message)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendErrorResponseAsync(clientStream, statusCode, reasonPhrase, message, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors on dead client socket.
        }
    }

    private void Log(string message)
    {
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
    }
}
