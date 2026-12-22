using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ProxyManager.Core.Network;

public sealed class ProxyAuthenticationException : Exception
{
    public ProxyAuthenticationException(string message) : base(message) { }
    public ProxyAuthenticationException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class ProxyConnectionException : Exception
{
    public ProxyConnectionException(string message) : base(message) { }
    public ProxyConnectionException(string message, Exception innerException) : base(message, innerException) { }
}

public static class Socks5Client
{
    private const byte SocksVersion = 0x05;
    private const byte AuthVersion = 0x01;
    private const byte AuthMethodNone = 0x00;
    private const byte AuthMethodUsernamePassword = 0x02;
    private const byte AuthMethodNoAcceptable = 0xFF;
    private const byte CmdConnect = 0x01;
    private const byte AtypIpv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIpv6 = 0x04;

    public static async Task ConnectAsync(
        Stream upstreamStream,
        string targetHost,
        int targetPort,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upstreamStream);
        if (string.IsNullOrWhiteSpace(targetHost))
        {
            throw new ArgumentException("Target host must not be empty.", nameof(targetHost));
        }

        if (targetPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPort), targetPort, "Port must be between 1 and 65535.");
        }

        var hasCredentials = !string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password);
        byte[] greeting = hasCredentials
            ? [SocksVersion, 0x02, AuthMethodNone, AuthMethodUsernamePassword]
            : [SocksVersion, 0x01, AuthMethodNone];

        await upstreamStream.WriteAsync(greeting, cancellationToken).ConfigureAwait(false);
        await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var methodChoice = new byte[2];
        await ReadExactAsync(upstreamStream, methodChoice, cancellationToken).ConfigureAwait(false);
        if (methodChoice[0] != SocksVersion)
        {
            throw new ProxyConnectionException($"Неожиданный ответ SOCKS5 (версия {methodChoice[0]}).");
        }

        if (methodChoice[1] == AuthMethodNoAcceptable)
        {
            throw new ProxyAuthenticationException("SOCKS5-прокси отклонил предложенные методы авторизации.");
        }

        if (methodChoice[1] == AuthMethodUsernamePassword)
        {
            var userBytes = Encoding.UTF8.GetBytes(username ?? string.Empty);
            var passBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
            if (userBytes.Length > 255 || passBytes.Length > 255)
            {
                throw new ProxyAuthenticationException("Логин или пароль для SOCKS5 превышает 255 байт.");
            }

            var authRequest = new byte[3 + userBytes.Length + passBytes.Length];
            authRequest[0] = AuthVersion;
            authRequest[1] = (byte)userBytes.Length;
            userBytes.CopyTo(authRequest.AsSpan(2));
            authRequest[2 + userBytes.Length] = (byte)passBytes.Length;
            passBytes.CopyTo(authRequest.AsSpan(3 + userBytes.Length));

            await upstreamStream.WriteAsync(authRequest, cancellationToken).ConfigureAwait(false);
            await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var authReply = new byte[2];
            await ReadExactAsync(upstreamStream, authReply, cancellationToken).ConfigureAwait(false);
            if (authReply[0] != AuthVersion || authReply[1] != 0x00)
            {
                throw new ProxyAuthenticationException("Неверный логин или пароль для SOCKS5-прокси.");
            }
        }
        else if (methodChoice[1] != AuthMethodNone)
        {
            throw new ProxyConnectionException($"SOCKS5-прокси выбрал неподдерживаемый метод авторизации: 0x{methodChoice[1]:X2}.");
        }

        var host = targetHost.Trim();
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        byte[] connectRequest;
        if (IPAddress.TryParse(host, out var ip))
        {
            var addrBytes = ip.GetAddressBytes();
            var atyp = ip.AddressFamily == AddressFamily.InterNetwork ? AtypIpv4 : AtypIpv6;
            connectRequest = new byte[4 + addrBytes.Length + 2];
            connectRequest[0] = SocksVersion;
            connectRequest[1] = CmdConnect;
            connectRequest[2] = 0x00;
            connectRequest[3] = atyp;
            addrBytes.CopyTo(connectRequest.AsSpan(4));
            connectRequest[4 + addrBytes.Length] = (byte)((targetPort >> 8) & 0xFF);
            connectRequest[5 + addrBytes.Length] = (byte)(targetPort & 0xFF);
        }
        else
        {
            var domainBytes = Encoding.ASCII.GetBytes(host);
            if (domainBytes.Length > 255)
            {
                throw new ProxyConnectionException($"Слишком длинное доменное имя для SOCKS5: {host}");
            }

            connectRequest = new byte[5 + domainBytes.Length + 2];
            connectRequest[0] = SocksVersion;
            connectRequest[1] = CmdConnect;
            connectRequest[2] = 0x00;
            connectRequest[3] = AtypDomain;
            connectRequest[4] = (byte)domainBytes.Length;
            domainBytes.CopyTo(connectRequest.AsSpan(5));
            connectRequest[5 + domainBytes.Length] = (byte)((targetPort >> 8) & 0xFF);
            connectRequest[6 + domainBytes.Length] = (byte)(targetPort & 0xFF);
        }

        await upstreamStream.WriteAsync(connectRequest, cancellationToken).ConfigureAwait(false);
        await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var replyHeader = new byte[4];
        await ReadExactAsync(upstreamStream, replyHeader, cancellationToken).ConfigureAwait(false);
        if (replyHeader[0] != SocksVersion)
        {
            throw new ProxyConnectionException($"Неожиданная версия в ответе SOCKS5 CONNECT: {replyHeader[0]}.");
        }

        if (replyHeader[1] != 0x00)
        {
            throw new ProxyConnectionException($"Ошибка SOCKS5 CONNECT: {DescribeReplyCode(replyHeader[1])}");
        }

        int bindAddrLength = replyHeader[3] switch
        {
            AtypIpv4 => 4,
            AtypIpv6 => 16,
            AtypDomain => await ReadDomainLengthAsync(upstreamStream, cancellationToken).ConfigureAwait(false),
            _ => throw new ProxyConnectionException($"Неизвестный тип адреса в ответе SOCKS5: 0x{replyHeader[3]:X2}.")
        };

        var discard = new byte[bindAddrLength + 2];
        await ReadExactAsync(upstreamStream, discard, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadDomainLengthAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[1];
        await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        return lenBuf[0];
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new ProxyConnectionException("SOCKS5-прокси преждевременно закрыл соединение.");
            }

            offset += read;
        }
    }

    private static string DescribeReplyCode(byte code) => code switch
    {
        0x01 => "общая ошибка SOCKS-сервера (0x01)",
        0x02 => "соединение запрещено правилами (0x02)",
        0x03 => "сеть недоступна (0x03)",
        0x04 => "хост недоступен (0x04)",
        0x05 => "соединение отклонено целевым хостом (0x05)",
        0x06 => "истёк TTL (0x06)",
        0x07 => "команда не поддерживается (0x07)",
        0x08 => "тип адреса не поддерживается (0x08)",
        _ => $"код ошибки 0x{code:X2}"
    };
}
