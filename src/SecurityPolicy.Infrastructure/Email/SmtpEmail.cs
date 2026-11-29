using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Contracts.Administration;

namespace SecurityPolicy.Infrastructure.Email;

/// <summary>
/// Gmail SMTP settings. Username/Password are the Gmail address and a Google App Password (never the normal
/// account password). Secrets come from API User Secrets in development and environment variables or a
/// secret manager in deployment. MVC never receives them.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public bool Enabled { get; set; }
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public string FromName { get; set; } = "VirtuThinko Security Policy Intelligence";
    public string FromAddress { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>Administrator-only diagnostics page. Enabled in Development configuration only by default.</summary>
    public bool DiagnosticsEnabled { get; set; }

    /// <summary>Extra approved test recipients; the requesting administrator's own address is always allowed.</summary>
    public List<string> DiagnosticsAllowedRecipients { get; set; } = [];

    public bool HasRequiredValues =>
        !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress) &&
        !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);

    /// <summary>Returns problems with the configuration without ever including secret values.</summary>
    public IReadOnlyList<string> Validate()
    {
        var issues = new List<string>();
        if (!Enabled)
        {
            issues.Add("Email:Enabled is false. Run scripts/Configure-Gmail.ps1 to configure and enable Gmail SMTP.");
        }

        if (string.IsNullOrWhiteSpace(Host)) { issues.Add("Email:Host is missing."); }
        if (Port is < 1 or > 65535) { issues.Add("Email:Port must be between 1 and 65535."); }
        if (Port == 465) { issues.Add("Port 465 uses implicit TLS. This system uses STARTTLS on port 587."); }
        if (string.IsNullOrWhiteSpace(Username)) { issues.Add("Email:Username (the Gmail address) is missing."); }
        if (string.IsNullOrWhiteSpace(Password)) { issues.Add("Email:Password (the Google App Password) is missing."); }
        if (string.IsNullOrWhiteSpace(FromAddress)) { issues.Add("Email:FromAddress is missing."); }
        else if (!new EmailAddressAttribute().IsValid(FromAddress)) { issues.Add("Email:FromAddress is not a valid email address."); }
        if (TimeoutSeconds is < 5 or > 120) { issues.Add("Email:TimeoutSeconds must be between 5 and 120."); }
        if (!string.IsNullOrWhiteSpace(Password) && Password.Contains(' ', StringComparison.Ordinal))
        {
            issues.Add("Email:Password contains spaces. Store the 16-character App Password without spaces.");
        }

        if (!string.IsNullOrWhiteSpace(FromAddress) && !string.IsNullOrWhiteSpace(Username) &&
            !string.Equals(FromAddress.Trim(), Username.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            issues.Add("Warning: Email:FromAddress differs from Email:Username. Gmail rewrites the sender unless the address is a verified alias.");
        }

        return issues;
    }

    public bool IsBlocking(string issue) => !issue.StartsWith("Warning:", StringComparison.Ordinal);
}

/// <summary>Carries a classified, safe description while preserving the original exception.</summary>
public sealed class EmailDeliveryException(EmailFailureKind kind, string safeMessage, Exception? inner = null)
    : Exception(safeMessage, inner)
{
    public EmailFailureKind Kind { get; } = kind;
}

