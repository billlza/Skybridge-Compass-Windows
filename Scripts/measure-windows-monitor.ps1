param([Parameter(Mandatory)][int]$ProcessId, [Parameter(Mandatory)][string]$OutputPath, [switch]$VerifyTransitions)
$ErrorActionPreference = 'Stop'
if (!(Get-Command Wait-ForMainWindow -ErrorAction SilentlyContinue)) { . (Join-Path $PSScriptRoot 'windows-ui-automation-helpers.ps1') }
if ($VerifyTransitions -and $env:GITHUB_ACTIONS -ne 'true') { throw 'Transition checks use a disposable Release desktop.' }
$client = Get-Process -Id $ProcessId
if ($client.ProcessName -ne 'Skybridge.WinClient') { throw 'Choose the running SkyBridge Windows client.' }
$window = Wait-ForMainWindow -Process $client -TimeoutSeconds 20

function Read-Signal {
    # Keep the live presenter selected on entry. Re-enumerating a changing WinUI tree during
    # a tick can lose the element even while the same visible presenter publishes that tick.
    $state = $samplePresenter.Current
    if ($state.ProcessId -ne $ProcessId -or $state.IsOffscreen -or $state.AutomationId -cne 'Skybridge.Monitor.Sample') {
        throw 'The visible Release sampling presenter changed during the measurement.'
    }
    if ($state.ItemStatus -cnotmatch '^(running|stopped)/([0-9]+)$') { throw 'The Release monitor did not expose its sampling state.' }
    [pscustomobject]@{Running=($Matches[1] -eq 'running'); Count=[long]$Matches[2]}
}
function Read-ControlState {
    $result=[ordered]@{}
    foreach ($key in @('Monitoring','StopMonitoring','EnableAdvancedMonitoring')) {
        $node=Find-ByAutomationId -Root $window -AutomationId "WorkspaceAction.SystemMonitorControls.$key"
        $result[$key]=if ($null -eq $node) { 'missing' } else { "enabled=$($node.Current.IsEnabled) offscreen=$($node.Current.IsOffscreen)" }
    }
    $header=Find-ByAutomationId -Root $window -AutomationId 'Skybridge.Monitor.Sample'
    $result['sample']="$($header.Current.ItemStatus) / $($header.Current.Name) / $($header.Current.HelpText)"
    $first=Find-ByAutomationId -Root $window -AutomationId 'WorkspaceAction.SystemMonitorControls.Monitoring'
    $raw=[System.Windows.Automation.TreeWalker]::RawViewWalker
    $ancestor=$first; $parents=@()
    for($level=0; $ancestor -and $level -lt 7; $level++) {
        $state=$ancestor.Current
        $parents += "$($state.ClassName)/$($state.AutomationId)/$($state.IsEnabled)/$($state.ItemStatus)"
        $ancestor=$raw.GetParent($ancestor)
    }
    $result['ancestors']=$parents
    return ($result | ConvertTo-Json -Compress)
}
function Set-Sampling([bool]$Running) {
    $observed=Read-Signal
    if ($observed.Running -eq $Running) { return }
    $action = if ($Running) { 'Monitoring' } else { 'StopMonitoring' }
    Write-Host "Monitor $phase requests $action at tick $($observed.Count)."
    $deadline=[DateTime]::UtcNow.AddSeconds(8)
    do {
        $button=Find-ByAutomationId -Root $window -AutomationId "WorkspaceAction.SystemMonitorControls.$action"
        if ($null -ne $button -and $button.Current.IsEnabled) { break }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    if (!$button -or !$button.Current.IsEnabled) { throw "Monitor action unavailable during $phase. $(Read-ControlState)" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::UtcNow.AddSeconds(14)
    do {
        Start-Sleep -Milliseconds 150
        if ((Read-Signal).Running -eq $Running) { return }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The native monitor did not change state after $action during $phase. $(Read-ControlState)"
}
function Assert-SamplingActions([bool]$Running) {
    $start=Find-ByAutomationId -Root $window -AutomationId 'WorkspaceAction.SystemMonitorControls.Monitoring'
    $stop=Find-ByAutomationId -Root $window -AutomationId 'WorkspaceAction.SystemMonitorControls.StopMonitoring'
    if (!$start -or !$stop -or $start.Current.IsEnabled -eq $Running -or $stop.Current.IsEnabled -ne $Running) {
        throw "The visible Start and Stop commands disagree with active=$Running during $phase. $(Read-ControlState)"
    }
}
function Test-MonitorTransitions {
    # Keep the same process, provider and visible sample that supplied the
    # benchmark. Never navigate away or reacquire a root after its teardown.
    $rows = @()
    $advanced = 'WorkspaceAction.SystemMonitorControls.EnableAdvancedMonitoring'
    foreach ($step in @('initial','EnableAdvancedMonitoring','Monitoring','StopMonitoring')) {
        $phase = "checking $step"
        $before = Read-Signal
        if ($step -eq 'EnableAdvancedMonitoring') {
            $button = Assert-VisibleByAutomationId -Root $window -AutomationId $advanced
            Assert-True ($button.Current.ProcessId -eq $ProcessId -and $button.Current.IsEnabled) 'The advanced command is unavailable.'
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        } else {
            Set-Sampling ($step -eq 'Monitoring')
        }
        $expectedMode = if ($step -eq 'initial') { 'Off' } else { 'Read-only' }
        $expectedActivity = if ($step -eq 'Monitoring') { 'Active' } else { 'Idle' }
        $limit = [DateTime]::UtcNow.AddSeconds(12)
        do {
            $mode = Find-ByAutomationId -Root $window -AutomationId 'Skybridge.Monitor.State.Advanced'
            $activity = Find-ByAutomationId -Root $window -AutomationId 'Skybridge.Monitor.State.Monitoring'
            $toggle = Find-ByAutomationId -Root $window -AutomationId $advanced
            $signal = Read-Signal
            $ok = $mode -and $activity -and $toggle -and $toggle.Current.IsEnabled -eq ($step -eq 'initial') -and
                $mode.Current.ProcessId -eq $ProcessId -and $activity.Current.ProcessId -eq $ProcessId -and
                $mode.Current.Name -and $mode.Current.ItemStatus -ceq $expectedMode -and $activity.Current.Name -and
                $activity.Current.ItemStatus -ceq $expectedActivity -and $signal.Running -eq ($step -eq 'Monitoring') -and
                (!$signal.Running -or $signal.Count -gt $before.Count)
            if (!$ok) { Start-Sleep -Milliseconds 150 }
        } until ($ok -or [DateTime]::UtcNow -ge $limit)
        if (!$ok) {
            throw "Monitor did not publish $step. Mode '$($mode.Current.ItemStatus)' activity '$($activity.Current.ItemStatus)' sample '$($samplePresenter.Current.ItemStatus)'. $(Read-ControlState)"
        }
        Assert-SamplingActions $signal.Running
        $rows += @{step=$step;mode=$mode.Current.ItemStatus;activity=$activity.Current.ItemStatus;signal=$samplePresenter.Current.ItemStatus}
    }
    Assert-True ($rows[0].signal -ceq $rows[1].signal) 'Activating diagnostics while paused published a sample.'
    return $rows
}

function Median([double[]]$Values) {
    if (!$Values.Count) { throw 'Cannot summarize an empty window.' }
    $sorted=@($Values | Sort-Object); $mid=[int][Math]::Floor($sorted.Count/2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid-1]+$sorted[$mid])/2.0
}
function Observe-Process([bool]$Running, [int]$Seconds) {
    Assert-SamplingActions $Running
    $start=Read-Signal
    if ($start.Running -ne $Running) { throw 'Monitor state changed before a measurement.' }
    $privateSamples=@(); $workingSamples=@()
    $client.Refresh(); $cpu0=$client.TotalProcessorTime.TotalSeconds
    $clock=[Diagnostics.Stopwatch]::StartNew()
    for ($i=0; $i -lt $Seconds; $i++) {
        Start-Sleep -Milliseconds 1000
        $client.Refresh()
        if ($client.HasExited) { throw 'The measured product exited.' }
        $privateSamples+=$client.PrivateMemorySize64/1MB
        $workingSamples+=$client.WorkingSet64/1MB
    }
    $cpu1=$client.TotalProcessorTime.TotalSeconds; $clock.Stop()
    $end=Read-Signal; $ticks=$end.Count-$start.Count
    if ($end.Running -ne $Running -or (!$Running -and $ticks -ne 0) -or ($Running -and $ticks -lt [Math]::Floor($Seconds*0.6))) {
        throw "Native tick count contradicts the measurement: active=$Running ticks=$ticks seconds=$Seconds"
    }
    [pscustomobject]@{running=$Running; seconds=$clock.Elapsed.TotalSeconds; ticks=$ticks;
        cpuOneCorePercent=100*($cpu1-$cpu0)/$clock.Elapsed.TotalSeconds; privateMiB=(Median $privateSamples); workingSetMiB=(Median $workingSamples)}
}
function Summary($Rows) {
    [ordered]@{cpuOneCorePercent=Median @($Rows | ForEach-Object {$_.cpuOneCorePercent});
        privateMiB=Median @($Rows | ForEach-Object {$_.privateMiB}); workingSetMiB=Median @($Rows | ForEach-Object {$_.workingSetMiB})}
}
$navigation=Get-NavigationItemByFeatureId -Window $window -FeatureId 'SystemMonitor'
$navigation.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
[void](Assert-SelectedFeature -Window $window -FeatureId 'SystemMonitor')
Set-WorkspaceScrollPercent -Window $window -VerticalPercent 0
$samplePresenter=Assert-VisibleByAutomationId -Root $window -AutomationId 'Skybridge.Monitor.Sample'
if ($samplePresenter.Current.HelpText -ne 'Sampling interval 1000 ms') { throw 'The comparison requires the one-second product sampling setting.' }
$initial=(Read-Signal).Running
$phase="initial baseline"
$rows=@()
$failure=$null
try {
    Set-Sampling $false
    Start-Sleep -Seconds 3
    $before=Observe-Process $false 5
    $phase="first activation"
    Set-Sampling $true
    $num=(Read-Signal).Count; $deadline=[DateTime]::UtcNow.AddSeconds(24)
    while ((Read-Signal).Count -lt $num+4 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 300 }
    if ((Read-Signal).Count -lt $num+4) { throw 'Warm-up saw fewer than four published samples.' }
    $first=Observe-Process $true 5
    Write-Host "Monitor first activation and independent tick check passed."
    $metrics=[ordered]@{}
    foreach ($key in @('CPU','GPU','Thermal')) {
        $value=Assert-VisibleByAutomationId -Root $window -AutomationId "Skybridge.Monitor.Value.$key"
        $source=Assert-VisibleByAutomationId -Root $window -AutomationId "Skybridge.Monitor.Source.$key"
        if (!$value.Current.Name -or !$source.Current.Name) { throw "Missing visible reading or reason for $key." }
        $metrics[$key]=@{value=$value.Current.Name;caption=$source.Current.Name}
    }
    if ($metrics.CPU.value -notmatch '^[\d.,]+\s*%$') { throw 'The native CPU card must show a measured percentage.' }
    $rows=@()
    # ABBA followed by BAAB balances a linear drift, with one process and one foreground page.
    foreach ($on in @($false,$true,$true,$false,$true,$false,$false,$true)) {
        $phase="measurement window $($rows.Count+1)"
        Set-Sampling $on
        Start-Sleep -Seconds 2
        $rows+=Observe-Process $on 8
        Write-Host "$phase $($rows[-1] | ConvertTo-Json -Compress)"
    }
    $off=Summary @($rows | Where-Object {!$_.running}); $on=Summary @($rows | Where-Object {$_.running})
    $delta=[ordered]@{}
    foreach ($key in $off.Keys) { $delta[$key]=$on[$key]-$off[$key] }
    $budget=@{cpuOneCorePercent=3.0;privateMiB=16.0;workingSetMiB=24.0}
    $over=@($budget.Keys | Where-Object { $delta[$_] -gt $budget[$_] })
    $path=[IO.Path]::GetFullPath($OutputPath); [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $log=Join-Path $env:LOCALAPPDATA 'SkyBridge/logs/skybridge-win.log'
    $overlap=@(Select-String -LiteralPath $log -SimpleMatch "pid=$ProcessId event=local visible=True busy=True scheduled=True" | ForEach-Object { $_.LineNumber })
    if (!$overlap.Count) { throw 'The native measurement did not exercise a monitor control during a real scheduled discovery.' }
    $assembly=Join-Path (Split-Path $client.MainModule.FileName) 'Skybridge.WinClient.dll'
    [ordered]@{schema=1;commit=$env:GITHUB_SHA;assemblySHA256=(Get-FileHash $assembly).Hash.ToLowerInvariant();
        unit='CPU percentage of one logical core; memory in MiB';intervalSeconds=1;logicalProcessors=[Environment]::ProcessorCount;
        firstOff=$before;firstOn=$first;overlappingDiscoveryTransitions=$overlap.Count;windows=$rows;wholeOff=$off;wholeOn=$on;increment=$delta;budget=$budget;outsideBudget=$over;ui=$metrics} |
        ConvertTo-Json -Depth 8 | Set-Content -Encoding UTF8 -LiteralPath $path
    Write-Output ("Monitor increment {0:N3}% of one core, private {1:N2} MiB, working set {2:N2} MiB" -f $delta.cpuOneCorePercent,$delta.privateMiB,$delta.workingSetMiB)
    if ($over.Count) { throw "Monitor overhead exceeded the regression budget: $($over -join ', ')." }
    if ($VerifyTransitions) {
        $phase="monitor transitions"
        $controls = @(Test-MonitorTransitions)
        Assert-True ($controls.Count -eq 4) 'Incomplete monitor transition record.'
        @{schema=1;commit=$env:GITHUB_SHA;assemblySHA256=(Get-FileHash $assembly).Hash.ToLowerInvariant();observations=$controls} |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($OutputPath, 'controls.json'))
        Write-Host 'Verified advanced mode while paused and active, a fresh reading, then stop without manual refresh.'
    }
} catch {
    $failure=$_
    $progress=[ordered]@{phase=$phase;completedWindows=$rows;controls=(Read-ControlState);error=$_.Exception.Message}
    $log=Join-Path $env:LOCALAPPDATA 'SkyBridge/logs/skybridge-win.log'
    if(Test-Path -LiteralPath $log) {
        $pattern='(?:0x[0-9A-Fa-f]{8}|(?:System|Microsoft|WinRT)\.[a-zA-Z.]+Exception|(?:Skybridge\.WinClient\.[\w.<>]+)\()'
        $frames=@(Get-Content -LiteralPath $log -Tail 120 | ForEach-Object { [regex]::Matches($_,$pattern) | ForEach-Object { $_.Value } })
        $progress['runtimeDiagnostics']=@($frames | Select-Object -Unique)
        $progress['monitorTransitions']=@(Get-Content -LiteralPath $log -Tail 140 | ForEach-Object {
            if ($_.Contains("pid=$ProcessId event=") -and $_ -match 'event=(?:sampler|workspace|local) visible=(?:True|False) busy=(?:True|False) scheduled=(?:True|False) active=(?:True|False) commandStart=(?:True|False) commandStop=(?:True|False) catalogStart=(?:True|False) catalogStop=(?:True|False)') { $Matches[0] }
        })
    }
    $progress | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 -LiteralPath ([IO.Path]::ChangeExtension($OutputPath,'failure.json'))
    throw
} finally {
    $phase="restoring initial state"
    try { Set-Sampling $initial } catch {
        if ($null -eq $failure) { throw }
        Write-Warning "Restoration also failed: $($_.Exception.Message)"
    } finally { $client.Dispose() }
}
