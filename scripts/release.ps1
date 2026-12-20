param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "Pembaruan mingguan KasirApiService",
    [switch]$Upload
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "KasirApiService.Host\KasirApiService.Host.csproj"
$outDir = Join-Path $repoRoot "_releases"

Write-Host "==> Update versi ke $Version di KasirApiService.Host.csproj" -ForegroundColor Cyan
$xml = Get-Content $csproj -Raw
$xml = [regex]::Replace($xml, "<Version>.*?</Version>", "<Version>$Version</Version>")
Set-Content $csproj $xml -Encoding UTF8

if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Write-Host "==> Publish KasirApiService.exe (Single-File + Native Libs)" -ForegroundColor Cyan
dotnet publish $csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $outDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exePath = Join-Path $outDir "KasirApiService.exe"
$shaPath = Join-Path $outDir "KasirApiService.sha256"
$hash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash
Set-Content $shaPath "$hash  KasirApiService.exe" -Encoding ASCII

Write-Host "==> Rilis selesai di: $outDir" -ForegroundColor Green
Write-Host "    SHA-256: $hash"

if ($Upload) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        Write-Host "GitHub CLI ('gh') belum terpasang. Upload $exePath dan $shaPath secara manual ke GitHub Release tag v$Version." -ForegroundColor Yellow
        exit 0
    }
    gh release create "v$Version" $exePath $shaPath --title "KasirApiService v$Version" --notes $Notes
}

