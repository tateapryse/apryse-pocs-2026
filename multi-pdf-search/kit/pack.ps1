<#
.SYNOPSIS
  Builds the "Apryse PDF Search Evaluation Kit" zip to hand to a prospect.

.EXAMPLE
  .\kit\pack.ps1 -SdkDir C:\apryse_server\PDFNetDotNet4 -LicenseKey (Get-Content .\prospect-trial-key.txt)

.NOTES
  - The kit contains the Apryse SDK binary (PDFNet.dll) and, optionally, the OCR module. Distribute it only
    under your evaluation terms with the prospect - never publish it.
  - Use a prospect TRIAL / EVALUATION key for -LicenseKey, never an internal or OEM key. Without -LicenseKey
    the tool asks for a key on first run (the prospect can get a free trial key at https://dev.apryse.com).
#>
param(
    [Parameter(Mandatory = $true)][string]$SdkDir,
    [string]$LicenseKey,
    [switch]$NoOcr,
    [string[]]$OcrLanguages = @('eng'),
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Resolve-Path (Join-Path $here '..')
if (-not $OutDir) { $OutDir = Join-Path $proj 'dist' }
$name = 'Apryse-PDF-Search-Eval'
$stage = Join-Path $OutDir $name

Write-Host "Building..."
dotnet build "$proj\MultiPdfSearchPOC.csproj" -c Release "-p:ApryseSdkDir=$SdkDir" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
$bin = Join-Path $proj 'bin\Release\net48'

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# app (renamed to a friendlier exe name; the .config must match the exe name)
Copy-Item "$bin\MultiPdfSearchPOC.exe" "$stage\ApryseSearchEval.exe"
Copy-Item "$bin\MultiPdfSearchPOC.exe.config" "$stage\ApryseSearchEval.exe.config"
Copy-Item "$bin\PDFNet.dll" $stage

# OCR module + language data (same layout as the SDK's Lib\Windows)
if (-not $NoOcr) {
    $ocrSrc = Join-Path $SdkDir 'Lib\Windows'
    New-Item -ItemType Directory -Force "$stage\ocr\tessdata" | Out-Null
    Copy-Item "$ocrSrc\OCRModule.exe" "$stage\ocr\"
    foreach ($l in ($OcrLanguages + 'osd' | Select-Object -Unique)) {
        $f = Join-Path $ocrSrc "tessdata\$l.traineddata"
        if (Test-Path $f) { Copy-Item $f "$stage\ocr\tessdata\" } else { Write-Warning "OCR language not found: $l" }
    }
}

if ($LicenseKey) { Set-Content -Path "$stage\license-key.txt" -Value $LicenseKey.Trim() -Encoding ascii -NoNewline }

Copy-Item (Join-Path $here 'START-HERE.txt') $stage
Copy-Item (Join-Path $here 'Demo.bat') $stage
Set-Content -Path "$stage\Run-Evaluation.bat" -Encoding ascii -Value "@echo off`r`n""%~dp0ApryseSearchEval.exe"" %*`r`n"

$zip = Join-Path $OutDir "$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$stage\*" -DestinationPath $zip -CompressionLevel Optimal
$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "Kit: $zip ($mb MB)$(if ($LicenseKey) { ' - includes license-key.txt' } else { ' - no key included (tool will prompt)' })"
