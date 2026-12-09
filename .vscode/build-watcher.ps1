# Build helper for Claude. Start it yourself and leave the window open; close the window to stop it.
# Claude asks for a build by writing  SE-Vulkan\TestResults\Rebuild-1.211\request.txt  containing
# project names (one per line) or "all". The watcher only builds the fixed list below with
# "dotnet build -c Release" and never runs any other command from the request file.
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)   # T:\Cursor Projects
$dir  = Join-Path (Split-Path -Parent $PSScriptRoot) 'TestResults\Rebuild-1.211'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$request = Join-Path $dir 'request.txt'; $summary = Join-Path $dir 'summary.txt'
$projects = [ordered]@{
  'SE-Vulkan'='SE-Vulkan\ClientPlugin\ClientPlugin.csproj'; 'Anomaly'='Anomaly\ClientPlugin\ClientPlugin.Dx11.csproj'
  'SE-DLSS'='SE-DLSS\ClientPlugin\ClientPlugin.Dx11.csproj'; 'SE-FRS'='SE-FRS\ClientPlugin\ClientPlugin.Dx11.csproj'
  'SE-FG'='SE-FG\ClientPlugin\ClientPlugin.Dx11.csproj'; 'SE-Reflex'='SE-Reflex\ClientPlugin\ClientPlugin.csproj'
  'SE-RT'='SE-RT\ClientPlugin\ClientPlugin.Dx11.csproj'; 'VolumetricClouds'='VolumetricClouds\ClientPlugin\ClientPlugin.csproj'
  'ScreenSpaceShadows'='ScreenSpaceShadows\ClientPlugin\ClientPlugin.csproj'; 'se-aurora'='se-aurora\ClientPlugin\ClientPlugin.csproj'
  'Prism.SSGI'='Prism.SSGI\ClientPlugin\ClientPlugin.Dx11.csproj'; 'HdrRender'='HdrRender\ClientPlugin\ClientPlugin.Dx11.csproj'
  'FinalFrontier'='FinalFrontier\ClientPlugin\ClientPlugin.csproj'; 'Delirium'='Delirium\ClientPlugin\ClientPlugin.csproj' }
Write-Host "SE build watcher running. Waiting for $request (Ctrl+C or close this window to stop)."
while ($true) {
  if (Test-Path $request) {
    $wanted = @(Get-Content $request | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    Remove-Item $request -Force
    if ($wanted -contains 'all') { $wanted = @($projects.Keys) }
    "Started $(Get-Date -Format o)" | Set-Content $summary
    if (Get-Process -Name SpaceEngineers -ErrorAction SilentlyContinue) {
      "SKIPPED: Space Engineers is running (deployment would fail)." | Add-Content $summary
    } else {
      foreach ($name in $wanted) {
        if (-not $projects.Contains($name)) { "$name ignored (not in allowlist)" | Add-Content $summary; continue }
        Write-Host "=== Building $name"
        & dotnet build (Join-Path $root $projects[$name]) -c Release -nologo -v:minimal *> (Join-Path $dir "$name.log")
        "$name exit=$LASTEXITCODE" | Add-Content $summary; Write-Host "    exit=$LASTEXITCODE"
      }
    }
    "Finished $(Get-Date -Format o)" | Add-Content $summary
  }
  Start-Sleep -Seconds 3
}
