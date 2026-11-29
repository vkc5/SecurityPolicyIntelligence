using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Infrastructure.Email;

namespace SecurityPolicy.IntegrationTests.Phase2;

/// <summary>
/// Exercises the real MailKit sender against controlled local endpoints. Nothing here contacts Gmail or
/// sends an email; real Gmail authentication and delivery must be verified manually.
/// </summary>
public sealed class EmailDeliveryTests
{
    private static readonly EmailMessage Message = new("someone@example.test", "Someone", "Subject", "<p>Body</p>", "Body", "test");

    [Fact]
    public async Task MissingConfigurationIsReportedWithoutAttemptingDelivery()
    {
        EmailSendResult result = await Sender(new EmailOptions()).SendAsync(Message, CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.Equal(EmailFailureKind.NotConfigured, result.Failure);
    }

    [Fact]
    public async Task InvalidConfigurationIsReported()
    {
        EmailOptions options = Configured("smtp.gmail.com", 465);
        EmailSendResult result = await Sender(options).SendAsync(Message, CancellationToken.None);
        Assert.Equal(EmailFailureKind.InvalidConfiguration, result.Failure);
    }

    [Fact]
    public async Task UnresolvableHostIsClassifiedAsDnsFailure()
    {
        EmailSendResult result = await Sender(Configured("smtp.does-not-exist.invalid", 587)).SendAsync(Message, CancellationToken.None);
        Assert.Equal(EmailFailureKind.DnsFailure, result.Failure);
    }

    [Fact]
    public async Task ClosedPortIsClassifiedAsConnectionFailure()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        EmailSendResult result = await Sender(Configured("127.0.0.1", port)).SendAsync(Message, CancellationToken.None);
        Assert.Equal(EmailFailureKind.ConnectionFailed, result.Failure);
    }

    [Fact]
    public async Task ServerWithoutStartTlsIsRefusedBeforeCredentialsAreSent()
    {
        using var server = new FakeSmtpServer(offerStartTls: false);
        EmailSendResult result = await Sender(Configured("127.0.0.1", server.Port)).SendAsync(Message, CancellationToken.None);
        Assert.Equal(EmailFailureKind.TlsFailure, result.Failure);
        Assert.DoesNotContain("AUTH", server.Received, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-app-password", server.Received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnresponsiveServerIsClassifiedAsTimeout()
    {
        using var server = new FakeSmtpServer(offerStartTls: false, silent: true);
        EmailOptions options = Configured("127.0.0.1", server.Port);
        options.TimeoutSeconds = 5;
        EmailSendResult result = await Sender(options).SendAsync(Message, CancellationToken.None);
        Assert.Equal(EmailFailureKind.Timeout, result.Failure);
        Assert.DoesNotContain("secret-app-password", result.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidationFlagsGmailSpecificProblemsWithoutEchoingSecrets()
    {
        EmailOptions options = Configured("smtp.gmail.com", 587);
        options.Password = "abcd efgh ijkl mnop";
        options.FromAddress = "alias@example.test";
        IReadOnlyList<string> issues = options.Validate();
        Assert.Contains(issues, i => i.Contains("spaces", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.StartsWith("Warning:", StringComparison.Ordinal));
        Assert.DoesNotContain(issues, i => i.Contains("abcd", StringComparison.Ordinal));
    }

    private static EmailOptions Configured(string host, int port) => new()
    {
        Enabled = true,
        Host = host,
        Port = port,
        FromAddress = "sender@example.test",
        Username = "sender@example.test",
        Password = "secret-app-password",
        TimeoutSeconds = 10
    };

    private static IEmailSender Sender(EmailOptions options) =>
        new SmtpEmailSender(new StaticOptionsMonitor<EmailOptions>(options), new TestEnvironment(), NullLogger<SmtpEmailSender>.Instance);

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>Minimal SMTP responder on loopback that records what the client sent.</summary>
    private sealed class FakeSmtpServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly StringBuilder received = new();
        private readonly CancellationTokenSource stop = new();

        public FakeSmtpServer(bool offerStartTls, bool silent = false)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(() => ServeAsync(offerStartTls, silent));
        }

        public int Port { get; }
        public string Received { get { lock (received) { return received.ToString(); } } }

        private async Task ServeAsync(bool offerStartTls, bool silent)
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                await using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                if (silent)
                {
                    await Task.Delay(Timeout.Infinite, stop.Token);
                }

                await writer.WriteLineAsync("220 fake.local ESMTP test");
                while (await reader.ReadLineAsync(stop.Token) is { } line)
                {
                    lock (received) { received.AppendLine(line); }
                    if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("250-fake.local");
                        if (offerStartTls) { await writer.WriteLineAsync("250-STARTTLS"); }
                        await writer.WriteLineAsync("250 AUTH PLAIN LOGIN");
                    }
                    else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("221 bye");
                        return;
                    }
                    else
                    {
                        await writer.WriteLineAsync("502 not implemented");
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // Test server shutting down.
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
        }
    }
}
