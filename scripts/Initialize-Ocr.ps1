<#
.SYNOPSIS
    Prepares local OCR (Phase 4): downloads the Tesseract language data for English and Arabic (tessdata_best, release
    4.1.0, Apache-2.0) into %LOCALAPPDATA%\SecurityPolicyIntelligence\tessdata, verifies each file's SHA-256, builds the
    OCR worker and runs a self-test on a generated page. Sends no document content anywhere.

.DESCRIPTION
    - The OCR engine itself (Tesseract 5 and PDFium) is part of the build: NuGet packages TesseractOCR (bundled Windows
      x64 native libraries) and PDFtoImage. On Linux install libtesseract5 and libleptonica (e.g. apt install
      libtesseract5) because the package bundles Windows libraries only.
    - Only the language data is downloaded (about 28 MB), once, from github.com/tesseract-ocr/tessdata_best. A file whose
      checksum does not match is deleted and the script fails.
    - Never touches the database, documents or configuration.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Ocr.ps1
#>
[CmdletBinding()]
param(
    [string]$TessdataPath = (Join-Path $env:LOCALAPPDATA 'SecurityPolicyIntelligence\tessdata')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root

$files = @(
    @{ Name = 'eng.traineddata'; Sha256 = '8280aed0782fe27257a68ea10fe7ef324ca0f8d85bd2fd145d1c2b560bcb66ba' },
    @{ Name = 'ara.traineddata'; Sha256 = 'ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896' }
)
New-Item -ItemType Directory -Force -Path $TessdataPath | Out-Null
foreach ($file in $files) {
    $target = Join-Path $TessdataPath $file.Name
    if (Test-Path -LiteralPath $target) {
        $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -eq $file.Sha256) { Write-Host "OK      $($file.Name) (already present, checksum verified)"; continue }
        Write-Host "Replace $($file.Name) (checksum mismatch)"
        Remove-Item -LiteralPath $target -Force
    }
    $url = "https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/$($file.Name)"
    Write-Host "Download $($file.Name) from tessdata_best 4.1.0 ..."
    $temporary = "$target.download"
    Invoke-WebRequest -Uri $url -OutFile $temporary -UseBasicParsing
    $actual = (Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $file.Sha256) {
        Remove-Item -LiteralPath $temporary -Force
        throw "Checksum mismatch for $($file.Name): expected $($file.Sha256), got $actual."
    }
    Move-Item -LiteralPath $temporary -Destination $target -Force
    Write-Host "OK      $($file.Name) (checksum verified)"
}

Write-Host 'Building the OCR worker ...'
& dotnet build (Join-Path $root 'src\SecurityPolicy.OcrWorker\SecurityPolicy.OcrWorker.csproj') -v q --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'The OCR worker did not build.' }

Write-Host 'Self-test: OCR of a generated page with the real engine (integration test RealOcrTests, needs Docker) ...'
$env:SPI_REQUIRE_OCR = 'true'
& dotnet test (Join-Path $root 'tests\SecurityPolicy.IntegrationTests') --filter 'FullyQualifiedName~RealOcrTests' --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'The OCR self-test failed.' }
Write-Host "Local OCR is ready. Language data: $TessdataPath"
Write-Host 'OCR is enabled in Development (appsettings.Development.json: DocumentProcessing:Ocr:Enabled = true).'
