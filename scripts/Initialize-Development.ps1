<#
.SYNOPSIS
    Prepares local development configuration: .env for Docker Compose and the API database connection in
    API User Secrets. Never prints credentials.

.DESCRIPTION
    - Creates .env with a random 48-byte password only when .env is absent AND the PostgreSQL volume has not been
      initialized yet. If the volume already exists, a new password would not match it; use
      -RestoreEnvFromUserSecrets to rebuild .env from the existing API connection string instead.
    - POSTGRES_APP_DB (optional) names the application database. It defaults to POSTGRES_DB. When it differs,
      the database is created inside the running container if it does not exist (nothing is ever dropped).
    - Writes ConnectionStrings:Database through 'dotnet user-secrets' using raw UTF-8 standard input.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1 -RestoreEnvFromUserSecrets
#>
[CmdletBinding()]
param(
    [switch]$RestoreEnvFromUserSecrets,
    [string]$ComposeDatabase = 'securitypolicy_db'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\DevelopmentSecrets.ps1')

$root = Get-RepositoryRoot
Set-Location -LiteralPath $root
$api = Get-ApiProject -RepositoryRoot $root
$envPath = Join-Path $root '.env'
$utf8 = New-Object Text.UTF8Encoding($false)

function Test-ComposeVolume {
    $docker = Get-Command docker -ErrorAction SilentlyContinue
    if (-not $docker) { return $false }
    $names = & docker volume ls --format '{{.Name}}' 2>$null
    return ($names -contains 'securitypolicy_postgres_data')
}

if (-not (Test-Path -LiteralPath $envPath)) {
    if ($RestoreEnvFromUserSecrets) {
        if (-not (Test-Path -LiteralPath $api.SecretsPath)) { throw 'No API User Secrets found to restore from.' }
        $existing = (Get-Content -LiteralPath $api.SecretsPath -Raw | ConvertFrom-Json).'ConnectionStrings:Database'
        if ([string]::IsNullOrWhiteSpace($existing)) { throw 'API User Secrets contain no ConnectionStrings:Database to restore from.' }
        $parts = @{}
        foreach ($segment in $existing.Split(';')) {
            if ($segment -match '^\s*([^=]+?)\s*=\s*(.*)$') { $parts[$matches[1].ToLowerInvariant()] = $matches[2] }
        }
        foreach ($required in @('port', 'database', 'username', 'password')) {
            if (-not $parts.ContainsKey($required)) { throw "The existing connection string has no '$required' component." }
        }
        $envText = "POSTGRES_DB=$ComposeDatabase`nPOSTGRES_APP_DB=$($parts['database'])`nPOSTGRES_USER=$($parts['username'])`n" +
            "POSTGRES_PASSWORD=$($parts['password'])`nPOSTGRES_PORT=$($parts['port'])`n"
        [IO.File]::WriteAllText($envPath, $envText, $utf8)
        $envText = $null; $existing = $null
        Write-Host '.env restored from the existing API connection string (values not printed).'
    }
    elseif (Test-ComposeVolume) {
        throw ('.env is missing but the PostgreSQL volume securitypolicy_postgres_data already exists. A new random password ' +
            'would not match the initialized database. Re-run with -RestoreEnvFromUserSecrets, or restore your .env backup.')
    }
    else {
        $secretBytes = New-Object byte[] 48
        $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try { $random.GetBytes($secretBytes) } finally { $random.Dispose() }
        $localPassword = [Convert]::ToBase64String($secretBytes)
        [Array]::Clear($secretBytes, 0, $secretBytes.Length)
        $envText = "POSTGRES_DB=securitypolicy_db`nPOSTGRES_APP_DB=securitypolicy_db`nPOSTGRES_USER=securitypolicy_user`nPOSTGRES_PASSWORD=$localPassword`nPOSTGRES_PORT=5433`n"
        [IO.File]::WriteAllText($envPath, $envText, $utf8)
        $envText = $null; $localPassword = $null
        Write-Host 'Created .env with a new random database password.'
    }
}

$settings = @{}
Get-Content -LiteralPath $envPath | ForEach-Object {
    if ($_ -match '^([A-Z_]+)=(.*)$') { $settings[$matches[1]] = $matches[2] }
}
foreach ($key in @('POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD', 'POSTGRES_PORT')) {
    if ([string]::IsNullOrWhiteSpace($settings[$key])) { throw "Missing $key in .env" }
}
if ([string]::IsNullOrWhiteSpace($settings['POSTGRES_APP_DB'])) { $settings['POSTGRES_APP_DB'] = $settings['POSTGRES_DB'] }

# Restrict values so the connection string cannot be injected through local configuration.
foreach ($key in @('POSTGRES_DB', 'POSTGRES_APP_DB', 'POSTGRES_USER')) {
    if ($settings[$key] -notmatch '^[a-zA-Z0-9_]+$') { throw "Invalid $key in .env" }
}
if ($settings.POSTGRES_PASSWORD -notmatch '^[a-zA-Z0-9+/=]{32,}$') {
    throw 'Use at least 32 characters from the Base64 alphabet for POSTGRES_PASSWORD.'
}
$localPort = 0
if (-not [int]::TryParse($settings.POSTGRES_PORT, [ref]$localPort) -or $localPort -lt 1024 -or $localPort -gt 65535) {
    throw 'POSTGRES_PORT must be an available unprivileged TCP port.'
}

# Ensure a separate application database exists (create only; never drop or modify existing databases).
if ($settings.POSTGRES_APP_DB -ne $settings.POSTGRES_DB) {
    $running = & docker ps --filter 'name=^securitypolicy-postgres$' --format '{{.Names}}' 2>$null
    if ($running -eq 'securitypolicy-postgres') {
        $exists = & docker exec securitypolicy-postgres psql -U $settings.POSTGRES_USER -d $settings.POSTGRES_DB -Atc "SELECT 1 FROM pg_database WHERE datname = '$($settings.POSTGRES_APP_DB)'"
        if ($exists -ne '1') {
            & docker exec securitypolicy-postgres psql -U $settings.POSTGRES_USER -d $settings.POSTGRES_DB -v ON_ERROR_STOP=1 -c "CREATE DATABASE `"$($settings.POSTGRES_APP_DB)`" TEMPLATE template0 ENCODING 'UTF8'" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not create database $($settings.POSTGRES_APP_DB)." }
            Write-Host "Created application database $($settings.POSTGRES_APP_DB)."
        }
    }
    else {
        Write-Warning "PostgreSQL is not running; start it and re-run so database $($settings.POSTGRES_APP_DB) can be created if needed."
    }
}

$connection = "Host=127.0.0.1;Port=$localPort;Database=$($settings.POSTGRES_APP_DB);Username=$($settings.POSTGRES_USER);Password=$($settings.POSTGRES_PASSWORD);Timeout=5;Command Timeout=10;Include Error Detail=false"
Set-ApiSecrets -Api $api -Values @{ 'ConnectionStrings:Database' = $connection }
$connection = $null
Write-Host "Local .env and API User Secrets configured (application database: $($settings.POSTGRES_APP_DB)). No credentials were printed."
