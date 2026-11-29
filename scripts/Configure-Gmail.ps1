<#
.SYNOPSIS
    Stores Gmail SMTP settings for the API in its .NET User Secrets store (development).

.DESCRIPTION
    Requires Google 2-Step Verification and a Google App Password (https://myaccount.google.com/apppasswords).
    Never use the normal Gmail account password.

    - Verifies the API project and UserSecretsId, then writes Email:* keys through 'dotnet user-secrets'
      using raw UTF-8 standard input (no command-line exposure, no BOM corruption).
    - The App Password is read securely and never displayed. Google shows it as four groups of four letters;
      the spaces are display formatting only and are removed. No other characters are changed.
    - Verifies the API reads the same keys by running the API's 'check-config' command in Development.
    - Does not send any email. Use the administrator Email Diagnostics page afterwards.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress you@gmail.com

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -Disable
#>
[CmdletBinding()]
param(
    [string]$GmailAddress,
    [string]$FromName = 'VirtuThinko Security Policy Intelligence',
    [string[]]$AllowedTestRecipients = @(),
    [switch]$Disable,
    [switch]$SkipBuild,
    # Optional, for automation: a SecureString (never plain text). When omitted you are prompted.
    [System.Security.SecureString]$AppPassword
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\DevelopmentSecrets.ps1')

$root = Get-RepositoryRoot
$api = Get-ApiProject -RepositoryRoot $root
Write-Host "API project:    $($api.Path)"
Write-Host "UserSecretsId:  $($api.UserSecretsId) (verified)"

if ($Disable) {
    Set-ApiSecrets -Api $api -Values @{ 'Email:Enabled' = 'false' }
    Write-Host 'Email sending disabled (Email:Enabled=false). Other secrets were not changed.' -ForegroundColor Green
    return
}

if ([string]::IsNullOrWhiteSpace($GmailAddress)) { $GmailAddress = Read-Host 'Gmail (or Google Workspace) address' }
$GmailAddress = $GmailAddress.Trim()
if (-not (Test-EmailAddress $GmailAddress)) { throw 'Enter a valid Gmail address.' }
foreach ($recipient in $AllowedTestRecipients) {
    if (-not (Test-EmailAddress $recipient)) { throw "Invalid test recipient '$recipient'." }
}

Write-Host 'Enter the 16-character Google App Password (input is hidden; spaces are ignored).'
if ($AppPassword) { $secure = $AppPassword.Copy() } else { $secure = Read-Host 'App Password' -AsSecureString }
$plainAppPassword = ConvertTo-PlainText $secure
$secure.Dispose()
try {
    $plainAppPassword = ($plainAppPassword -replace '\s', '')
    if ($plainAppPassword -notmatch '^[A-Za-z]{16}$') {
        throw 'That does not look like a Google App Password (16 letters). Nothing was saved. Create one at https://myaccount.google.com/apppasswords.'
    }

    $values = @{
        'Email:Enabled'     = 'true'
        'Email:Host'        = 'smtp.gmail.com'
        'Email:Port'        = '587'
        'Email:Username'    = $GmailAddress
        'Email:Password'    = $plainAppPassword
        'Email:FromAddress' = $GmailAddress
        'Email:FromName'    = $FromName
    }
    for ($i = 0; $i -lt $AllowedTestRecipients.Count; $i++) {
        $values["Email:DiagnosticsAllowedRecipients:$i"] = $AllowedTestRecipients[$i].Trim()
    }
    Set-ApiSecrets -Api $api -Values $values
}
finally {
    $plainAppPassword = $null
    $values = $null
}

# Obsolete key from an earlier implementation; STARTTLS is now always enforced.
if (Remove-ApiSecret -Api $api -Key 'Email:UseStartTls') { Write-Host "Removed obsolete secret key 'Email:UseStartTls'." }
Write-Host 'Saved Email:* settings to API User Secrets (values not displayed).'

$dll = Get-ApiAssembly -Api $api -SkipBuild:$SkipBuild
$check = Invoke-DotNet -Arguments @($dll, 'check-config', '--require-email') -WorkingDirectory (Split-Path -Parent $dll) `
    -Environment @{ ASPNETCORE_ENVIRONMENT = 'Development'; DOTNET_ENVIRONMENT = 'Development' }
Write-Host $check.Output.TrimEnd()
if ($check.ExitCode -ne 0) { throw 'The API does not see a complete email configuration. See the report above.' }

Write-Host ''
Write-Host 'Gmail SMTP is configured and the API reads it. Restart the API if it is running.' -ForegroundColor Green
Write-Host 'Next: sign in as administrator, open Administration > Email diagnostics, run the checks, then optionally send a test email to yourself.'
Write-Host 'No email has been sent by this script.'