/// <summary>Gmail SMTP via MailKit with mandatory STARTTLS and normal certificate validation.</summary>
internal sealed class SmtpEmailSender(
    IOptionsMonitor<EmailOptions> options,
    IHostEnvironment environment,
    ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        EmailOptions settings = options.CurrentValue;
        try
        {
            EnsureConfigured(settings);
            using var client = new SmtpClient { Timeout = settings.TimeoutSeconds * 1000 };
            await ConnectAsync(client, settings, cancellationToken);
            await AuthenticateAsync(client, settings, cancellationToken);
            await SubmitAsync(client, Build(settings, message), cancellationToken);
            await client.DisconnectAsync(true, CancellationToken.None);
            logger.LogInformation("SMTP server accepted {EmailCategory} email.", message.Category);
            return EmailSendResult.Accepted();
        }
        catch (EmailDeliveryException exception)
        {
            LogFailure(exception, message.Category);
            return EmailSendResult.Failed(exception.Kind, exception.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    internal static void EnsureConfigured(EmailOptions settings)
    {
        if (!settings.Enabled || !settings.HasRequiredValues)
        {
            throw new EmailDeliveryException(EmailFailureKind.NotConfigured,
                "Email is not configured, so no message was sent. An administrator must configure Gmail SMTP.");
        }

        if (settings.Validate().Any(settings.IsBlocking))
        {
            throw new EmailDeliveryException(EmailFailureKind.InvalidConfiguration,
                "The email configuration is invalid, so no message was sent. See the email diagnostics page.");
        }
    }

    internal static async Task ResolveAsync(EmailOptions settings, CancellationToken cancellationToken)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(settings.Host, cancellationToken);
            if (addresses.Length == 0)
            {
                throw new EmailDeliveryException(EmailFailureKind.DnsFailure, "The SMTP host name could not be resolved.");
            }
        }
        catch (SocketException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.DnsFailure,
                "The SMTP host name could not be resolved. Check the network connection and DNS.", exception);
        }
    }

    internal static async Task ConnectAsync(SmtpClient client, EmailOptions settings, CancellationToken cancellationToken)
    {
        using var timeout = Linked(settings, cancellationToken);
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.StartTls, timeout.Token);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData)
        {
            throw new EmailDeliveryException(EmailFailureKind.DnsFailure,
                "The SMTP host name could not be resolved. Check the network connection and DNS.", exception);
        }
        catch (SocketException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.ConnectionFailed,
                "Could not open a connection to the SMTP server. A firewall or network policy may block port " + settings.Port + ".", exception);
        }
        catch (SslHandshakeException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.TlsFailure,
                "The secure (TLS) connection to the SMTP server could not be established. Certificate validation was not bypassed.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.TlsFailure,
                "The SMTP server did not offer STARTTLS, so no credentials were sent.", exception);
        }
        catch (SmtpProtocolException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.ConnectionFailed,
                "The SMTP server closed or broke the connection during the greeting.", exception);
        }
        catch (Exception exception) when (IsTimeout(exception, cancellationToken))
        {
            throw new EmailDeliveryException(EmailFailureKind.Timeout,
                $"The SMTP server did not respond within {settings.TimeoutSeconds} seconds while connecting.", exception);
        }
        catch (IOException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.TlsFailure,
                "The connection failed while negotiating TLS with the SMTP server.", exception);
        }
    }

    internal static async Task AuthenticateAsync(SmtpClient client, EmailOptions settings, CancellationToken cancellationToken)
    {
        using var timeout = Linked(settings, cancellationToken);
        try
        {
            await client.AuthenticateAsync(settings.Username.Trim(), settings.Password, timeout.Token);
        }
        catch (AuthenticationException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.AuthenticationFailed,
                "Gmail rejected the SMTP credentials. Use the Gmail address with a valid Google App Password (2-Step Verification required).", exception);
        }
        catch (SmtpCommandException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.AuthenticationFailed,
                "Gmail rejected the SMTP login command (status " + (int)exception.StatusCode + ").", exception);
        }
        catch (SmtpProtocolException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.SubmissionFailed,
                "The SMTP connection failed during authentication.", exception);
        }
        catch (Exception exception) when (IsTimeout(exception, cancellationToken))
        {
            throw new EmailDeliveryException(EmailFailureKind.Timeout,
                $"The SMTP server did not respond within {settings.TimeoutSeconds} seconds during authentication.", exception);
        }
        catch (IOException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.ConnectionFailed,
                "The SMTP connection was interrupted during authentication.", exception);
        }
    }

    internal static async Task SubmitAsync(SmtpClient client, MimeMessage message, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, client.Timeout / 1000)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            await client.SendAsync(message, linked.Token);
        }
        catch (SmtpCommandException exception)
        {
            string what = exception.ErrorCode switch
            {
                SmtpErrorCode.RecipientNotAccepted => "the recipient address",
                SmtpErrorCode.SenderNotAccepted => "the sender address",
                SmtpErrorCode.MessageNotAccepted => "the message",
                _ => "a command"
            };
            throw new EmailDeliveryException(EmailFailureKind.CommandRejected,
                $"The SMTP server rejected {what} (status {(int)exception.StatusCode}).", exception);
        }
        catch (SmtpProtocolException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.SubmissionFailed,
                "The SMTP connection failed while submitting the message.", exception);
        }
        catch (Exception exception) when (IsTimeout(exception, cancellationToken))
        {
            throw new EmailDeliveryException(EmailFailureKind.Timeout,
                "The SMTP server did not accept the message in time.", exception);
        }
        catch (IOException exception)
        {
            throw new EmailDeliveryException(EmailFailureKind.SubmissionFailed,
                "The SMTP connection was interrupted while submitting the message.", exception);
        }
    }

    internal static MimeMessage Build(EmailOptions settings, EmailMessage message)
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(settings.FromName, settings.FromAddress.Trim()));
        mime.To.Add(new MailboxAddress(message.ToName, message.ToAddress));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { HtmlBody = message.HtmlBody, TextBody = message.TextBody }.ToMessageBody();
        return mime;
    }

    private void LogFailure(EmailDeliveryException exception, string category)
    {
        // Sanitized: classification, exception types and SMTP status only. Never credentials, tokens,
        // links or message bodies. Server response text is logged in Development only.
        Exception? inner = exception.InnerException;
        string? status = inner is SmtpCommandException command ? ((int)command.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        string? socket = (inner as SocketException)?.SocketErrorCode.ToString();
        string? serverResponse = environment.IsDevelopment() && inner is SmtpCommandException or AuthenticationException
            ? Truncate(inner.Message, 200)
            : null;
        logger.LogWarning(
            "Email {EmailCategory} not sent: {FailureKind} ({InnerType}; SMTP status {SmtpStatus}; socket {SocketError}; server: {ServerResponse})",
            category, exception.Kind, inner?.GetType().Name ?? "none", status ?? "n/a", socket ?? "n/a", serverResponse ?? "n/a");
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static CancellationTokenSource Linked(EmailOptions settings, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return source;
    }

    private static bool IsTimeout(Exception exception, CancellationToken callerToken) =>
        exception is TimeoutException || (exception is OperationCanceledException && !callerToken.IsCancellationRequested);
}

/// <summary>
/// Administrator diagnostics: checks configuration, DNS, TCP reachability, STARTTLS, Gmail authentication and,
/// only when explicitly requested, submits one test email to an approved recipient.
/// </summary>
internal sealed class EmailDiagnostics(
    IOptionsMonitor<EmailOptions> options,
    EmailTemplates templates,
    TimeProvider clock,
    ILogger<EmailDiagnostics> logger) : IEmailDiagnostics
{
    public EmailConfigurationStatusResponse GetStatus()
    {
        EmailOptions settings = options.CurrentValue;
        IReadOnlyList<string> issues = settings.Validate();
        return new EmailConfigurationStatusResponse(settings.Enabled,
            string.IsNullOrWhiteSpace(settings.Host) ? null : settings.Host, settings.Port, "STARTTLS",
            string.IsNullOrWhiteSpace(settings.FromAddress) ? null : settings.FromAddress, settings.FromName,
            !string.IsNullOrWhiteSpace(settings.Username), !string.IsNullOrWhiteSpace(settings.Password),
            settings.Enabled && settings.HasRequiredValues && !issues.Any(settings.IsBlocking), issues,
            settings.DiagnosticsAllowedRecipients.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList());
    }

    public async Task<EmailDiagnosticsResponse> RunAsync(bool sendTestEmail, string? recipient, string requestedBy, CancellationToken cancellationToken)
    {
        EmailOptions settings = options.CurrentValue;
        var steps = new List<EmailDiagnosticStepResponse>();
        bool? accepted = null;

        bool Record(string name, Func<string> pass, Exception? failure, long elapsed)
        {
            steps.Add(failure is null
                ? new EmailDiagnosticStepResponse(name, "Passed", pass(), elapsed)
                : new EmailDiagnosticStepResponse(name, "Failed", failure.Message, elapsed));
            return failure is null;
        }

        void Skip(params string[] names) =>
            steps.AddRange(names.Select(n => new EmailDiagnosticStepResponse(n, "Skipped", "Skipped because an earlier step failed.", 0)));

        var watch = Stopwatch.StartNew();
        Exception? error = Capture(() => SmtpEmailSender.EnsureConfigured(settings));
        if (!Record("Configuration", () => "Required settings are present and valid. Secret values are not displayed.", error, watch.ElapsedMilliseconds))
        {
            Skip("DNS resolution", "TCP connection", "STARTTLS negotiation", "Gmail authentication", "Test email submission");
            return Finish(steps, accepted);
        }

        watch.Restart();
        error = await CaptureAsync(() => SmtpEmailSender.ResolveAsync(settings, cancellationToken));
        if (!Record("DNS resolution", () => $"{settings.Host} resolved.", error, watch.ElapsedMilliseconds))
        {
            Skip("TCP connection", "STARTTLS negotiation", "Gmail authentication", "Test email submission");
            return Finish(steps, accepted);
        }

        watch.Restart();
        error = await CaptureAsync(async () =>
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            try
            {
                await tcp.ConnectAsync(settings.Host, settings.Port, timeout.Token);
            }
            catch (SocketException exception)
            {
                throw new EmailDeliveryException(EmailFailureKind.ConnectionFailed,
                    $"TCP connection to {settings.Host}:{settings.Port} failed ({exception.SocketErrorCode}). A firewall or network may block it.", exception);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new EmailDeliveryException(EmailFailureKind.Timeout,
                    $"TCP connection to {settings.Host}:{settings.Port} timed out.", exception);
            }
        });
        if (!Record("TCP connection", () => $"Connected to {settings.Host}:{settings.Port}.", error, watch.ElapsedMilliseconds))
        {
            Skip("STARTTLS negotiation", "Gmail authentication", "Test email submission");
            return Finish(steps, accepted);
        }

        using var client = new SmtpClient { Timeout = settings.TimeoutSeconds * 1000 };
        watch.Restart();
        error = await CaptureAsync(() => SmtpEmailSender.ConnectAsync(client, settings, cancellationToken));
        if (!Record("STARTTLS negotiation", () => $"TLS negotiated ({client.SslProtocol}); the server certificate was validated normally.", error, watch.ElapsedMilliseconds))
        {
            Skip("Gmail authentication", "Test email submission");
            return Finish(steps, accepted);
        }

        watch.Restart();
        error = await CaptureAsync(() => SmtpEmailSender.AuthenticateAsync(client, settings, cancellationToken));
        if (!Record("Gmail authentication", () => "Gmail accepted the App Password. No message was sent by this step.", error, watch.ElapsedMilliseconds))
        {
            Skip("Test email submission");
            await DisconnectQuietly(client);
            return Finish(steps, accepted);
        }

        if (!sendTestEmail)
        {
            steps.Add(new EmailDiagnosticStepResponse("Test email submission", "Skipped", "Not requested. No email was sent.", 0));
            await DisconnectQuietly(client);
            return Finish(steps, accepted);
        }

        string target = (recipient ?? string.Empty).Trim();
        watch.Restart();
        error = await CaptureAsync(() => SmtpEmailSender.SubmitAsync(client,
            SmtpEmailSender.Build(settings, templates.DiagnosticTest(target, requestedBy, clock.GetUtcNow())), cancellationToken));
        accepted = error is null;
        Record("Test email submission", () => $"Gmail accepted the test message for {target}. Check that inbox (and spam) to confirm delivery.", error, watch.ElapsedMilliseconds);
        await DisconnectQuietly(client);
        return Finish(steps, accepted);
    }

    private EmailDiagnosticsResponse Finish(List<EmailDiagnosticStepResponse> steps, bool? accepted)
    {
        bool succeeded = steps.All(s => s.Status != "Failed");
        EmailDiagnosticStepResponse? failed = steps.FirstOrDefault(s => s.Status == "Failed");
        if (failed is not null)
        {
            logger.LogWarning("Email diagnostics failed at step {DiagnosticStep}.", failed.Name);
        }

        return new EmailDiagnosticsResponse(succeeded, steps, accepted,
            "SMTP acceptance means Gmail took responsibility for the message. It does not prove inbox delivery: confirm receipt in the recipient mailbox.");
    }

    private static async Task DisconnectQuietly(SmtpClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(true, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is IOException or SmtpProtocolException or ServiceNotConnectedException or OperationCanceledException)
        {
            // Disconnection failures do not change the diagnostic outcome.
        }
    }

    private static Exception? Capture(Action action)
    {
        try { action(); return null; }
        catch (EmailDeliveryException exception) { return exception; }
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try { await action(); return null; }
        catch (EmailDeliveryException exception) { return exception; }
    }
}
