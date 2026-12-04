<#
.SYNOPSIS
    Prepares the local AI runtime for Phase 4: starts the Ollama container (GPU when available), pulls the configured
    embedding and generation models, and verifies that PostgreSQL offers the pgvector extension. Needs no API keys and
    sends no document content anywhere.

.DESCRIPTION
    - Uses docker-compose.yml (service "ollama", profile "ai") and, when an NVIDIA GPU is usable from Docker,
      docker-compose.gpu.yml. Use -CpuOnly to skip the GPU check (generation is then much slower).
    - Pulls the models named in src/SecurityPolicy.Api/appsettings.json (Ai:Embedding:Model, Ai:Generation:Model) unless
      -EmbeddingModel / -GenerationModel are given. Pulling downloads public model weights from the Ollama registry once.
    - Never starts, stops or recreates the PostgreSQL container and never touches database data.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-LocalAi.ps1

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-LocalAi.ps1 -CpuOnly
#>
[CmdletBinding()]
param(
    [switch]$CpuOnly,
    [string]$EmbeddingModel,
    [string]$GenerationModel,
    [string]$OllamaUrl = 'http://127.0.0.1:11434'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\DevelopmentSecrets.ps1')
$root = Get-RepositoryRoot
Set-Location -LiteralPath $root

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker is not installed or not on PATH.' }
& docker info *> $null
if ($LASTEXITCODE -ne 0) { throw 'The Docker engine is not running. Start Docker Desktop first.' }

$settings = Get-Content -LiteralPath (Join-Path $root 'src\SecurityPolicy.Api\appsettings.json') -Raw | ConvertFrom-Json
if (-not $EmbeddingModel) { $EmbeddingModel = $settings.Ai.Embedding.Model }
if (-not $GenerationModel) { $GenerationModel = $settings.Ai.Generation.Model }
foreach ($model in @($EmbeddingModel, $GenerationModel)) {
    if ($model -notmatch '^[A-Za-z0-9._:/-]{1,80}$') { throw "Invalid model name: $model" }
    if ($model -match '(:|-)cloud$') { throw "Cloud-hosted models are not allowed: $model" }
}

$composeFiles = @('-f', 'docker-compose.yml')
$gpu = $false
if (-not $CpuOnly) {
    & docker run --rm --gpus all nvidia/cuda:12.8.0-base-ubuntu24.04 nvidia-smi --query-gpu=name,memory.total --format=csv,noheader *> $null
    if ($LASTEXITCODE -eq 0) {
        $gpu = $true
        $composeFiles += @('-f', 'docker-compose.gpu.yml')
        $name = & docker run --rm --gpus all nvidia/cuda:12.8.0-base-ubuntu24.04 nvidia-smi --query-gpu=name,memory.total --format=csv,noheader
        Write-Host "NVIDIA GPU available to Docker: $name"
    }
    else {
        Write-Warning 'No NVIDIA GPU is usable from Docker; Ollama will run on the CPU. Re-run with -CpuOnly to skip this check.'
    }
}

Write-Host 'Starting the Ollama container (PostgreSQL is not touched)...'
& docker compose @composeFiles --profile ai up -d --no-deps ollama
if ($LASTEXITCODE -ne 0) { throw 'docker compose could not start the ollama service.' }

$deadline = (Get-Date).AddSeconds(60)
do {
    Start-Sleep -Seconds 1
    try { $version = Invoke-RestMethod -Uri "$OllamaUrl/api/version" -TimeoutSec 3 } catch { $version = $null }
} while (-not $version -and (Get-Date) -lt $deadline)
if (-not $version) { throw "Ollama did not answer at $OllamaUrl." }
Write-Host "Ollama $($version.version) is running."

foreach ($model in @($EmbeddingModel, $GenerationModel) | Select-Object -Unique) {
    Write-Host "Pulling $model (first time only; this can take several minutes)..."
    & docker exec securitypolicy-ollama ollama pull $model
    if ($LASTEXITCODE -ne 0) { throw "Pulling $model failed." }
}

$tags = (Invoke-RestMethod -Uri "$OllamaUrl/api/tags" -TimeoutSec 10).models.name
foreach ($model in @($EmbeddingModel, $GenerationModel)) {
    $wanted = if ($model.Contains(':')) { $model } else { "${model}:latest" }
    if ($tags -notcontains $wanted) { throw "Model $model is not installed after pulling." }
}

# Smoke test with fictional text only.
$probe = Invoke-RestMethod -Uri "$OllamaUrl/api/embed" -Method Post -ContentType 'application/json' -TimeoutSec 120 `
    -Body (@{ model = $EmbeddingModel; input = @('Fictional test sentence.'); truncate = $false } | ConvertTo-Json)
Write-Host "Embedding model answered with $($probe.embeddings[0].Count) dimensions (configured: $($settings.Ai.Embedding.Dimensions))."

$dbUser = (& docker exec securitypolicy-postgres printenv POSTGRES_USER 2>$null | Out-String).Trim()
$pgvector = if ($dbUser) {
    (& docker exec securitypolicy-postgres psql -U $dbUser -d postgres -Atc "select default_version from pg_available_extensions where name = 'vector'" 2>$null | Out-String).Trim()
}
if ($pgvector) { Write-Host "PostgreSQL offers pgvector $pgvector." }
else { Write-Warning 'pgvector is not available in securitypolicy-postgres. See docs/development/ai-configuration.md (switching the image).' }

Write-Host ''
Write-Host 'Local AI runtime is ready. Next steps:'
Write-Host '  1. Apply the Phase 4 migration (after a backup): see docs/development/phase-4-handover.md.'
Write-Host '  2. Ai:Enabled is true in Development (appsettings.Development.json). Start the API and the Web site.'
Write-Host '  3. Administration > AI and indexing > "Index missing" to index documents processed before Phase 4.'
if (-not $gpu) { Write-Host '  (CPU mode: expect answers to take much longer.)' }
