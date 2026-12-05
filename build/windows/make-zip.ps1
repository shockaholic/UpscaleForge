# Builds the portable Windows x64 UpscaleForge folder and zips it for a GitHub release.
#   powershell -ExecutionPolicy Bypass -File build\windows\make-zip.ps1 <version> <output-dir>
# The zip holds one folder, UpscaleForge, with UpscaleForge.exe (self-contained: no .NET install needed).
# Tools, Models, Settings, Logs and Temp are created next to UpscaleForge.exe on first start (portable, like Vidz);
# if that folder is not writable (Program Files), %LOCALAPPDATA%\UpscaleForge is used instead.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
New-Item -ItemType Directory -Force $OutDir | Out-Null
$out = Resolve-Path $OutDir
$app = Join-Path $out 'UpscaleForge'
if (Test-Path $app) { Remove-Item -Recurse -Force $app }

dotnet publish (Join-Path $root 'src\UpscaleForge.App') -c Release -r win-x64 --self-contained true `
    -p:Version=$Version -p:UseAppHost=true -o $app
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
Get-ChildItem $app -Filter *.pdb | Remove-Item -Force

@"
UpscaleForge $Version for Windows x64

Run UpscaleForge.exe. On first start the Tools tab opens: click "Install / update all" to download FFmpeg,
the ncnn engines and the private Python with PyTorch (the CUDA build when an NVIDIA GPU is present).

Everything the app downloads (Tools, Models, Settings, Logs, Temp) is stored in this folder, so keep it somewhere
with room for the models (several GB; the diffusion models need 10-40 GB more). To move or remove UpscaleForge,
move or delete this folder.

Windows SmartScreen may warn on first start because the exe is not code-signed: click "More info", "Run anyway".
"@ | Set-Content -Encoding utf8 (Join-Path $app 'README.txt')

$zip = Join-Path $out "UpscaleForge-$Version-windows-x64.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path $app -DestinationPath $zip -CompressionLevel Optimal
Write-Host "Built $zip"
