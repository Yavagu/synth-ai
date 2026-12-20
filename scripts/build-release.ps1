param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')]
    [string] $Version,
    [string] $InnoCompiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root "artifacts\release-$Version"
$work = Join-Path $root ("artifacts\build-" + [guid]::NewGuid().ToString('N'))
$publish = Join-Path $work 'publish'
if (Test-Path $output) { throw "Output directory already exists: $output. Move it before rebuilding." }
if (-not (Test-Path $InnoCompiler)) { throw "Inno Setup compiler not found: $InnoCompiler" }
New-Item -ItemType Directory -Path $output, $publish -Force | Out-Null

& dotnet publish (Join-Path $root 'src\Synth.App\Synth.App.csproj') -c Release -r win-x64 --self-contained true `
    -o $publish "-p:Version=$Version" "-p:BaseOutputPath=$work/bin/"
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
foreach ($file in @('Synth.exe', 'Synth.NativeHost.exe', 'Synth.NativeHost.runtimeconfig.json', 'hostfxr.dll')) {
    if (-not (Test-Path (Join-Path $publish $file))) { throw "Publish is missing $file." }
}
if (-not (Test-Path (Join-Path $publish 'extension\manifest.json'))) { throw 'Publish is missing the browser extension.' }

$zip = Join-Path $output "synth-$Version-portable-x64.zip"
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip -CompressionLevel Optimal

& $InnoCompiler "/DAppVersion=$Version" "/DPublishDir=$publish" "/DOutputDir=$output" (Join-Path $root 'installer\full.iss')
if ($LASTEXITCODE -ne 0) { throw 'Full installer compilation failed.' }
$full = Join-Path $output "synth-$Version-full-installer.exe"
$hash = (Get-FileHash -Algorithm SHA256 $full).Hash.ToLowerInvariant()

& $InnoCompiler "/DAppVersion=$Version" "/DFullHash=$hash" "/DOutputDir=$output" (Join-Path $root 'installer\mini.iss')
if ($LASTEXITCODE -ne 0) { throw 'Mini installer compilation failed.' }
Write-Host "Release files: $output"
Write-Host "Publish all three files to GitHub release v$Version without changing the full installer after building the mini installer."
