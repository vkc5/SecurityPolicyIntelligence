<#
.SYNOPSIS
    Builds the API, Web and migration images and pushes them to GitHub Container Registry with one version tag.
.DESCRIPTION
    Sign in first (a classic personal access token with write:packages, typed at the prompt, never in a file):
        docker login ghcr.io -u <github-user>
    Images contain no secrets: .dockerignore excludes .env*, secrets.json, certificates and keys, and all configuration
    comes from the environment at run time. User Secrets live outside the repository and are never in the build context.
.EXAMPLE
    powershell -File scripts\Publish-Images.ps1                  # tag = <yyyy.MM.dd>-<short commit>
    powershell -File scripts\Publish-Images.ps1 -Tag 1.0.0 -NoPush
#>
param(
    [string]$Registry = 'ghcr.io/vkc5',
    [string]$Tag,
    [switch]$NoPush
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$commit = (& git rev-parse --short HEAD).Trim()
$dirty = & git status --porcelain --untracked-files=no
if ($dirty) { throw 'Tracked files have uncommitted changes: commit them first so the image tag matches the code.' }
if (-not $Tag) { $Tag = '{0}-{1}' -f (Get-Date).ToUniversalTime().ToString('yyyy.MM.dd'), $commit }
if ($Tag -notmatch '^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$') { throw "Invalid tag: $Tag" }
$created = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
$labels = @(
    '--label', 'org.opencontainers.image.source=https://github.com/vkc5/SecurityPolicyIntelligence',
    '--label', "org.opencontainers.image.revision=$commit",
    '--label', "org.opencontainers.image.version=$Tag",
    '--label', "org.opencontainers.image.created=$created"
)
$images = @(
    @{ Name = 'spi-api';     File = 'src/SecurityPolicy.Api/Dockerfile'; Target = 'runtime' },
    @{ Name = 'spi-migrate'; File = 'src/SecurityPolicy.Api/Dockerfile'; Target = 'migrator' },
    @{ Name = 'spi-web';     File = 'src/SecurityPolicy.Web/Dockerfile'; Target = 'runtime' }
)
foreach ($image in $images) {
    $ref = "$Registry/$($image.Name):$Tag"
    Write-Host "Building $ref"
    & docker build --pull --platform linux/amd64 -f $image.File --target $image.Target @labels -t $ref .
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $ref" }
}
if ($NoPush) { Write-Host "Built (not pushed). Tag: $Tag"; return }
foreach ($image in $images) {
    $ref = "$Registry/$($image.Name):$Tag"
    & docker push $ref
    if ($LASTEXITCODE -ne 0) { throw "Push failed: $ref (run docker login ghcr.io first)" }
}
Write-Host "Published tag $Tag. On the server set SPI_TAG=$Tag in .env, then: docker compose pull"
