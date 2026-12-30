param(
    [Parameter(Mandatory=$true)][string]$Bin64,
    [Parameter(Mandatory=$true)][string]$Pulsar,
    [ValidateSet('Vulkan','Dx11')][string]$Backend = 'Vulkan',
    [ValidateRange(120,1800)][int]$DurationSeconds = 240,
    [switch]$ObserveD3D11,
    [switch]$Asteroids,
    [switch]$Planets,
    [switch]$Transparency,
    [switch]$GlassOverlap,
    [switch]$MeshDecals,
    [switch]$MeshDecalOverlap,
    [switch]$MeshDecalCutout,
    [switch]$MeshRaster,
    [switch]$MeshOldOrder,
    [switch]$MeshHdr16,
    [switch]$MeshImmediateProbes,
    [switch]$MeshInstanceColor,
    [switch]$MeshInstanceMaterialColor,
    [switch]$MeshInstanceFade,
    [switch]$Postprocessing,
    [switch]$AnomalyParity,
    [switch]$SeRt,
    [switch]$SeRtMotion,
    [string]$SeRtWorld,
    [switch]$PlanetShadow, # either backend, SeRt optional, in the game's own Star System world or SeRtWorld: Final Frontier's planet shadow off and on at a night peak, orbit and noon
    [switch]$Nebula, # like PlanetShadow, same world and either backend: Final Frontier's nebulae off and on, from outside, inside, behind a planet and from its ground
    [switch]$SeRtProfile, # with SeRtWorld: CPU profile of the launch thread; can freeze the game
    [switch]$SeRtInside, # with SeRtWorld: look from the saved player position, in four directions
    [switch]$SeRtSurfaces, # with SeRtSweep: instead of moving, name the material behind every native pixel and every glowing one
    [switch]$SeRtSun, # with SeRtWorld: the sun on the largest station and on planet ground, then a fast flight
    [switch]$SeRtFlight, # with SeRtWorld, either backend: every frame's time while flying past the largest station and over ground, SE-RT off and on
    [string]$SeRtFlightSettings, # with SeRtFlight: SE-RT settings for it, 'Name=value,...'
    [switch]$SeRtSweep, # with SeRtWorld and SeRtDebugViews: the first view only, then coverage and picture while the camera strafes and turns
    [switch]$SeRtDebugViews, # with SeRtWorld: also capture the shadow debug views
    [switch]$SeRtDenoisers, # with SeRtWorld: every denoiser on the same views, images and GPU time
    [string]$SeRtMoving, # with SeRtWorld: comma list of denoisers, each photographed at one pose at rest and while strafing and turning through it
    [string]$SeRtDenoiserList, # with SeRtDenoisers: comma list instead of the three; Reference is the unfiltered long average
    [string[]]$SeRtWith, # with SeRtWorld: other plugins to load, with the user's own settings (DLSS, HdrRender, FRS, FrameGen, Reflex, SSGI, Aurora, FinalFrontier)
    [string]$SeRtSettings, # with SeRtWorld: user data folder whose game and plugin settings the run copies
    [switch]$SeRtCosts, # with SeRtWorld: GPU time of each SE-RT pass instead of captures
    [ValidateRange(640,7680)][int]$Width = 640,
    [ValidateRange(480,4320)][int]$Height = 480,
    [switch]$Reflex,
    [switch]$ReflexSettings,
    [switch]$ReflexResize,
    [switch]$ReflexFailure,
    [switch]$ReflexOwner,
    [switch]$ReflexMinimize,
    [switch]$ReflexTiming,
    [switch]$ReflexOverlay,
    [string]$ShaderCacheFrom, # earlier run root: start from a copy of its shader and pipeline cache (skips the cold compile)
    [switch]$DisableSteamOverlay,
    [switch]$LightingDiagnostics,
    [switch]$StaticLightingDiagnostics,
    [switch]$StockShadowSchedule,
    [switch]$StockShadowFit,
    [switch]$StockActorLods,
    [switch]$StockNewActorViews,
    [switch]$NoValidation, # real frame rates: the validation layer slows a station to a few frames per second
    [switch]$PrepareOnly,
    [string]$LoadFixtureWorld,
    [string]$ValidationLayerPath,
    [string]$RenderDocDirectory
)
$ErrorActionPreference = 'Stop'
if($ReflexOverlay -and (!$Reflex -or $ReflexTiming -or $ReflexSettings -or $ReflexResize -or $ReflexFailure -or $ReflexOwner -or $ReflexMinimize -or $AnomalyParity)){throw 'ReflexOverlay requires an independent Reflex fixture.'}
if($ReflexSettings -and !$Reflex){throw 'ReflexSettings requires Reflex.'}
if($ReflexResize -and (!$Reflex -or $ReflexSettings)){throw 'ReflexResize requires Reflex and runs separately from ReflexSettings.'}
if($ReflexFailure -and (!$Reflex -or $ReflexSettings -or $ReflexResize)){throw 'ReflexFailure requires Reflex and an independent scenario.'}
if($ReflexOwner -and (!$Reflex -or $ReflexSettings -or $ReflexResize -or $ReflexFailure)){throw 'ReflexOwner requires Reflex and an independent scenario.'}
if($ReflexMinimize -and (!$Reflex -or $ReflexSettings -or $ReflexResize -or $ReflexFailure -or $ReflexOwner)){throw 'ReflexMinimize requires Reflex and an independent visible scenario.'}
if($ReflexTiming -and (!$Reflex -or $ReflexSettings -or $ReflexResize -or $ReflexFailure -or $ReflexOwner -or $ReflexMinimize -or $AnomalyParity -or $MeshDecals -or $GlassOverlap -or $Planets -or $Asteroids -or $Postprocessing -or $Transparency)){throw 'ReflexTiming requires an independent Reflex fixture.'}
if($MeshOldOrder -and (!$MeshDecals -or $MeshRaster -or $MeshInstanceColor -or $MeshDecalOverlap -or $MeshDecalCutout)){throw 'MeshOldOrder requires independent MeshDecals mode.'}
if($MeshHdr16 -and !$MeshDecals){throw 'MeshHdr16 is a paired material-fixture HDR-format diagnostic and requires MeshDecals.'}
if($MeshImmediateProbes -and !$MeshDecals){throw 'MeshImmediateProbes requires the paired MeshDecals diagnostic.'}
if($MeshInstanceFade -and (!$MeshInstanceColor -or $MeshInstanceMaterialColor)){throw 'MeshInstanceFade requires the independent MeshInstanceColor scenario.'}
if($MeshInstanceMaterialColor -and !$MeshInstanceColor){throw 'MeshInstanceMaterialColor requires MeshInstanceColor.'}
if($MeshInstanceColor -and (!$MeshDecals -or $MeshDecalOverlap -or $MeshDecalCutout -or $MeshRaster)){throw 'MeshInstanceColor requires independent MeshDecals mode.'}
if($MeshRaster -and (!$MeshDecals -or $MeshDecalOverlap -or $MeshDecalCutout)){throw 'MeshRaster requires independent MeshDecals mode.'}
if($MeshDecalCutout -and !$MeshDecalOverlap){throw 'MeshDecalCutout requires MeshDecalOverlap.'}
if($MeshDecalOverlap -and !$MeshDecals){throw 'MeshDecalOverlap requires MeshDecals.'}
if($GlassOverlap -and ($Transparency -or $AnomalyParity -or $LightingDiagnostics -or $Postprocessing -or $Asteroids -or $Planets)){throw 'GlassOverlap is an independent, quality-pinned scene; do not combine it with other camera/effect scenarios.'}
if($MeshDecals -and ($GlassOverlap -or $Transparency -or $AnomalyParity -or $LightingDiagnostics -or $Postprocessing -or $Asteroids -or $Planets)){throw 'MeshDecals requires its independent pinned scene.'}
if($SeRtMotion -and !$SeRt){throw 'SeRtMotion needs SeRt.'}
if($Nebula){$PlanetShadow=$true} # the same private world, plugins and pinned graphics
if($PlanetShadow -and !$SeRtWorld){$SeRtWorld=Join-Path (Split-Path -Parent $Bin64) 'Content/CustomWorlds/Star System'}
if($SeRtWorld -and ((!$SeRt -and !$PlanetShadow) -or $SeRtMotion -or $LoadFixtureWorld)){throw 'SeRtWorld needs SeRt or PlanetShadow and runs on its own.'}
if($PlanetShadow){$SeRtWith=@($SeRtWith)+'FinalFrontier' | Where-Object {$_} | Select-Object -Unique}
if(($SeRtWith -or $SeRtSettings) -and !$SeRtWorld){throw 'SeRtWith and SeRtSettings need SeRtWorld.'}
if($SeRt -and ($GlassOverlap -or $MeshDecals -or $Reflex -or $AnomalyParity -or ($Backend -ne 'Vulkan' -and !$SeRtFlight -and !$SeRtMoving))){throw 'SeRt is an independent Vulkan scene; do not combine it with other fixtures.'}
if($LightingDiagnostics -and !$AnomalyParity){throw 'LightingDiagnostics uses the controlled AnomalyParity camera/environment scenario.'}
if($StaticLightingDiagnostics -and !$LightingDiagnostics){throw 'StaticLightingDiagnostics requires LightingDiagnostics.'}
if($StockShadowFit -and !$StockShadowSchedule){throw 'StockShadowFit requires StockShadowSchedule and retained cascade ownership.'}
if(($StockShadowFit -or $StockShadowSchedule) -and $Backend -ne 'Vulkan'){throw 'Stock shadow switches select the Vulkan implementation; DX11 already uses its stock implementation.'}
if($StockActorLods -and $Backend -ne 'Vulkan'){throw 'StockActorLods selects the experimental Vulkan implementation; DX11 uses its stock implementation.'}
if($StockNewActorViews -and $Backend -ne 'Vulkan'){throw 'StockNewActorViews selects the experimental Vulkan implementation; DX11 uses its stock implementation.'}
function Copy-FixtureAssets([string]$Source,[string]$Target) {
    & robocopy $Source $Target /E /MT:8 /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
    if($LASTEXITCODE -ge 8){throw "Fixture asset copy failed: robocopy exit $LASTEXITCODE"}
    # Robocopy's 0..7 results are success bitmasks, not shell failures.
    $global:LASTEXITCODE=0
}
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
# Sibling plugin repositories sit beside the main checkout, also when this runs from a git worktree.
$siblings = [IO.Path]::GetFullPath((Join-Path $repository '..'))
if (!(Test-Path -LiteralPath (Join-Path $siblings 'Anomaly'))) { $siblings = Split-Path -Parent (Split-Path -Parent (& git -C $repository rev-parse --path-format=absolute --git-common-dir)) }
$gameBin = [IO.Path]::GetFullPath($Bin64)
$pulsarSource = [IO.Path]::GetFullPath($Pulsar)
if (!$PrepareOnly -and (Get-Process -Name SpaceEngineers,Legacy,Interim -ErrorAction SilentlyContinue)) { throw 'A game/Pulsar process is already running; isolated Creative fixture was not launched.' }
if (!(Test-Path -LiteralPath (Join-Path $gameBin 'SpaceEngineers.exe'))) { throw 'The game Bin64 path is invalid.' }
if (!(Test-Path -LiteralPath (Join-Path $pulsarSource 'Legacy.exe'))) { throw 'The Pulsar path is invalid.' }
$builtPlugin = Join-Path $repository 'ClientPlugin/bin/Release/net48/Vulkan.dll'
if(($GlassOverlap -or $MeshDecals) -and !(Test-Path -LiteralPath (Join-Path $repository 'Native/build/Release/se_vulkan_native.dll'))){throw 'Build the current native renderer before the isolated material fixture.'}
& dotnet build (Join-Path $repository 'ClientPlugin/ClientPlugin.csproj') -c Release -p:RunPostBuildEvent=Never
if ($LASTEXITCODE -ne 0) { throw 'Current managed renderer build failed.' }
if ($AnomalyParity -or $Reflex -or $SeRt -or $PlanetShadow) {
    $anomalyRoot = [IO.Path]::GetFullPath((Join-Path $siblings 'Anomaly'))
    & dotnet build (Join-Path $anomalyRoot 'ClientPlugin/ClientPlugin.csproj') -c Release -m:1 -p:BuildInParallel=false -p:RunPostBuildEvent=Never
    if ($LASTEXITCODE -ne 0) { throw 'Current Anomaly build failed.' }
    $requiredNative=if($Reflex){'Native/build-reflex/Release/se_vulkan_native.dll'}else{'Native/build/Release/se_vulkan_native.dll'}
    if (!(Test-Path -LiteralPath (Join-Path $repository $requiredNative))) { throw 'Build the selected current native renderer before the fixture.' }
}
if($SeRt) {
    $sertRoot=[IO.Path]::GetFullPath((Join-Path $siblings 'SE-RT'))
    & dotnet build (Join-Path $sertRoot 'ClientPlugin/ClientPlugin.csproj') -c Release -p:RunPostBuildEvent=Never
    if($LASTEXITCODE -ne 0){throw 'Current SE-RT build failed.'}
}
if($Reflex) {
    $reflexRoot=[IO.Path]::GetFullPath((Join-Path $siblings 'SE-Reflex'))
    $fgRoot=[IO.Path]::GetFullPath((Join-Path $siblings 'SE-FG'))
    foreach($root in @($reflexRoot,$fgRoot)) {
        & dotnet build (Join-Path $root 'ClientPlugin/ClientPlugin.csproj') -c Release -p:RunPostBuildEvent=Never
        if($LASTEXITCODE -ne 0){throw "Reflex fixture dependency build failed: $root"}
    }
}
if (!(Test-Path -LiteralPath $builtPlugin)) { throw 'Build the Release managed plugin first.' }
& dotnet build (Join-Path $PSScriptRoot 'CreativeFixtureHarness.csproj') -c Release -p:RunPostBuildEvent=Never
if ($LASTEXITCODE -ne 0) { throw 'Creative fixture harness build failed.' }
if(($LightingDiagnostics -or $MeshDecals) -and $Backend -eq 'Dx11') {
    & dotnet build (Join-Path $PSScriptRoot '../CreativeFixtureHarness.Dx11/CreativeFixtureHarness.Dx11.csproj') -c Release -p:RunPostBuildEvent=Never
    if($LASTEXITCODE -ne 0){throw 'DX11-only fixture readback companion build failed.'}
}
if ($ObserveD3D11) {
    & dotnet build (Join-Path $repository 'Tests/D3D11DeviceObserver/D3D11DeviceObserver.csproj') -c Release -p:RunPostBuildEvent=Never
    if ($LASTEXITCODE -ne 0) { throw 'D3D11 observer build failed.' }
}
$runRoot = Join-Path $repository ('TestResults/CreativeFixture/' + [Guid]::NewGuid().ToString('N'))
$portable = Join-Path $runRoot 'Pulsar'
$edition = Join-Path $portable 'Legacy'
$gameData = Join-Path $runRoot 'GameData'
$reports = Join-Path $runRoot 'Reports'
New-Item -ItemType Directory -Force -Path $portable,$edition,$gameData,$reports,(Join-Path $edition 'Profiles'),(Join-Path $edition 'Sources'),(Join-Path $gameData 'Storage') | Out-Null
Copy-Item -LiteralPath (Join-Path $pulsarSource 'Legacy.exe'),(Join-Path $pulsarSource 'Legacy.exe.config') -Destination $portable
foreach ($library in @('Legacy','Compiler','Interface')) {
    $destination = Join-Path $portable ('Libraries/' + $library)
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item -Path (Join-Path $pulsarSource ('Libraries/' + $library + '/*')) -Destination $destination -Recurse
}
$vulkanLocal = Join-Path $edition 'Local/Vulkan'
$harnessLocal = Join-Path $edition 'Local/CreativeFixtureHarness'
New-Item -ItemType Directory -Force -Path $vulkanLocal,$harnessLocal | Out-Null
Copy-Item -LiteralPath $builtPlugin -Destination (Join-Path $vulkanLocal 'plugin.dll')
Copy-Item -LiteralPath (Join-Path $repository 'Vulkan.xml') -Destination (Join-Path $vulkanLocal 'plugin.xml')
Copy-FixtureAssets (Join-Path $repository 'Assets') (Join-Path $vulkanLocal 'Assets')
$anomalyId = ''
$anomalySha = ''
if ($AnomalyParity -or $GlassOverlap -or $MeshDecals -or $Reflex -or $SeRt -or $PlanetShadow) {
    $nativeBuild=if($Reflex){'Native/build-reflex'}else{'Native/build'}
    Copy-Item -LiteralPath (Join-Path $repository "$nativeBuild/Release/se_vulkan_native.dll") -Destination (Join-Path $vulkanLocal 'Assets/Native/win-x64/se_vulkan_native.dll')
    # Keep private native shader interfaces paired with this build, without
    # deploying either artifact into the normal asset directory.
    Copy-Item -Path (Join-Path $repository "$nativeBuild/shaders/*.spv") -Destination (Join-Path $vulkanLocal 'Assets/Shaders/Compiled')
}
if ($AnomalyParity -or $Reflex -or $SeRt -or $PlanetShadow) {
    $anomalyLocal = Join-Path $edition 'Local/Anomaly'
    New-Item -ItemType Directory -Force -Path $anomalyLocal | Out-Null
    $anomalyBuilt = Join-Path $anomalyRoot 'ClientPlugin/bin/Release/net48'
    Copy-Item -LiteralPath (Join-Path $anomalyBuilt 'Anomaly.dll') -Destination (Join-Path $anomalyLocal 'plugin.dll')
    $anomalySha = (Get-FileHash -LiteralPath (Join-Path $anomalyLocal 'plugin.dll') -Algorithm SHA256).Hash
    Copy-Item -LiteralPath (Join-Path $anomalyBuilt '0Harmony.dll') -Destination $anomalyLocal
    Copy-Item -Path (Join-Path $anomalyBuilt 'Mono.Cecil*.dll') -Destination $anomalyLocal
    Copy-Item -LiteralPath (Join-Path $anomalyRoot 'Anomaly.xml') -Destination (Join-Path $anomalyLocal 'plugin.xml')
    Copy-FixtureAssets (Join-Path $anomalyRoot 'Assets') (Join-Path $anomalyLocal 'Assets')
    $anomalyId = '<string>A9C29274-E447-49EE-881B-C980E6D190FD</string>'
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net48/CreativeFixtureHarness.dll') -Destination (Join-Path $harnessLocal 'plugin.dll')
# Pulsar 2.5 loads plugins in dependency order and reads their types at once.
@'
<?xml version="1.0"?>
<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">
  <Id>CreativeFixtureHarness.dll</Id><FriendlyName>CreativeFixtureHarness</FriendlyName><Author>SE-Vulkan tests</Author>
  <DependencyIds><Id>AE72EBB8-F4A8-4ADB-A400-19CC46FDAB79</Id></DependencyIds>
</PluginData>
'@ | Set-Content -LiteralPath (Join-Path $harnessLocal 'plugin.xml') -Encoding utf8
if(($LightingDiagnostics -or $MeshDecals) -and $Backend -eq 'Dx11') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../CreativeFixtureHarness.Dx11/bin/Release/net48/CreativeFixtureHarness.Dx11.dll') -Destination $harnessLocal
}
$reflexIds=''
if($Reflex) {
    foreach($item in @(@($reflexRoot,'Reflex','Reflex.xml'),@($fgRoot,'SpaceEngineersFrameGen','FrameGen.xml'))) {
        $destination=Join-Path $edition ('Local/'+$item[1]);New-Item -ItemType Directory -Force -Path $destination | Out-Null
        $built=Join-Path $item[0] 'ClientPlugin/bin/Release/net48'
        Copy-Item -LiteralPath (Join-Path $built ($item[1]+'.dll')) -Destination (Join-Path $destination 'plugin.dll')
        Copy-Item -LiteralPath (Join-Path $item[0] $item[2]) -Destination (Join-Path $destination 'plugin.xml')
        if(Test-Path -LiteralPath (Join-Path $item[0] 'Assets')){Copy-FixtureAssets (Join-Path $item[0] 'Assets') (Join-Path $destination 'Assets')}
    }
    $reflexIds='<string>3B11A1D9-4C54-47DA-97D5-DCF60BBAFAA2</string><string>737958D2-DAE2-4649-AC09-BAE1C7925E15</string>'
}
$sertId=''
if($SeRt) {
    $sertLocal=Join-Path $edition 'Local/SERT';New-Item -ItemType Directory -Force -Path $sertLocal | Out-Null
    Copy-Item -LiteralPath (Join-Path $sertRoot 'ClientPlugin/bin/Release/net48/SERT.dll') -Destination (Join-Path $sertLocal 'plugin.dll')
    Copy-Item -LiteralPath (Join-Path $sertRoot 'SERT.xml') -Destination (Join-Path $sertLocal 'plugin.xml')
    Copy-FixtureAssets (Join-Path $sertRoot 'Assets') (Join-Path $sertLocal 'Assets')
    $sertId='<string>A32679E6-2B84-4E8F-B560-A84BC52F3286</string>'
}
if($SeRtWith) {
    $companions=@{DLSS=@('SE-DLSS','SpaceEngineersDLSS');HdrRender=@('HdrRender','HdrOutput');FRS=@('SE-FRS','SpaceEngineersFRS');FrameGen=@('SE-FG','SpaceEngineersFrameGen','FrameGen.xml');Reflex=@('SE-Reflex','Reflex');SSGI=@('Prism.SSGI','Prism.SSGI','plugin.xml');Aurora=@('se-aurora','Aurora');FinalFrontier=@('FinalFrontier','FinalFrontier');VolumetricClouds=@('VolumetricClouds','Clouds')}
    foreach($name in $SeRtWith) {
        if(!$companions.ContainsKey($name)){throw "Unknown SeRtWith plugin: $name"}
        $entry=$companions[$name];$root=Join-Path $siblings $entry[0];$xmlName=if($entry.Count -gt 2){$entry[2]}else{$entry[1]+'.xml'}
        $destination=Join-Path $edition ('Local/'+$entry[1]);New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Copy-Item -LiteralPath (Join-Path $root ('ClientPlugin/bin/Release/net48/'+$entry[1]+'.dll')) -Destination (Join-Path $destination 'plugin.dll')
        if(Test-Path -LiteralPath (Join-Path $root 'Assets')){Copy-FixtureAssets (Join-Path $root 'Assets') (Join-Path $destination 'Assets')}
        # Downloaded assets have no local path; their files sit in the repository and are found beside the DLL.
        $manifest=[xml](Get-Content -LiteralPath (Join-Path $root $xmlName) -Raw)
        foreach($asset in @($manifest.DocumentElement.SelectNodes('Asset'))) {
            $path=$asset.GetAttribute('Path');$source=if($path){Join-Path $root $path}
            if($source -and (Test-Path -LiteralPath $source -PathType Container)){Copy-FixtureAssets $source (Join-Path $destination $path)}else{[void]$asset.ParentNode.RemoveChild($asset)}
        }
        $manifest.Save((Join-Path $destination 'plugin.xml'))
        Get-ChildItem -LiteralPath (Join-Path $root 'Assets') -File -Filter *.dll -ErrorAction SilentlyContinue | Copy-Item -Destination $destination
        $sertId+='<string>'+$manifest.DocumentElement.SelectSingleNode('Id').InnerText+'</string>'
    }
}
$observerId = ''
if ($ObserveD3D11) {
    $observerLocal = Join-Path $edition 'Local/D3D11DeviceObserver'
    New-Item -ItemType Directory -Force -Path $observerLocal | Out-Null
    Copy-Item -LiteralPath (Join-Path $repository 'Tests/D3D11DeviceObserver/bin/Release/net48/D3D11DeviceObserver.dll') -Destination (Join-Path $observerLocal 'plugin.dll')
    $observerId = '<string>D3D11DeviceObserver.dll</string>'
}
$profile = Join-Path $edition 'Profiles/CreativeFixture.xml'
@"
<?xml version="1.0" encoding="utf-8"?>
<Profile><Name>Isolated $Backend Creative fixture</Name><GitHub /><DevFolder /><Local><string>AE72EBB8-F4A8-4ADB-A400-19CC46FDAB79</string>$anomalyId$sertId$reflexIds<string>CreativeFixtureHarness.dll</string>$observerId</Local><Mods /></Profile>
"@ | Set-Content -LiteralPath $profile -Encoding utf8
@'
<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig><ShowWarning>false</ShowWarning><LocalHubSources /><RemoteHubSources /><RemotePluginSources /><LocalPluginSources /><ModSources /></SourcesConfig>
'@ | Set-Content -LiteralPath (Join-Path $edition 'Sources/sources.xml') -Encoding utf8
# Existing consent is copied only into this disposable, explicitly isolated Pulsar instance.
Copy-Item -LiteralPath (Join-Path $pulsarSource 'Legacy/config.xml') -Destination (Join-Path $edition 'config.xml')
# Pin both backends before device creation so baseline captures use identical pixels.
@'
<?xml version="1.0" encoding="utf-8"?>
<MyObjectBuilder_ConfigData xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><Data><dictionary>
<item><Key>GraphicsRenderer</Key><Value><Value xsi:type="xsd:string">DirectX 11</Value></Value></item>
<item><Key>ScreenWidth</Key><Value><Value xsi:type="xsd:string">640</Value></Value></item>
<item><Key>ScreenHeight</Key><Value><Value xsi:type="xsd:string">480</Value></Value></item>
<item><Key>RefreshRate</Key><Value><Value xsi:type="xsd:string">60000</Value></Value></item>
<item><Key>WindowMode</Key><Value><Value xsi:type="xsd:string">0</Value></Value></item>
</dictionary></Data></MyObjectBuilder_ConfigData>
'@.Replace('">640<',"`">$Width<").Replace('">480<',"`">$Height<") | Set-Content -LiteralPath (Join-Path $gameData 'SpaceEngineers.cfg') -Encoding utf8
if($Reflex -or $SeRtFlight -or $SeRtMoving) {
    $fixtureConfig=Join-Path $gameData 'SpaceEngineers.cfg'
    [xml]$fixtureXml=Get-Content -LiteralPath $fixtureConfig -Raw
    $entry=$fixtureXml.CreateElement('item');$key=$fixtureXml.CreateElement('Key');$key.InnerText='VerticalSync';$entry.AppendChild($key) | Out-Null
    $outer=$fixtureXml.CreateElement('Value');$value=$fixtureXml.CreateElement('Value');$value.SetAttribute('type','http://www.w3.org/2001/XMLSchema-instance','xsd:string') | Out-Null;$value.InnerText='0'
    $outer.AppendChild($value) | Out-Null;$entry.AppendChild($outer) | Out-Null;$fixtureXml.SelectSingleNode('//dictionary').AppendChild($entry) | Out-Null
    $fixtureXml.Save($fixtureConfig)
}
if($LightingDiagnostics -or $GlassOverlap -or $MeshDecals -or $PlanetShadow) {
    # Device auto-detection differs between backends. Seed every compared
    # quality setting before startup; the harness reapplies and records the
    # actual settings after the menu's config reload.
    $qualityPath=Join-Path $gameData 'SpaceEngineers.cfg'
    [xml]$qualityConfig=Get-Content -LiteralPath $qualityPath -Raw
    $qualityValues=@{TreeViewDistance='2000';GrassDrawDistance='1000';GrassDensity='3';AntialiasingMode='1';ShadowMapResolution='2';AmbientOcclusionEnabled='True';TextureQuality='2';VoxelTextureQuality='2';AnisotropicFiltering='4';ModelQuality='2';VoxelQuality='2';ShaderQuality='2';LightsQuality='2';EnableDamageEffects='True'}
    foreach($qualityKey in $qualityValues.Keys){
        $item=$qualityConfig.CreateElement('item');$key=$qualityConfig.CreateElement('Key');$key.InnerText=$qualityKey;$item.AppendChild($key)|Out-Null
        $outer=$qualityConfig.CreateElement('Value');$value=$qualityConfig.CreateElement('Value');$value.SetAttribute('type','http://www.w3.org/2001/XMLSchema-instance','xsd:string')|Out-Null;$value.InnerText=$qualityValues[$qualityKey];$outer.AppendChild($value)|Out-Null;$item.AppendChild($outer)|Out-Null
        $qualityConfig.MyObjectBuilder_ConfigData.Data.dictionary.AppendChild($item)|Out-Null
    }
    $qualityConfig.Save($qualityPath)
}
@"
<?xml version="1.0" encoding="utf-8"?>
<VulkanConfig><RequestedBackend>$Backend</RequestedBackend><EnableValidation>$((!$NoValidation).ToString().ToLowerInvariant())</EnableValidation><RecoveryRequired>false</RecoveryRequired><RetryGeneration>0</RetryGeneration><LastFailure /></VulkanConfig>
"@ | Set-Content -LiteralPath (Join-Path $gameData 'Storage/Vulkan.cfg') -Encoding utf8
if($SeRtSettings) {
    Get-ChildItem -LiteralPath (Join-Path $SeRtSettings 'Storage') -File -Filter *.cfg | Where-Object Name -ne 'Vulkan.cfg' | Copy-Item -Destination (Join-Path $gameData 'Storage')
    # Without this, saving indents empty values and the game cannot parse them.
    $userConfig=New-Object System.Xml.XmlDocument;$userConfig.PreserveWhitespace=$true;$userConfig.Load((Join-Path $SeRtSettings 'SpaceEngineers.cfg'))
    foreach($pair in @(@('GraphicsRenderer','DirectX 11'),@('ScreenWidth',"$Width"),@('ScreenHeight',"$Height"),@('WindowMode','0'))) {
        $item=@($userConfig.SelectNodes('//dictionary/item') | Where-Object {$_.Key -eq $pair[0]})
        foreach($found in $item){$found.SelectSingleNode('Value/Value').InnerText=$pair[1]}
    }
    $userConfig.Save((Join-Path $gameData 'SpaceEngineers.cfg'))
}
if ($ShaderCacheFrom) { Copy-FixtureAssets (Join-Path $ShaderCacheFrom 'GameData/Storage/Vulkan') (Join-Path $gameData 'Storage/Vulkan')
    # DX11's own cache: SE-RT's tracing shaders take minutes to compile.
    if ($Backend -eq 'Dx11' -and (Test-Path (Join-Path $ShaderCacheFrom 'GameData/ShaderCache2'))) { Copy-FixtureAssets (Join-Path $ShaderCacheFrom 'GameData/ShaderCache2') (Join-Path $gameData 'ShaderCache2') } }
