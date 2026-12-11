param(
    [Parameter(Mandatory=$true)][string]$Bin64,
    [Parameter(Mandatory=$true)][string]$Pulsar,
    # The PluginHub manifest under test (Plugins/Vulkan.xml on the hub branch).
    [Parameter(Mandatory=$true)][string]$HubManifest,
    [ValidateSet('Legacy','Interim')][string]$Edition = 'Legacy',
    [ValidateRange(30,900)][int]$DurationSeconds = 90,
    # Outside the repository, so no asset lookup can walk up to the repository's Assets folder.
    [string]$RunParent = (Join-Path ([IO.Path]::GetTempPath()) 'SE-Vulkan-HubInstall'),
    [string]$ValidationLayerPath
)
# PluginHub install smoke. Enables Vulkan only through a Pulsar LocalHub source that holds the hub
# manifest, so Pulsar does what a PluginHub install does: fetch the pinned commit from GitHub, compile
# the manifest's SourceDirectories, download each platform Asset by Url, check its Sha256 and extract it
# into the plugin cache's Bin folder. SE_VULKAN_ASSET_DIR stays unset and no Local copy of the plugin or
# of Assets/ exists, so startup succeeds only if the released archive is complete.
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$gameBin = [IO.Path]::GetFullPath($Bin64)
$pulsarSource = [IO.Path]::GetFullPath($Pulsar)
$manifest = [IO.Path]::GetFullPath($HubManifest)
if (Get-Process -Name SpaceEngineers,Legacy,Interim -ErrorAction SilentlyContinue) { throw 'A game/Pulsar process is already running; the hub install smoke was not launched.' }
if (!(Test-Path -LiteralPath (Join-Path $gameBin 'SpaceEngineers.exe'))) { throw 'The game Bin64 path is invalid.' }
if (!(Test-Path -LiteralPath (Join-Path $pulsarSource ($Edition + '.exe')))) { throw 'The Pulsar path is invalid for this edition.' }
[xml]$hubXml = Get-Content -LiteralPath $manifest
$pluginId = $hubXml.PluginData.Id
if ($pluginId -ne 'AE72EBB8-F4A8-4ADB-A400-19CC46FDAB79' -or !$hubXml.PluginData.Commit) { throw 'The hub manifest is not a pinned SE-Vulkan entry.' }
if ($env:SE_VULKAN_ASSET_DIR) { throw 'Unset SE_VULKAN_ASSET_DIR; it would bypass the downloaded assets.' }
$runtimeTarget = if ($Edition -eq 'Interim') { 'net10.0' } else { 'net48' }
& dotnet build (Join-Path $PSScriptRoot 'WindowsStartupHarness.csproj') -c Release -f $runtimeTarget -p:RunPostBuildEvent=Never
if ($LASTEXITCODE -ne 0) { throw 'Test harness build failed.' }

