# Gmail SMTP configuration

The **API** sends all email with MailKit through Gmail: `smtp.gmail.com`, port **587**, **STARTTLS**
(`SecureSocketOptions.StartTls`), authenticated with your Gmail address and a **Google App Password**. TLS certificate
validation is never disabled. The MVC application never receives SMTP settings.

## Prerequisites

1. Turn on **2-Step Verification** for the Google account (required for App Passwords).
2. Create an App Password at <https://myaccount.google.com/apppasswords> (name it e.g. "Security Policy Intelligence").
   Google shows 16 letters in four groups. **Never use the normal Gmail account password.**
   Google Workspace accounts work the same way if the administrator allows App Passwords.

## Configure (development)

From the repository root in your own PowerShell window:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress you@gmail.com
# optional: also allow another approved test recipient for the diagnostics page
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress you@gmail.com -AllowedTestRecipients tester@example.com
```

The script:
- verifies the API project and its `UserSecretsId` (`securitypolicy-api-development`);
- prompts for the App Password without echoing it and removes only the display spaces (refuses anything that is not
  16 letters, so a normal password is not stored by mistake);
- writes `Email:Enabled=true`, `Email:Host`, `Email:Port`, `Email:Username`, `Email:Password`, `Email:FromAddress`
  (= the Gmail address), `Email:FromName` and optional `Email:DiagnosticsAllowedRecipients:n` to the API User Secrets
  file, preserving every other key, and removes the obsolete `Email:UseStartTls` key from an earlier implementation;
- runs `SecurityPolicy.Api check-config --require-email` in Development to prove the API reads the same keys
  (presence only — no values are printed);
- sends no email.

Restart the API afterwards. Disable sending with `scripts\Configure-Gmail.ps1 -Disable`.

> Why the script writes the secrets file instead of piping JSON to `dotnet user-secrets set`: on Windows PowerShell
> 5.1 the child process's standard input is prefixed with a UTF-8 BOM when the console uses UTF-8, and
> `dotnet user-secrets` then fails with "'0xEF' is an invalid start of a value". The script merges into
> `%APPDATA%\Microsoft\UserSecrets\securitypolicy-api-development\secrets.json` (the file that tool maintains) with an
> atomic replace and then verifies it with `dotnet user-secrets list` and the API.

### Configuration reference (`Email` section, API only)

| Key | Default | Notes |
| --- | --- | --- |
| `Enabled` | false | Nothing is sent unless true |
| `Host` / `Port` | smtp.gmail.com / 587 | Port 465 is rejected (implicit TLS is not used) |
| `Username` / `Password` | — | Gmail address / App Password (secret) |
| `FromAddress` / `FromName` | — / "VirtuThinko Security Policy Intelligence" | Gmail rewrites the sender unless FromAddress is the account or a verified alias (diagnostics warn) |
| `TimeoutSeconds` | 20 | 5–120 |
| `DiagnosticsEnabled` | false (true in `appsettings.Development.json`) | Enables the administrator diagnostics page |
| `DiagnosticsAllowedRecipients` | [] | Extra approved test recipients; the requesting administrator's address is always allowed |

`App:PublicBaseUrl` (API) is the HTTPS origin used in emailed links — `https://localhost:7001` in Development.
**Localhost links only work on the machine running the development MVC site.** Production must set the real HTTPS
origin. Deployment must supply these values through environment variables (`Email__Password`, …) or a secret manager.

## Behaviour

- Missing settings never block startup; non-email features keep working.
- Every email-dependent operation reports its real result: `Sent` (Gmail **accepted** the message — inbox delivery is
  not confirmed), `Failed` (with a safe reason), or `NotConfigured`. Invitations that fail can be **resent** from the
  user's page. Password-reset and notification emails are queued in-process (so response timing does not reveal
  whether an account exists) and their outcome is written to the audit log; queued messages are lost if the API stops
  first.
- Failures are classified: `NotConfigured`, `InvalidConfiguration`, `DnsFailure`, `ConnectionFailed`, `TlsFailure`,
  `AuthenticationFailed`, `CommandRejected`, `Timeout`, `SubmissionFailed`. The original exception is preserved as the
  inner exception of `EmailDeliveryException`.
- Logs contain the category, failure kind, exception type, SMTP status code and socket error; in Development also the
  SMTP server's short response text. Logs never contain the App Password, authentication exchange, tokens, links or
  message bodies.

## Diagnostics page (administrators, Development)

**Administration → Email diagnostics** runs, in order: configuration → DNS resolution → TCP to `smtp.gmail.com:587` →
STARTTLS negotiation (certificate validated) → Gmail authentication → *optional* test email. Each step shows
Passed/Failed/Skipped and its duration. A test email is sent only when the checkbox is ticked and only to your own
address or an allowed recipient. "Test email submission: Passed" means Gmail accepted it; check the inbox (and spam) to
confirm delivery.

## Troubleshooting

| Diagnostic result | Likely cause and fix |
| --- | --- |
| Configuration failed | Run Configure-Gmail.ps1, restart the API. Check `check-config` output. |
| DNS resolution failed | No network/DNS; corporate DNS filtering. |
| TCP connection failed / timed out | Firewall, VPN or ISP blocks outbound 587. Try another network. |
| STARTTLS failed | TLS interception (proxy/antivirus) or outdated system certificates. Do not disable validation. |
| Authentication failed (535 5.7.8) | Wrong App Password, 2-Step Verification off, App Password revoked, or the normal password was used. Create a new App Password. |
| Command rejected | Gmail refused the sender/recipient/message (e.g. FromAddress not owned, sending limits). |
| Sent, but nothing arrives | Check spam; Gmail daily sending limits; recipient filtering. Delivery is outside SMTP acceptance. |
