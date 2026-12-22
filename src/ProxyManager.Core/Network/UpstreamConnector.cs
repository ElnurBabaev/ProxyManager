using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using ProxyManager.Core.Models;

namespace ProxyManager.Core.Network;

public readonly record struct UpstreamTunnel(
    TcpClient TcpClient,
    Stream Stream,
    ReadOnlyMemory<byte> LeftoverBytes) : IDisposable
{
    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        catch
        {
            // Ignore close errors.
        }

        try
        {
            TcpClient.Dispose();
        }
        catch
        {
            // Ignore close errors.
        }
    }
}

public static class UpstreamConnector
{
    public static string? BuildBasicProxyAuthHeader(string? username, string? password)
    {
        if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password))
        {
            return null;
        }

        var raw = $"{username ?? string.Empty}:{password ?? string.Empty}";
        return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    public static async Task<(TcpClient TcpClient, Stream Stream)> OpenUpstreamStreamAsync(
        ProxyProfile profile,
        CancellationToken cancellationToken,
        RemoteCertificateValidationCallback? certificateValidationCallback = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var tcpClient = new TcpClient { NoDelay = true };
        try
        {
            await tcpClient.ConnectAsync(profile.Host, profile.Port, cancellationToken).ConfigureAwait(false);
            Stream stream = tcpClient.GetStream();

            if (profile.Protocol == ProxyProtocol.Https)
            {
                var sslStream = new SslStream(stream, leaveInnerStreamOpen: false, certificateValidationCallback);
                try
                {
                    await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = profile.Host
                    }, cancellationToken).ConfigureAwait(false);
                    stream = sslStream;
                }
                catch
                {
                    sslStream.Dispose();
                    throw;
                }
            }

            return (tcpClient, stream);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ProxyAuthenticationException)
        {
            tcpClient.Dispose();
            throw new ProxyConnectionException(
                $"Не удалось подключиться к прокси {profile.DisplayEndpoint}: {ex.Message}", ex);
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }
    }

    public static async Task<UpstreamTunnel> OpenTunnelAsync(
        ProxyProfile profile,
        string targetHost,
        int targetPort,
        CancellationToken cancellationToken,
        RemoteCertificateValidationCallback? certificateValidationCallback = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var (tcpClient, stream) = await OpenUpstreamStreamAsync(
            profile,
            cancellationToken,
            certificateValidationCallback).ConfigureAwait(false);

        try
        {
            if (profile.Protocol == ProxyProtocol.Socks5)
            {
                await Socks5Client.ConnectAsync(
                    stream,
                    targetHost,
                    targetPort,
                    profile.Username,
                    profile.Password,
                    cancellationToken).ConfigureAwait(false);

                return new UpstreamTunnel(tcpClient, stream, ReadOnlyMemory<byte>.Empty);
            }

            var formattedHost = FormatHostPort(targetHost, targetPort);
            var sb = new StringBuilder();
            sb.Append("CONNECT ").Append(formattedHost).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(formattedHost).Append("\r\n");

            var authHeader = BuildBasicProxyAuthHeader(profile.Username, profile.Password);
            if (authHeader is not null)
            {
                sb.Append("Proxy-Authorization: ").Append(authHeader).Append("\r\n");
            }

            sb.Append("Proxy-Connection: keep-alive\r\n");
            sb.Append("\r\n");

            var requestBytes = Encoding.Latin1.GetBytes(sb.ToString());
            await stream.WriteAsync(requestBytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var response = await HttpHeaderReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                throw new ProxyConnectionException("Прокси закрыл соединение при выполнении CONNECT.");
            }

            var statusCode = response.ParseStatusCode();
            if (statusCode == 407)
            {
                throw new ProxyAuthenticationException(
                    $"Прокси {profile.DisplayEndpoint} отклонил авторизацию (HTTP 407).");
            }

            if (statusCode is < 200 or >= 300)
            {
                throw new ProxyConnectionException(
                    $"Прокси {profile.DisplayEndpoint} вернул ошибку при CONNECT: {response.StartLine}");
            }

            return new UpstreamTunnel(tcpClient, stream, response.LeftoverBytes);
        }
        catch
        {
            try { stream.Dispose(); } catch { }
            try { tcpClient.Dispose(); } catch { }
            throw;
        }
    }

    public static string FormatHostPort(string host, int port)
    {
        var trimmed = host.Trim();
        if (trimmed.Contains(':') && !trimmed.StartsWith('[') && !trimmed.EndsWith(']'))
        {
            return $"[{trimmed}]:{port}";
        }

        return $"{trimmed}:{port}";
    }
}