$gameData | Set-Content -LiteralPath (Join-Path $gameData '.se-vulkan-creative-fixture') -Encoding utf8
if (!$ValidationLayerPath) { $ValidationLayerPath = Join-Path $repository 'Native/build/validation/Bin' }
$layerDirectory = [IO.Path]::GetFullPath($ValidationLayerPath)
if ($Backend -eq 'Vulkan' -and !(Test-Path -LiteralPath (Join-Path $layerDirectory 'VkLayer_khronos_validation.json'))) { throw "Private validation layer missing: $layerDirectory" }
$environmentChanges = @{
    SE_VULKAN_REFLEX_FIXTURE=([int]$Reflex.IsPresent).ToString()
    SE_VULKAN_POSTPROCESS_FIXTURE=([int]$Postprocessing.IsPresent).ToString()
    SE_VULKAN_ANOMALY_PARITY=([int]$AnomalyParity.IsPresent).ToString()
    SE_VULKAN_SERT_PROFILE=([int]$SeRtProfile.IsPresent).ToString()
    SE_VULKAN_SERT_INSIDE=([int]$SeRtInside.IsPresent).ToString()
    SE_VULKAN_SERT_SURFACES=([int]$SeRtSurfaces.IsPresent).ToString()
    SE_VULKAN_PLANET_SHADOW=([int]$PlanetShadow.IsPresent).ToString()
    SE_VULKAN_NEBULA=([int]$Nebula.IsPresent).ToString()
    SE_VULKAN_NEBULA_DX11=([int]($Backend -eq 'Dx11')).ToString()
    SE_VULKAN_SERT_SUN=([int]$SeRtSun.IsPresent).ToString()
    SE_VULKAN_SERT_SWEEP=([int]$SeRtSweep.IsPresent).ToString()
    SE_VULKAN_SERT_DEBUG_VIEWS=([int]$SeRtDebugViews.IsPresent).ToString()
    SE_VULKAN_SERT_FLIGHT=([int]$SeRtFlight.IsPresent).ToString()
    SE_VULKAN_SERT_FLIGHT_SETTINGS=$SeRtFlightSettings
    SE_VULKAN_SERT_DENOISERS=$SeRtDenoiserList
    SE_VULKAN_SERT_MOVING=$SeRtMoving
    SE_VULKAN_SERT_FIXTURE=$(if($SeRtMotion){'motion'}elseif($SeRtWorld -and $SeRtCosts){'costs'}elseif($SeRtWorld -and $SeRtDenoisers){'denoisers'}elseif($SeRtWorld){'world'}else{([int]$SeRt.IsPresent).ToString()})
    SE_VULKAN_LIGHTING_DIAGNOSTICS=([int]$LightingDiagnostics.IsPresent).ToString()
    SE_VULKAN_GLASS_OVERLAP_FIXTURE=([int]$GlassOverlap.IsPresent).ToString()
    SE_VULKAN_MESH_INSTANCE_FADE=([int]$MeshInstanceFade.IsPresent).ToString()
    SE_VULKAN_MESH_INSTANCE_MATERIAL_COLOR=([int]$MeshInstanceMaterialColor.IsPresent).ToString()
    SE_VULKAN_MESH_INSTANCE_COLOR=([int]$MeshInstanceColor.IsPresent).ToString()
    SE_VULKAN_MESH_RASTER_FIXTURE=([int]$MeshRaster.IsPresent).ToString()
    SE_VULKAN_MESH_OLD_ORDER=([int]$MeshOldOrder.IsPresent).ToString()
    SE_VULKAN_MESH_HDR16=([int]$MeshHdr16.IsPresent).ToString()
    SE_VULKAN_MESH_IMMEDIATE_PROBES=([int]$MeshImmediateProbes.IsPresent).ToString()
    SE_VULKAN_MESH_DECAL_FIXTURE=([int]$MeshDecals.IsPresent).ToString()
    SE_VULKAN_MESH_DECAL_OVERLAP=([int]$MeshDecalOverlap.IsPresent).ToString()
    SE_VULKAN_MESH_DECAL_CUTOUT=([int]$MeshDecalCutout.IsPresent).ToString()
    SE_VULKAN_CREATIVE_FIXTURE='1'
    SE_VULKAN_REFLEX_SETTINGS=([int]$ReflexSettings.IsPresent).ToString()
    SE_VULKAN_REFLEX_RESIZE=([int]$ReflexResize.IsPresent).ToString()
    SE_VULKAN_REFLEX_FAILURE=([int]$ReflexFailure.IsPresent).ToString()
    SE_VULKAN_REFLEX_OWNER=([int]$ReflexOwner.IsPresent).ToString()
    SE_VULKAN_REFLEX_MINIMIZE=([int]$ReflexMinimize.IsPresent).ToString()
    SE_VULKAN_REFLEX_TIMING=([int]$ReflexTiming.IsPresent).ToString()
    SE_VULKAN_REFLEX_OVERLAY=([int]$ReflexOverlay.IsPresent).ToString()
    SE_VULKAN_CREATIVE_REPORT_DIR=$reports
    SE_VULKAN_CREATIVE_USER_DATA=$gameData
    SE_VULKAN_CREATIVE_DURATION_SECONDS=$DurationSeconds.ToString()
    SE_VULKAN_CREATIVE_BACKEND=$Backend
    SE_VULKAN_D3D11_REPORT_DIR=$reports
    SE_VULKAN_ASSET_DIR=(Join-Path $vulkanLocal 'Assets')
    VK_LAYER_PATH=$layerDirectory
    VK_LAYER_ENABLES='VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT'
}
if ($NoValidation) { $environmentChanges.Remove('VK_LAYER_ENABLES') }
if ($SeRtWorld) {
    # Copy the save (not its backups) into this run, rename and mark the copy; the source is only read.
    $worldCopy = Join-Path $gameData 'FixtureBaseline'; New-Item -ItemType Directory -Force -Path $worldCopy | Out-Null
    Get-ChildItem -LiteralPath $SeRtWorld -File | Copy-Item -Destination $worldCopy
    foreach($file in 'Sandbox.sbc','Sandbox_config.sbc') {
        $path = Join-Path $worldCopy $file; if(!(Test-Path -LiteralPath $path)){continue}
        $text = [IO.File]::ReadAllText($path) -replace '<SessionName>[^<]*</SessionName>','<SessionName>SE-Vulkan Isolated Creative Fixture</SessionName>' -replace '<OnlineMode>[^<]*</OnlineMode>','<OnlineMode>OFFLINE</OnlineMode>' -replace '<AutoSaveInMinutes>[^<]*</AutoSaveInMinutes>','<AutoSaveInMinutes>0</AutoSaveInMinutes>'
        [IO.File]::WriteAllText($path, $text)
    }
    'SE-Vulkan Isolated Creative Fixture' | Set-Content -LiteralPath (Join-Path $worldCopy '.se-vulkan-private-fixture-world') -Encoding ascii
    $environmentChanges.SE_VULKAN_CREATIVE_LOAD_WORLD = $worldCopy
}
if ($LoadFixtureWorld) {
    $fixtureSource = [IO.Path]::GetFullPath($LoadFixtureWorld)
    if (!(Test-Path -LiteralPath (Join-Path $fixtureSource '.se-vulkan-private-fixture-world'))) { throw 'Baseline input is not an explicitly marked private fixture save.' }
    # Copy that private fixture into this run; never load or change its source in place.
    $fixtureCopy = Join-Path $gameData 'FixtureBaseline'
    Copy-Item -LiteralPath $fixtureSource -Destination $fixtureCopy -Recurse
    if($AnomalyParity) {
        # LoadCheckpoint replaces Sandbox.sbc.Settings from Sandbox_config.sbc
        # when present; configure both authoritative files in this private copy.
        foreach($settingsFile in @('Sandbox.sbc','Sandbox_config.sbc')) {
            $checkpointPath=Join-Path $fixtureCopy $settingsFile
            if(!(Test-Path -LiteralPath $checkpointPath)){continue}
            [xml]$checkpoint=Get-Content -LiteralPath $checkpointPath -Raw
            $settingsNode=$checkpoint.SelectSingleNode('//*[local-name()="Settings"]')
            if(!$settingsNode){throw 'Marked fixture checkpoint has no session settings.'}
            foreach($name in @('EnableOxygen','EnableOxygenPressurization')) {
                $node=$settingsNode.SelectSingleNode("*[local-name()='$name']")
                if(!$node){$node=$checkpoint.CreateElement($name,$settingsNode.NamespaceURI);$settingsNode.AppendChild($node)|Out-Null}
                $node.InnerText='true'
            }
            $checkpoint.Save($checkpointPath)
        }
        'Only this private copy enables oxygen/pressurization for authoritative room topology.' | Set-Content -LiteralPath (Join-Path $fixtureCopy 'anomaly-parity-settings.txt') -Encoding utf8
    }
    $environmentChanges.SE_VULKAN_CREATIVE_LOAD_WORLD = $fixtureCopy
}
$previous = @{}
if ($Asteroids -and $Planets) { throw 'Choose one voxel fixture per run.' }
if ($Asteroids) { $environmentChanges.SE_VULKAN_ASTEROID_FIXTURE = '1' }
if ($Planets) { $environmentChanges.SE_VULKAN_PLANET_FIXTURE = '1' }
if ($Transparency) { $environmentChanges.SE_VULKAN_TRANSPARENCY_FIXTURE = '1' }
if ($StockShadowSchedule) { $environmentChanges.SE_VULKAN_STOCK_SHADOW_SCHEDULE = '1' }
if ($StockShadowFit) { $environmentChanges.SE_VULKAN_STOCK_SHADOW_FIT = '1' }
if ($StockActorLods) { $environmentChanges.SE_VULKAN_ACTOR_LODS = '1' }
if ($StockNewActorViews) { $environmentChanges.SE_VULKAN_NEW_ACTOR_VIEWS = '1' }
if ($StaticLightingDiagnostics) { $environmentChanges.SE_VULKAN_STATIC_LIGHTING_DIAGNOSTICS = '1' }
if ($DisableSteamOverlay) { $environmentChanges.DISABLE_VK_LAYER_VALVE_steam_overlay_1 = '1' }
if ($RenderDocDirectory) {
    if ($Backend -ne 'Vulkan') { throw 'This capture mode requires the native Vulkan fixture.' }
    $renderDoc = [IO.Path]::GetFullPath($RenderDocDirectory)
    if (!(Test-Path -LiteralPath (Join-Path $renderDoc 'renderdoc.json')) -or !(Test-Path -LiteralPath (Join-Path $renderDoc 'renderdoc.dll'))) { throw 'Installed RenderDoc layer/library are missing.' }
    $environmentChanges.VK_LAYER_PATH = $layerDirectory + ';' + $renderDoc
    $environmentChanges.VK_INSTANCE_LAYERS = 'VK_LAYER_RENDERDOC_Capture'
    $environmentChanges.ENABLE_VULKAN_RENDERDOC_CAPTURE = '1'
    $environmentChanges.SE_VULKAN_CREATIVE_RENDERDOC = '1'
}
$arguments = '-bin64 "{0}" -profile "{1}" -appdata "{2}" -noUpdate -noSplash -noDiscord -noStats -noPrompt -stableLogs' -f $gameBin,$profile,$gameData
if ($PrepareOnly) {
    [pscustomobject]@{RunRoot=$runRoot;Backend=$Backend;DurationSeconds=$DurationSeconds;Executable=(Join-Path $portable 'Legacy.exe');WorkingDirectory=$portable;Arguments=$arguments;Environment=$environmentChanges} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $runRoot 'prepared.json') -Encoding utf8
    [pscustomobject]@{RunRoot=$runRoot;Prepared=$true;Reflex=[bool]$Reflex;ReflexMinimize=[bool]$ReflexMinimize;ReflexTiming=[bool]$ReflexTiming;ReflexOverlay=[bool]$ReflexOverlay;SteamOverlayDisabled=[bool]$DisableSteamOverlay;AnomalyParity=[bool]($AnomalyParity -or $Reflex);AnomalySha256=$anomalySha;PluginSha256=(Get-FileHash -LiteralPath $builtPlugin -Algorithm SHA256).Hash;NativeSha256=(Get-FileHash -LiteralPath (Join-Path $vulkanLocal 'Assets/Native/win-x64/se_vulkan_native.dll') -Algorithm SHA256).Hash} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'launch.json') -Encoding utf8
    Write-Output "PREPARED_RUN_ROOT=$runRoot"
    return
}
foreach ($key in $environmentChanges.Keys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process'); [Environment]::SetEnvironmentVariable($key, $environmentChanges[$key], 'Process') }
try {
    $launched = Start-Process -FilePath (Join-Path $portable 'Legacy.exe') -ArgumentList $arguments -WorkingDirectory $portable -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $runRoot 'stdout.txt') -RedirectStandardError (Join-Path $runRoot 'stderr.txt')
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
}
$launch = [pscustomobject]@{RunRoot=$runRoot;ProcessId=$launched.Id;Backend=$Backend;DurationSeconds=$DurationSeconds;Width=640;Height=480;Reflex=[bool]$Reflex;AnomalyParity=[bool]($AnomalyParity -or $Reflex);AnomalySha256=$anomalySha;PluginSha256=(Get-FileHash -LiteralPath $builtPlugin -Algorithm SHA256).Hash;NativeSha256=(Get-FileHash -LiteralPath (Join-Path $vulkanLocal 'Assets/Native/win-x64/se_vulkan_native.dll') -Algorithm SHA256).Hash;Arguments=$arguments}
$launch | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'launch.json') -Encoding utf8
$launch | ConvertTo-Json
# Return immediately so the caller can monitor evidence and communicate during gameplay.
