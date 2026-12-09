param(
    [Parameter(Mandatory=$true)][string]$World,
    [Parameter(Mandatory=$true)][string]$UserData,
    [Parameter(Mandatory=$true)][string]$Bin64,
    [Parameter(Mandatory=$true)][string]$Pulsar,
    [Parameter(Mandatory=$true)][string]$BenchmarkFrame,
    [string]$BenchmarkProfile,
    [string]$BenchmarkAssets,
    [string]$AnomalyProject='T:/Cursor Projects/Anomaly',
    [ValidateRange(1,3)][int]$Rounds=3,
    [switch]$ExclusiveFullscreen,
    [switch]$DiagnosticImmediatePresent
)
$ErrorActionPreference='Stop'
if (!$BenchmarkProfile) { $BenchmarkProfile = Join-Path $Pulsar 'Interim/Profiles/Current.xml' }
foreach ($inputFile in @((Join-Path $World 'Sandbox.sbc'), (Join-Path $UserData 'SpaceEngineers.cfg'), (Join-Path $Pulsar 'Interim.exe'), $BenchmarkFrame, $BenchmarkProfile)) {
    if (!(Test-Path -LiteralPath $inputFile -PathType Leaf)) { throw ('Missing benchmark input: '+$inputFile) }
}
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
& dotnet build (Join-Path $PSScriptRoot 'ScenePerformanceHarness.csproj') -c Release -p:RunPostBuildEvent=Never | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Benchmark build failed.' }
$out=Join-Path $root ('TestResults/AnomalyDemand/paired-'+[Guid]::NewGuid().ToString('N'))
$pin=Join-Path $out 'Pinned'
New-Item -ItemType Directory -Path $pin -Force | Out-Null
foreach($entry in @(
    @((Join-Path $root 'ClientPlugin/bin/Release/net10.0/Vulkan.dll'),'Vulkan.dll'),
    @((Join-Path $root 'Native/build/Release/se_vulkan_native.dll'),'se_vulkan_native.dll'),
    @((Join-Path $AnomalyProject 'ClientPlugin/bin/Release/net10.0/Anomaly.dll'),'Anomaly.dll'),
    @((Join-Path $PSScriptRoot 'bin/Release/net10.0/ScenePerformanceHarness.dll'),'ScenePerformanceHarness.dll'))){
    Copy-Item -LiteralPath $entry[0] -Destination (Join-Path $pin $entry[1])
}
Copy-Item -LiteralPath $BenchmarkFrame -Destination (Join-Path $pin 'matched-frame.json')
Copy-Item -LiteralPath $BenchmarkProfile -Destination (Join-Path $pin 'profile.xml')
Get-ChildItem -LiteralPath $pin -File | Get-FileHash | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'hashes.json')
$rows=@()
Write-Output ('Evidence: '+$out)
for($round=0;$round -lt $Rounds;$round++){
    $order=if(($round%2)-eq 0){@('Base','Anomaly','Stack')}else{@('Stack','Anomaly','Base')}
    foreach($lane in $order){
        $args=@{World=$World;UserData=$UserData;Bin64=$Bin64;Pulsar=$Pulsar;Backend='Vulkan';ProductRenderingDefaults=$true;BenchmarkAsyncSubmit=$true;Uncapped=$true;IdleEffects=$true;VisibleBenchmark=$true;PassThru=$true;
            BenchmarkProfile=(Join-Path $pin 'profile.xml');BenchmarkFrame=(Join-Path $pin 'matched-frame.json');BenchmarkPlugin=(Join-Path $pin 'Vulkan.dll');BenchmarkNative=(Join-Path $pin 'se_vulkan_native.dll');BenchmarkHarness=(Join-Path $pin 'ScenePerformanceHarness.dll')}
        if ($BenchmarkAssets) { $args.BenchmarkAssets = $BenchmarkAssets }
        if($lane -ne 'Base'){$args.AnomalyProject=$AnomalyProject;$args.BenchmarkAnomaly=Join-Path $pin 'Anomaly.dll'}
        if($ExclusiveFullscreen){$args.ExclusiveFullscreen=$true}
        if($lane -eq 'Stack'){$args.UserPlugins=$true}
        $previousPresentMode = $env:SE_VULKAN_PRESENT_MODE
        try {
            $env:SE_VULKAN_PRESENT_MODE = if ($DiagnosticImmediatePresent) { 'immediate' } else { $null }
            $manifest = & (Join-Path $PSScriptRoot 'Run-Isolated.ps1') @args
        } finally {
            $env:SE_VULKAN_PRESENT_MODE = $previousPresentMode
        }
        $run=[IO.Path]::GetFullPath($manifest.RunRoot)
        Write-Output ('Round '+($round+1)+' '+$lane+': '+$run)
        $deadline=[DateTime]::UtcNow.AddMinutes(6)
        $resultPath=Join-Path $run 'GameData/Reports/result.json'
        while(Get-Process -Id $manifest.ProcessId -ErrorAction SilentlyContinue){
            if([DateTime]::UtcNow -gt $deadline){
                $owned=Get-Process -Id $manifest.ProcessId -ErrorAction SilentlyContinue
                if($owned -and $owned.Path.StartsWith($run,[StringComparison]::OrdinalIgnoreCase)){Stop-Process -Id $manifest.ProcessId}
                throw ('Private benchmark timed out; preserved evidence: '+$run)
            }
            Start-Sleep -Seconds 2
        }
        # The launcher can exit just before the final game child.
        # Wait for owned children too; never stop an unrelated user process.
        $exitDeadline=[DateTime]::UtcNow.AddSeconds(45)
        while(@(Get-Process -Name SpaceEngineers,Legacy,Interim -ErrorAction SilentlyContinue | Where-Object {$_.Path -and $_.Path.StartsWith($run,[StringComparison]::OrdinalIgnoreCase)}).Count -gt 0){
            if([DateTime]::UtcNow -gt $exitDeadline){throw ('Benchmark child did not exit: '+$run)}
            Start-Sleep -Seconds 2
        }
        if(!(Test-Path -LiteralPath $resultPath)){throw ('Missing benchmark result: '+$run)}
        $result=Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
        & python (Join-Path $PSScriptRoot 'Verify-BenchmarkFrame.py') $run
        if($LASTEXITCODE -ne 0){throw ('Rejected unmatched camera/environment: '+$run)}
        $present=Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/present-completions.json') -Raw | ConvertFrom-Json
        if($present.LostSamples -or $present.Samples -lt 1000){throw ('Rejected incomplete Present evidence: '+$run)}
        $observedMs = ($present.IntervalsMs | Measure-Object -Sum).Sum
        if ($observedMs -lt 29000 -or $observedMs -gt 31000) { throw ('Present intervals did not cover the 30-second sample: '+$run) }
        $dimensions=Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/capture-size.json') -Raw | ConvertFrom-Json
        if($result.Instrumented -or $dimensions.Width -ne 1920 -or $dimensions.Height -ne 1080){throw ('Rejected instrumentation/dimensions: '+$run)}
        $screens=Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/gui-screens.json') -Raw | ConvertFrom-Json
        if(@($screens | Where-Object {$_.Type -match 'Welcome|GDPR|IntroVideo|MessageBox' -and $_.State -ne 'CLOSED'}).Count -gt 0){throw ('Rejected startup dialog: '+$run)}
        $demand=Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/anomaly-demand.txt') -Raw
        if ($lane -ne 'Base' -and $demand -ne 'None; no legacy holds') { throw ('Idle demand was nonzero or unavailable: '+$demand) }
        $presentation = Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/presentation-state.json') -Raw | ConvertFrom-Json
        if ($presentation.VSync -ne 0 -or ($DiagnosticImmediatePresent -and $presentation.Mode -ne 0)) { throw ('Unexpected effective presentation policy: '+$run) }
        $activity=Get-Content -LiteralPath (Join-Path $run 'GameData/Reports/window-activity.json') -Raw | ConvertFrom-Json
        if($activity.Active -le 0 -or $activity.Inactive -gt 0 -or $activity.Unknown -gt 0){throw ('Rejected inactive/unknown window sampling: '+$run)}
        $rows += [pscustomobject]@{Round=$round+1;Lane=$lane;Run=$run;Samples=$present.Samples;PresentMode=$presentation.Mode;MeanMs=$present.MeanMs;P95Ms=$present.P95Ms;Fps=1000/$present.MeanMs;Demand=$demand}
        $rows | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $out 'runs.json')
        Write-Output ($lane+': '+[math]::Round(1000/$present.MeanMs,2)+' completed Presents/s; '+$demand)
    }
}
function PresentAggregate($laneRows) {
    $values=@(foreach($row in $laneRows){
        $path=Join-Path $row.Run 'GameData/Reports/present-completions.json'
        (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).IntervalsMs
    }) | Sort-Object
    if($values.Count -lt 1000){throw 'Missing raw completed-Present intervals'}
    [pscustomobject]@{Mean=($values | Measure-Object -Average).Average;P95=$values[[math]::Ceiling(.95*$values.Count)-1];Samples=$values.Count}
}
if (@($rows.PresentMode | Select-Object -Unique).Count -ne 1) { throw 'Present mode changed between lanes.' }
$base=PresentAggregate ($rows | Where-Object Lane -eq 'Base')
$summary=foreach($lane in 'Anomaly','Stack'){
    $aggregate=PresentAggregate ($rows | Where-Object Lane -eq $lane)
    [pscustomobject]@{Lane=$lane;MeanRatio=$aggregate.Mean/$base.Mean;P95Ratio=$aggregate.P95/$base.P95;Rounds=$Rounds;DiagnosticImmediatePresent=[bool]$DiagnosticImmediatePresent;Pass=($Rounds -eq 3 -and $aggregate.Mean/$base.Mean -le 1.05 -and $aggregate.P95/$base.P95 -le 1.05)}
}
$summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'summary.json')
$summary | Format-List | Out-Host
if (!$DiagnosticImmediatePresent -and $Rounds -eq 3 -and $summary.Where({!$_.Pass}).Count -gt 0) { exit 1 }
