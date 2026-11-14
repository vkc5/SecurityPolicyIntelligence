# Run from the repository root. Writes secrets locally; never prints them.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath 'SecurityPolicyIntelligence.sln')) {
    throw 'Run this script from the repository root.'
}
if (-not (Test-Path -LiteralPath '.env')) {
    $secretBytes = New-Object byte[] 48
    $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($secretBytes) } finally { $random.Dispose() }
    $localPassword = [Convert]::ToBase64String($secretBytes)
    $envText = "POSTGRES_DB=securitypolicy_db`nPOSTGRES_USER=securitypolicy_user`nPOSTGRES_PASSWORD=$localPassword`nPOSTGRES_PORT=5433`n"
    [IO.File]::WriteAllText((Join-Path (Get-Location) '.env'), $envText, (New-Object Text.UTF8Encoding($false)))
}
$settings = @{}
Get-Content -LiteralPath '.env' | ForEach-Object {
    if ($_ -match '^([A-Z_]+)=(.*)$') { $settings[$matches[1]] = $matches[2] }
}
foreach ($key in @('POSTGRES_DB','POSTGRES_USER','POSTGRES_PASSWORD','POSTGRES_PORT')) {
    if ([string]::IsNullOrWhiteSpace($settings[$key])) { throw "Missing $key in .env" }
}
# Restrict values so the connection string cannot be injected through local configuration.
foreach ($key in @('POSTGRES_DB','POSTGRES_USER')) {
    if ($settings[$key] -notmatch '^[a-zA-Z0-9_]+$') { throw "Invalid $key in .env" }
}
if ($settings.POSTGRES_PASSWORD -notmatch '^[a-zA-Z0-9+/=]{32,}$') {
    throw 'Use at least 32 characters from the Base64 alphabet for POSTGRES_PASSWORD.'
}
$localPort = 0
if (-not [int]::TryParse($settings.POSTGRES_PORT, [ref]$localPort) -or $localPort -lt 1024 -or $localPort -gt 65535) {
    throw 'POSTGRES_PORT must be an available unprivileged TCP port.'
}
$connection = "Host=127.0.0.1;Port=$localPort;Database=$($settings.POSTGRES_DB);Username=$($settings.POSTGRES_USER);Password=$($settings.POSTGRES_PASSWORD);Timeout=5;Command Timeout=10;Include Error Detail=false"
# Standard input avoids exposing the password in the process command line.
@{ 'ConnectionStrings:Database' = $connection } | ConvertTo-Json -Compress |
    dotnet user-secrets set --project src/SecurityPolicy.Api
if ($LASTEXITCODE -ne 0) { throw 'Could not configure API User Secrets.' }
Write-Host 'Local .env and API User Secrets configured. No credentials were printed.'
