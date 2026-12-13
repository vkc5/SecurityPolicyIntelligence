using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Application.Security;

namespace SecurityPolicy.Infrastructure.Security;

/// <summary>Authenticator keys at rest: ASP.NET Core Data Protection with a dedicated purpose.</summary>
internal sealed class DataProtectionMfaSecretProtector(IDataProtectionProvider provider) : IMfaSecretProtector
{
    private readonly IDataProtector protector = provider.CreateProtector("SecurityPolicy.Mfa.AuthenticatorKey.v1");

    public string Protect(string value) => protector.Protect(value);

    public string? Unprotect(string value)
    {
        try
        {
            return protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>Used while scanning is disabled. Never called by the upload path in that case; reports an error if it is.</summary>
internal sealed class DisabledMalwareScanner : IMalwareScanner
{
    public string Engine => "none";

    public Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
        Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Error, Engine, SafeError: "Malware scanning is not configured."));
}

/// <summary>
/// ClamAV daemon (clamd) client using the INSTREAM command over TCP. Only loopback hosts are accepted, so uploaded
/// files never leave the API host. clamd's StreamMaxLength must be at least the upload limit, otherwise large files
/// are reported as errors (and rejected when fail-closed).
/// </summary>
internal sealed class ClamAvScanner(IOptions<MalwareScanningOptions> options, ILogger<ClamAvScanner> logger) : IMalwareScanner
{
    private const int ChunkSize = 64 * 1024;

    public string Engine => "ClamAV (clamd)";

    public async Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
    {
        MalwareScanningOptions settings = options.Value;
        if (!IsLoopback(settings.Host))
        {
            return new MalwareScanResult(MalwareScanVerdict.Error, Engine, SafeError: "The scanner host must be a loopback address.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(settings.Host, settings.Port, timeout.Token);
            await using NetworkStream network = client.GetStream();
            string reply = await InstreamAsync(network, content, timeout.Token);
            return Interpret(reply, Engine);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Malware scan timed out.");
            return new MalwareScanResult(MalwareScanVerdict.Error, Engine, SafeError: "timeout");
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
            logger.LogWarning("Malware scanner unavailable ({ExceptionType}).", exception.GetType().Name);
            return new MalwareScanResult(MalwareScanVerdict.Error, Engine, SafeError: "unavailable");
        }
    }

    /// <summary>"zINSTREAM\0", length-prefixed chunks, a zero-length terminator; the reply ends with a NUL.</summary>
    internal static async Task<string> InstreamAsync(Stream network, Stream content, CancellationToken cancellationToken)
    {
        await network.WriteAsync("zINSTREAM\0"u8.ToArray(), cancellationToken);
        byte[] buffer = new byte[ChunkSize];
        byte[] length = new byte[4];
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)read);
            await network.WriteAsync(length, cancellationToken);
            await network.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        BinaryPrimitives.WriteUInt32BigEndian(length, 0);
        await network.WriteAsync(length, cancellationToken);
        await network.FlushAsync(cancellationToken);

        using var reply = new MemoryStream();
        byte[] chunk = new byte[256];
        while (reply.Length < 4096 && (read = await network.ReadAsync(chunk, cancellationToken)) > 0)
        {
            reply.Write(chunk, 0, read);
            if (chunk[read - 1] == 0)
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(reply.ToArray()).TrimEnd('\0', '\n', '\r', ' ');
    }

    /// <summary>"stream: OK", "stream: Eicar-Test-Signature FOUND", "INSTREAM size limit exceeded. ERROR".</summary>
    internal static MalwareScanResult Interpret(string reply, string engine)
    {
        if (reply.EndsWith(" FOUND", StringComparison.Ordinal))
        {
            string signature = reply[..^" FOUND".Length];
            int colon = signature.IndexOf(": ", StringComparison.Ordinal);
            signature = colon >= 0 ? signature[(colon + 2)..] : signature;
            return new MalwareScanResult(MalwareScanVerdict.Infected, engine, Signature: signature.Length > 100 ? signature[..100] : signature);
        }

        return reply.EndsWith(": OK", StringComparison.Ordinal) || reply == "OK"
            ? new MalwareScanResult(MalwareScanVerdict.Clean, engine)
            : new MalwareScanResult(MalwareScanVerdict.Error, engine, SafeError: reply.Contains("size limit", StringComparison.OrdinalIgnoreCase) ? "size_limit" : "scanner_error");
    }

    internal static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address));
}
