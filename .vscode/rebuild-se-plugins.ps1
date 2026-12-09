# Rebuilds every SE1 plugin project against the installed game (Release, deploys to Pulsar as each csproj does).
# Logs: SE-Vulkan/TestResults/Rebuild-1.211/<project>.log and summary.txt
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)   # T:\Cursor Projects
$out = Join-Path (Split-Path -Parent $PSScriptRoot) 'TestResults\Rebuild-1.211'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$summary = Join-Path $out 'summary.txt'
"Started $(Get-Date -Format o)" | Set-Content $summary
(& dotnet --info 2>&1 | Select-Object -First 15) | Out-String | Add-Content $summary
$projects = @(
  'SE-Vulkan\ClientPlugin\ClientPlugin.csproj',
  'Anomaly\ClientPlugin\ClientPlugin.Dx11.csproj',
  'SE-DLSS\ClientPlugin\ClientPlugin.Dx11.csproj',
  'SE-FRS\ClientPlugin\ClientPlugin.Dx11.csproj',
  'SE-FG\ClientPlugin\ClientPlugin.Dx11.csproj',
  'SE-Reflex\ClientPlugin\ClientPlugin.csproj',
  'SE-RT\ClientPlugin\ClientPlugin.Dx11.csproj',
  'VolumetricClouds\ClientPlugin\ClientPlugin.csproj',
  'ScreenSpaceShadows\ClientPlugin\ClientPlugin.csproj',
  'se-aurora\ClientPlugin\ClientPlugin.csproj',
  'Prism.SSGI\ClientPlugin\ClientPlugin.Dx11.csproj',
  'HdrRender\ClientPlugin\ClientPlugin.Dx11.csproj',
  'FinalFrontier\ClientPlugin\ClientPlugin.csproj',
  'Delirium\ClientPlugin\ClientPlugin.csproj')
foreach ($p in $projects) {
  $name = $p.Split('\')[0]
  $log = Join-Path $out "$name.log"
  Write-Host "=== Building $name"
  & dotnet build (Join-Path $root $p) -c Release -nologo -v:minimal *> $log
  $code = $LASTEXITCODE
  "$name exit=$code" | Add-Content $summary
  Write-Host "    exit=$code"
}
"Finished $(Get-Date -Format o)" | Add-Content $summary
