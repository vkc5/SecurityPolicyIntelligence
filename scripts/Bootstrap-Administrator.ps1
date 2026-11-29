<#
.SYNOPSIS
    Creates the first administrator account for Security Policy Intelligence (development).

.DESCRIPTION
    - Verifies the repository, API project and its UserSecretsId.
    - Runs the API's bootstrap command with ASPNETCORE_ENVIRONMENT and DOTNET_ENVIRONMENT set to Development
      for that child process only, so User Secrets (the database connection) are loaded. The command prints which
      configuration sources it loaded, so a configuration mismatch is visible immediately.
    - Checks database connectivity and migrations before asking for a password.
    - Prompts for the password securely (twice), checks the password policy locally, and passes it to the
      bootstrap command on standard input as raw UTF-8. The password is never a command-line argument, never
      written to disk or User Secrets, and never printed.
    - Removes leftover Bootstrap:Email / Bootstrap:Password keys from an earlier implementation (only those keys).
    - Idempotent: re-running for an existing administrator changes nothing and never resets the password.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -Email you@company.example

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -CheckOnly
#>
[CmdletBinding()]
param(
    [string]$Email,
    [string]$FirstName = 'System',
    [string]$LastName = 'Administrator',
    [switch]$CheckOnly,
    [switch]$SkipBuild,
    # Optional, for automation: a SecureString (never plain text). When omitted you are prompted twice.
    [System.Security.SecureString]$Password
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\DevelopmentSecrets.ps1')

$root = Get-RepositoryRoot
$api = Get-ApiProject -RepositoryRoot $root
Write-Host "Repository:     $root"
Write-Host "API project:    $($api.Path)"
Write-Host "UserSecretsId:  $($api.UserSecretsId) (verified)"

if (-not $CheckOnly) {
    if ([string]::IsNullOrWhiteSpace($Email)) { $Email = Read-Host 'Administrator email address' }
    $Email = $Email.Trim()
    if (-not (Test-EmailAddress $Email)) { throw 'Enter a valid administrator email address.' }
}

$keys = Get-ApiSecretKeys -Api $api
if ($keys -notcontains 'ConnectionStrings:Database') {
    throw 'API User Secrets have no ConnectionStrings:Database. Run scripts\Initialize-Development.ps1 first.'
}

foreach ($legacy in @('Bootstrap:Password', 'Bootstrap:Email')) {
    if (Remove-ApiSecret -Api $api -Key $legacy) { Write-Host "Removed leftover secret key '$legacy' from an earlier implementation." }
}

$dll = Get-ApiAssembly -Api $api -SkipBuild:$SkipBuild
$childEnvironment = @{ ASPNETCORE_ENVIRONMENT = 'Development'; DOTNET_ENVIRONMENT = 'Development' }
$workingDirectory = Split-Path -Parent $dll

Write-Host ''
Write-Host 'Checking configuration and database (no account is created in this step)...'
$check = Invoke-DotNet -Arguments @($dll, 'bootstrap-admin', '--check-only') -WorkingDirectory $workingDirectory -Environment $childEnvironment
Write-Host $check.Output.TrimEnd()
if ($check.ExitCode -ne 0) {
    if ($check.Error) { Write-Host $check.Error.TrimEnd() -ForegroundColor Red }
    throw "Pre-flight check failed (exit $($check.ExitCode)). Nothing was created."
}

if ($CheckOnly) {
    Write-Host 'Check complete. No account was created.' -ForegroundColor Green
    return
}

Write-Host ''
Write-Host 'Password policy: at least 12 characters, upper- and lowercase letters, a number, a symbol, 4+ different characters.'
if ($Password) { $first = $Password.Copy(); $second = $Password.Copy() }
else {
    $first = Read-Host 'Administrator password' -AsSecureString
    $second = Read-Host 'Confirm password' -AsSecureString
}
$plainPassword = ConvertTo-PlainText $first
$plainConfirmation = ConvertTo-PlainText $second
try {
    if ($plainPassword -cne $plainConfirmation) { throw 'The passwords do not match. Nothing was created.' }
    $unique = @($plainPassword.ToCharArray() | Sort-Object -Unique -CaseSensitive).Count
    if ($plainPassword.Length -lt 12 -or $plainPassword -cnotmatch '[A-Z]' -or $plainPassword -cnotmatch '[a-z]' -or
        $plainPassword -notmatch '[0-9]' -or $plainPassword -notmatch '[^a-zA-Z0-9]' -or $unique -lt 4) {
        throw 'The password does not meet the policy. Nothing was created.'
    }

    $run = Invoke-DotNet -Arguments @($dll, 'bootstrap-admin', '--email', $Email, '--first-name', $FirstName, '--last-name', $LastName, '--password-stdin') `
        -StandardInput ($plainPassword + "`n") -WorkingDirectory $workingDirectory -Environment $childEnvironment
}
finally {
    $plainPassword = $null
    $plainConfirmation = $null
    $first.Dispose()
    $second.Dispose()
}

Write-Host $run.Output.TrimEnd()
if ($run.Error) { Write-Host $run.Error.TrimEnd() -ForegroundColor Red }
switch ($run.ExitCode) {
    0 { Write-Host 'Bootstrap finished and was verified. Sign in at https://localhost:7001/Account/Login' -ForegroundColor Green }
    4 { throw 'Bootstrap was rejected by the safety rules (see message above). Nothing was changed.' }
    5 { throw 'The account was created but could not be verified. Inspect the database before retrying.' }
    default { throw "Bootstrap failed (exit $($run.ExitCode))." }
}