$runRoot = Join-Path ([IO.Path]::GetFullPath($RunParent)) ([Guid]::NewGuid().ToString('N'))
if ($runRoot.StartsWith($repository, [StringComparison]::OrdinalIgnoreCase)) { throw 'The run folder must be outside the repository.' }
$portable = Join-Path $runRoot 'Pulsar'
$editionDirectory = Join-Path $portable $Edition
$gameData = Join-Path $runRoot 'GameData'
$reports = Join-Path $runRoot 'Reports'
$hubFolder = Join-Path $runRoot 'Hub'
New-Item -ItemType Directory -Force -Path $portable,$editionDirectory,$gameData,$reports,$hubFolder,(Join-Path $editionDirectory 'Profiles'),(Join-Path $editionDirectory 'Sources'),(Join-Path $gameData 'Storage') | Out-Null
$gameData | Set-Content -LiteralPath (Join-Path $gameData '.se-vulkan-startup') -Encoding utf8
Copy-Item -LiteralPath $manifest -Destination (Join-Path $hubFolder 'Vulkan.xml')
$launcherFiles = if ($Edition -eq 'Interim') { @('Interim.exe','Interim.dll','Interim.deps.json','Interim.runtimeconfig.json') } else { @('Legacy.exe','Legacy.exe.config') }
foreach ($launcherFile in $launcherFiles) { Copy-Item -LiteralPath (Join-Path $pulsarSource $launcherFile) -Destination $portable }
foreach ($library in @($Edition,'Compiler','Interface')) {
    $destination = Join-Path $portable ('Libraries/' + $library)
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item -Path (Join-Path $pulsarSource ('Libraries/' + $library + '/*')) -Destination $destination -Recurse
}
$harnessLocal = Join-Path $editionDirectory 'Local/WindowsStartupHarness'
New-Item -ItemType Directory -Force -Path $harnessLocal | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot ('bin/Release/' + $runtimeTarget + '/WindowsStartupHarness.dll')) -Destination (Join-Path $harnessLocal 'plugin.dll')
$extraLocal = ''
if ($Edition -eq 'Interim') {
    # Same installed dotnet-compat core handling as Run-Isolated.ps1.
    $candidates = @(Get-ChildItem -LiteralPath (Join-Path $pulsarSource 'Interim/GitHub') -Directory -Filter 'DotNetCompat-*' | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Bin/plugin.dll') })
    if ($candidates.Count -ne 1) { throw 'A unique installed Interim dotnet-compat core cache is required.' }
    $coreCache = $candidates[0].FullName
    $coreLocal = Join-Path $editionDirectory 'Local/dotnet-compat'
    New-Item -ItemType Directory -Force -Path $coreLocal | Out-Null
    Copy-Item -Path (Join-Path $coreCache '*') -Destination $coreLocal -Recurse
    Copy-Item -LiteralPath (Join-Path $coreCache 'Bin/plugin.dll') -Destination (Join-Path $coreLocal 'plugin.dll')
    Copy-Item -Path (Join-Path $coreCache 'Bin/*') -Destination (Join-Path $portable 'Libraries/Interim') -Force
@'
<?xml version="1.0" encoding="utf-8"?>
<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin"><Id>dotnet-compat</Id><RepoId>CometWorks/dotnet-compat</RepoId><FriendlyName>DotNet compatibility core</FriendlyName><Runtimes>CoreCLR</Runtimes><Platforms>Windows</Platforms></PluginData>
'@ | Set-Content -LiteralPath (Join-Path $coreLocal 'plugin.xml') -Encoding utf8
}
$profile = Join-Path $editionDirectory 'Profiles/VulkanHub.xml'
@"
<?xml version="1.0" encoding="utf-8"?>
<Profile><Name>Vulkan hub install smoke</Name><GitHub><GitHubPluginConfig><Id>$pluginId</Id></GitHubPluginConfig></GitHub><DevFolder /><Local><string>WindowsStartupHarness.dll</string></Local><Mods /></Profile>
"@ | Set-Content -LiteralPath $profile -Encoding utf8
@"
<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig><ShowWarning>false</ShowWarning><LocalHubSources><LocalHub><Name>Hub install smoke</Name><Folder>$hubFolder</Folder><Enabled>true</Enabled></LocalHub></LocalHubSources><RemoteHubSources /><RemotePluginSources /><LocalPluginSources /><ModSources /></SourcesConfig>
"@ | Set-Content -LiteralPath (Join-Path $editionDirectory 'Sources/sources.xml') -Encoding utf8
Copy-Item -LiteralPath (Join-Path $pulsarSource ($Edition + '/config.xml')) -Destination (Join-Path $editionDirectory 'config.xml')
@'
<?xml version="1.0" encoding="utf-8"?>
<VulkanConfig><RequestedBackend>Vulkan</RequestedBackend><EnableValidation>true</EnableValidation><RecoveryRequired>false</RecoveryRequired><RetryGeneration>0</RetryGeneration><LastFailure /></VulkanConfig>
'@ | Set-Content -LiteralPath (Join-Path $gameData 'Storage/Vulkan.cfg') -Encoding utf8
if (!$ValidationLayerPath) { $ValidationLayerPath = Join-Path $repository 'Native/build/validation/Bin' }
$layerDirectory = [IO.Path]::GetFullPath($ValidationLayerPath)
if (!(Test-Path -LiteralPath (Join-Path $layerDirectory 'VkLayer_khronos_validation.json'))) { throw "The private validation layer is unavailable: $layerDirectory" }
$environmentChanges = @{
    SE_VULKAN_STARTUP_REPORT_DIR=$reports
    SE_VULKAN_STARTUP_USER_DATA=$gameData
    SE_VULKAN_STARTUP_DURATION_SECONDS=$DurationSeconds.ToString()
    SE_VULKAN_STARTUP_MEDIA='0'; SE_VULKAN_STARTUP_MEDIA_SKIP='0'; SE_VULKAN_STARTUP_DISPLAY_TRANSACTIONS='0'
    SE_VULKAN_STARTUP_RESOLUTION_TIMEOUT='0'; SE_VULKAN_STARTUP_RESOLUTION_FILL='0'; SE_VULKAN_STARTUP_COMMIT_RESTART='0'
    VK_LAYER_PATH=$layerDirectory
    VK_LAYER_ENABLES='VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT'
}
$previous = @{}
$launchExe = Join-Path $portable ($Edition + '.exe')
foreach ($key in $environmentChanges.Keys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process'); [Environment]::SetEnvironmentVariable($key, $environmentChanges[$key], 'Process') }
try {
    $arguments = '-bin64 "{0}" -profile "{1}" -appdata "{2}" -noUpdate -noSplash -noDiscord -noStats -noPrompt -stableLogs' -f $gameBin,$profile,$gameData
    $launched = Start-Process -FilePath $launchExe -ArgumentList $arguments -WorkingDirectory $portable -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $runRoot 'stdout.txt') -RedirectStandardError (Join-Path $runRoot 'stderr.txt')
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
}
Write-Output "HUB_RUN_ROOT=$runRoot"
Write-Output "HUB_PROCESS_ID=$($launched.Id)"
# The first launch also downloads the source and the asset archive and compiles the plugin.
$deadline = [DateTime]::UtcNow.AddSeconds($DurationSeconds + 420)
while (!$launched.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2; $launched.Refresh() }
if (!$launched.HasExited) {
    $launched.Kill()
    $launched.WaitForExit(10000) | Out-Null
    'Timed out before controlled shutdown.' | Set-Content -LiteralPath (Join-Path $runRoot 'timeout.txt')
}
$exitCode = $launched.ExitCode
Write-Output "HUB_EXIT_CODE=$exitCode"

# Where Pulsar put the plugin: <edition>/GitHub/<cache>/Bin/plugin.dll, with the archive extracted beside it.
$caches = @(Get-ChildItem -LiteralPath (Join-Path $editionDirectory 'GitHub') -Directory -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Bin/plugin.dll') })
$bin = if ($caches.Count -eq 1) { Join-Path $caches[0].FullName 'Bin' } else { $null }
$native = if ($bin) { Join-Path $bin 'Native/win-x64/se_vulkan_native.dll' } else { $null }
$summary = [ordered]@{
    RunRoot=$runRoot; Edition=$Edition; ExitCode=$exitCode; Commit=$hubXml.PluginData.Commit
    PluginCacheBin=$bin
    PluginSha256=$(if ($bin) { (Get-FileHash -LiteralPath (Join-Path $bin 'plugin.dll') -Algorithm SHA256).Hash } else { $null })
    NativeSha256=$(if ($native -and (Test-Path -LiteralPath $native)) { (Get-FileHash -LiteralPath $native -Algorithm SHA256).Hash } else { $null })
    ExtractedFiles=$(if ($bin) { @(Get-ChildItem -LiteralPath $bin -Recurse -File).Count } else { 0 })
}
$summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'hub-install.json') -Encoding utf8
$summary | Format-List | Out-String | Write-Output
Get-ChildItem -LiteralPath $reports | Select-Object Name,Length
$status = Join-Path $reports 'status-latest.txt'
if (Test-Path -LiteralPath $status) { Get-Content -LiteralPath $status -TotalCount 25 }
if (!$bin) { throw "Pulsar did not build a single GitHub plugin cache. Evidence: $runRoot" }
if (!$summary.NativeSha256) { throw "The asset archive was not extracted beside plugin.dll. Evidence: $runRoot" }
if ($exitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $reports 'menu-native.png')) -or !(Test-Path -LiteralPath (Join-Path $reports 'display-cancel-passed.txt'))) { throw "Hub install did not produce successful native/menu and Display cancellation evidence. Evidence: $runRoot" }
foreach ($ready in '^Vanilla shader conversion: Ready ','^Vanilla Standard GBuffer: Ready ','^Vanilla shader pass integration: (Ready|Active) ') {
    if (!(Select-String -LiteralPath $status -Pattern $ready -Quiet)) { throw "Status lacks '$ready'. Evidence: $runRoot" }
}
Write-Output 'HUB_INSTALL_PASSED'
