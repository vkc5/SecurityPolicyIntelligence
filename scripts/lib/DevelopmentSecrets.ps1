# Shared helpers for the development scripts. Dot-source from a script in scripts/.
# Compatible with Windows PowerShell 5.1 and PowerShell 7+. Never prints secret values.

Set-StrictMode -Version 2.0

$script:ExpectedUserSecretsId = 'securitypolicy-api-development'

$script:LibraryDirectory = $PSScriptRoot

function Get-RepositoryRoot {
    # This file lives in <repo>\scripts\lib, independent of the caller's current directory.
    $root = Split-Path -Parent (Split-Path -Parent $script:LibraryDirectory)
    if (-not (Test-Path -LiteralPath (Join-Path $root 'SecurityPolicyIntelligence.sln'))) {
        throw "Could not locate SecurityPolicyIntelligence.sln above $PSScriptRoot."
    }
    return (Resolve-Path -LiteralPath $root).Path
}

function Get-ApiProject {
    param([Parameter(Mandatory)][string]$RepositoryRoot)
    $project = Join-Path $RepositoryRoot 'src\SecurityPolicy.Api\SecurityPolicy.Api.csproj'
    if (-not (Test-Path -LiteralPath $project)) { throw "API project not found at $project." }
    [xml]$xml = Get-Content -LiteralPath $project -Raw
    $id = @($xml.Project.PropertyGroup | ForEach-Object { $_.UserSecretsId } | Where-Object { $_ }) | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($id)) { throw 'The API project has no UserSecretsId.' }
    if ($id -ne $script:ExpectedUserSecretsId) {
        throw "Unexpected UserSecretsId '$id' (expected '$script:ExpectedUserSecretsId'). Refusing to write secrets to an unknown store."
    }
    $secretsPath = Join-Path $env:APPDATA "Microsoft\UserSecrets\$id\secrets.json"
    return [pscustomobject]@{ Path = $project; Directory = Split-Path -Parent $project; UserSecretsId = $id; SecretsPath = $secretsPath }
}

function Invoke-DotNet {
    # Runs dotnet with optional raw UTF-8 (no BOM) standard input. Output is returned, not printed.
    param([Parameter(Mandatory)][string[]]$Arguments, [string]$StandardInput, [string]$WorkingDirectory = (Get-Location).Path,
          [hashtable]$Environment = @{})
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'dotnet'
    $psi.Arguments = ($Arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($key in $Environment.Keys) { $psi.EnvironmentVariables[$key] = [string]$Environment[$key] }

    # On .NET Framework (Windows PowerShell 5.1) Process.Start wraps stdin in a StreamWriter that uses
    # [Console]::InputEncoding and immediately emits its BOM. When the console encoding is "UTF-8 with BOM",
    # the child receives 0xEF 0xBB 0xBF before our data. Use BOM-less UTF-8 for the duration of the start.
    $previousInputEncoding = $null
    try { $previousInputEncoding = [Console]::InputEncoding; [Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
    try { $process = [System.Diagnostics.Process]::Start($psi) }
    finally { if ($previousInputEncoding) { try { [Console]::InputEncoding = $previousInputEncoding } catch { } } }
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($PSBoundParameters.ContainsKey('StandardInput')) {
            # Raw UTF-8 bytes; the receiving commands also ignore a leading BOM if one slips through.
            $bytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($StandardInput)
            $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
            $process.StandardInput.BaseStream.Flush()
            [Array]::Clear($bytes, 0, $bytes.Length)
        }
        $process.StandardInput.Close()
        $process.WaitForExit()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $stdout.Result; Error = $stderr.Result }
    }
    finally { $process.Dispose() }
}

function Get-ApiSecretKeys {
    param([Parameter(Mandatory)]$Api)
    if (-not (Test-Path -LiteralPath $Api.SecretsPath)) { return @() }
    $json = Get-Content -LiteralPath $Api.SecretsPath -Raw
    if ([string]::IsNullOrWhiteSpace($json)) { return @() }
    return @(($json | ConvertFrom-Json).PSObject.Properties.Name)
}

function Set-ApiSecrets {
    # Merges keys into the API User Secrets file (%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json, the file that
    # 'dotnet user-secrets' maintains). Values never appear on a command line or console. The file is written as
    # BOM-less UTF-8 via a temporary file and atomic replace; other keys are preserved unchanged.
    param([Parameter(Mandatory)]$Api, [Parameter(Mandatory)][hashtable]$Values)
    $directory = Split-Path -Parent $Api.SecretsPath
    if (-not (Test-Path -LiteralPath $directory)) { New-Item -ItemType Directory -Path $directory | Out-Null }
    $merged = [ordered]@{}
    if (Test-Path -LiteralPath $Api.SecretsPath) {
        $existing = Get-Content -LiteralPath $Api.SecretsPath -Raw
        if (-not [string]::IsNullOrWhiteSpace($existing)) {
            ($existing | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $merged[$_.Name] = $_.Value }
        }
        $existing = $null
    }
    foreach ($key in $Values.Keys) { $merged[$key] = [string]$Values[$key] }
    $temporary = "$($Api.SecretsPath).$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temporary, ([pscustomobject]$merged | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $Api.SecretsPath) { [IO.File]::Replace($temporary, $Api.SecretsPath, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $Api.SecretsPath) }
    }
    finally {
        $merged = $null
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }

    # The official tool must still be able to parse the store.
    $list = Invoke-DotNet -Arguments @('user-secrets', 'list', '--project', $Api.Path) -WorkingDirectory $Api.Directory
    $list = $list.ExitCode
    if ($list -ne 0) { throw 'dotnet user-secrets could not read the updated store. Secret values were not printed.' }
    $present = Get-ApiSecretKeys -Api $Api
    foreach ($key in $Values.Keys) {
        if ($present -notcontains $key) { throw "Verification failed: '$key' was not found in the API User Secrets store." }
    }
}

function Remove-ApiSecret {
    # Removes exactly one key, only if present. Unrelated secrets are never touched.
    param([Parameter(Mandatory)]$Api, [Parameter(Mandatory)][string]$Key)
    if ((Get-ApiSecretKeys -Api $Api) -notcontains $Key) { return $false }
    $result = Invoke-DotNet -Arguments @('user-secrets', 'remove', $Key, '--project', $Api.Path) -WorkingDirectory $Api.Directory
    if ($result.ExitCode -ne 0) { throw "Could not remove '$Key' from API User Secrets." }
    return $true
}

function ConvertTo-PlainText {
    param([Parameter(Mandatory)][System.Security.SecureString]$Secure)
    $pointer = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { return [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Test-EmailAddress {
    param([string]$Value)
    return ($Value -match '^[^@\s]+@[^@\s]+\.[^@\s]+$') -and $Value.Length -le 256
}

function Get-ApiAssembly {
    param([Parameter(Mandatory)]$Api, [switch]$SkipBuild)
    if (-not $SkipBuild) {
        Write-Host 'Building the API (Debug)...'
        $build = Invoke-DotNet -Arguments @('build', $Api.Path, '-c', 'Debug', '--nologo', '-v', 'q') -WorkingDirectory $Api.Directory
        if ($build.ExitCode -ne 0) {
            Write-Host $build.Output
            throw 'The API build failed. If the API is running (e.g. in Visual Studio), stop it or re-run with -SkipBuild.'
        }
    }
    $dll = Join-Path $Api.Directory 'bin\Debug\net9.0\SecurityPolicy.Api.dll'
    if (-not (Test-Path -LiteralPath $dll)) { throw "Built API not found at $dll. Build the solution first." }
    return $dll
}
