param([Parameter(Mandatory)][int]$ProcessId, [Parameter(Mandatory)][string]$OutputPath)
$ErrorActionPreference = 'Stop'
if (!(Get-Command Wait-ForMainWindow -ErrorAction SilentlyContinue)) { . (Join-Path $PSScriptRoot 'windows-ui-automation-helpers.ps1') }
$client = Get-Process -Id $ProcessId
if ($client.ProcessName -ne 'Skybridge.WinClient') { throw 'Choose the running SkyBridge Windows client.' }
$window = Wait-ForMainWindow -Process $client -TimeoutSeconds 20

function Read-Signal {
    $node = Find-ByAutomationId -Root $window -AutomationId 'Skybridge.Monitor.Sample'
    if ($null -eq $node -or $node.Current.ItemStatus -notmatch '^(running|stopped)/([0-9]+)$') { throw 'The Release monitor did not expose its sampling state.' }
    [pscustomobject]@{Running=($Matches[1] -eq 'running'); Count=[long]$Matches[2]}
}
function Set-Sampling([bool]$Running) {
    if ((Read-Signal).Running -eq $Running) { return }
    $action = if ($Running) { 'Monitoring' } else { 'StopMonitoring' }
    $button = Wait-ForElementByAutomationId -Root $window -AutomationId "WorkspaceAction.SystemMonitorControls.$action" -TimeoutSeconds 8
    if (!$button.Current.IsEnabled) { throw "The monitor action is disabled: $action" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::UtcNow.AddSeconds(14)
    do {
        Start-Sleep -Milliseconds 150
        if ((Read-Signal).Running -eq $Running) { return }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The native monitor did not change state after $action."
}
function Median([double[]]$Values) {
    if (!$Values.Count) { throw 'Cannot summarize an empty window.' }
    $sorted=@($Values | Sort-Object); $mid=[int][Math]::Floor($sorted.Count/2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid-1]+$sorted[$mid])/2.0
}
function Observe-Process([bool]$Running, [int]$Seconds) {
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
$initial=(Read-Signal).Running
try {
    Set-Sampling $false
    Start-Sleep -Seconds 3
    $before=Observe-Process $false 5
    Set-Sampling $true
    $num=(Read-Signal).Count; $deadline=[DateTime]::UtcNow.AddSeconds(24)
    while ((Read-Signal).Count -lt $num+4 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 300 }
    if ((Read-Signal).Count -lt $num+4) { throw 'Warm-up saw fewer than four published samples.' }
    $first=Observe-Process $true 5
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
        Set-Sampling $on
        Start-Sleep -Seconds 2
        $rows+=Observe-Process $on 8
    }
    $off=Summary @($rows | Where-Object {!$_.running}); $on=Summary @($rows | Where-Object {$_.running})
    $delta=[ordered]@{}
    foreach ($key in $off.Keys) { $delta[$key]=$on[$key]-$off[$key] }
    $budget=@{cpuOneCorePercent=3.0;privateMiB=16.0;workingSetMiB=24.0}
    $over=@($budget.Keys | Where-Object { $delta[$_] -gt $budget[$_] })
    $path=[IO.Path]::GetFullPath($OutputPath); [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $assembly=Join-Path (Split-Path $client.MainModule.FileName) 'Skybridge.WinClient.dll'
    [ordered]@{schema=1;commit=$env:GITHUB_SHA;assemblySHA256=(Get-FileHash $assembly).Hash.ToLowerInvariant();
        unit='CPU percentage of one logical core; memory in MiB';intervalSeconds=1;logicalProcessors=[Environment]::ProcessorCount;
        firstOff=$before;firstOn=$first;windows=$rows;wholeOff=$off;wholeOn=$on;increment=$delta;budget=$budget;outsideBudget=$over;ui=$metrics} |
        ConvertTo-Json -Depth 8 | Set-Content -Encoding UTF8 -LiteralPath $path
    Write-Output ("Monitor increment {0:N3}% of one core, private {1:N2} MiB, working set {2:N2} MiB" -f $delta.cpuOneCorePercent,$delta.privateMiB,$delta.workingSetMiB)
    if ($over.Count) { throw "Monitor overhead exceeded the regression budget: $($over -join ', ')." }
} finally { Set-Sampling $initial; $client.Dispose() }
