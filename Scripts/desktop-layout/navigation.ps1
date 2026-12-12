# Disposable Release desktop only. Compare a fresh process with another
# process left idle for the same intervals. Keep only aggregate measurements.
param(
    [Parameter(Mandatory)]$Window,
    [Parameter(Mandatory)][Diagnostics.Process]$Client,
    [Parameter(Mandatory)][string]$Report,
    [string]$IdleReference
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $Client.Id -ne $Window.Current.ProcessId) {
    throw 'The navigation probe requires its own CI desktop client.'
}

$bundle = Split-Path $Client.MainModule.FileName
$files = [ordered]@{}
foreach ($name in @('Skybridge.WinClient.dll','WinRT.Runtime.dll','System.Private.CoreLib.dll','coreclr.dll')) {
    $files[$name] = (Get-FileHash -LiteralPath (Join-Path $bundle $name)).Hash.ToLowerInvariant()
}
$runtimePath = Join-Path $bundle 'Skybridge.WinClient.runtimeconfig.json'
$runtime = (Get-Content -Raw -LiteralPath $runtimePath | ConvertFrom-Json).runtimeOptions
$framework = @($runtime.includedFrameworks | Where-Object { $_.name -ceq 'Microsoft.NETCore.App' })
$module = @($Client.Modules | Where-Object { $_.ModuleName -ieq 'coreclr.dll' })
if ($framework.Count -ne 1 -or $module.Count -ne 1 -or $module[0].FileName -ine (Join-Path $bundle 'coreclr.dll')) {
    throw 'The measured process must load its bundled CLR.'
}
# coreclr.dll reports a native build number. Compare its actual bytes
# and the CoreLib image to the same declared Microsoft runtime archive.
$release = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'runtime-win-x64.json') | ConvertFrom-Json
$version = $framework[0].version
if ($version -cne $release.version -or $release.architecture -cne 'win-x64') {
    throw 'The Release runtime declaration differs from the qualified Windows distribution.'
}
foreach ($name in @('coreclr.dll', 'System.Private.CoreLib.dll')) {
    if ($files[$name] -cne $release.files.$name) { throw "The shipped $name differs from the Microsoft runtime archive." }
}
$loaded = (Get-FileHash -LiteralPath $module[0].FileName).Hash.ToLowerInvariant()
if ($loaded -cne $release.files.'coreclr.dll') { throw 'The active CLR image differs from the qualified runtime.' }
$reference = $null
if ($IdleReference) {
    $reference = Get-Content -LiteralPath $IdleReference -Raw | ConvertFrom-Json
    if ($reference.commit -cne $env:GITHUB_SHA -or $reference.mode -ne 'navigation' -or
        $reference.samples.Count -ne 3 -or $reference.samples[2].roundTrips -ne 300) {
        throw 'Missing completed navigation reference for this commit.'
    }
    foreach ($name in $files.Keys) {
        if ($reference.files.$name -cne $files[$name]) { throw "Idle control has different $name bytes." }
    }
}

function Select-ReleasePage([string]$Page) {
    $navigation = Get-NavigationItemByFeatureId -Window $Window -FeatureId $Page
    $item = $navigation.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $item.Select()
    [void](Assert-SelectedFeature -Window $Window -FeatureId $Page)
}

function Invoke-ReleaseRoundTrip {
    Select-ReleasePage 'Settings'
    Select-ReleasePage 'FileTransfer'
}
function Get-ReleaseSnapshot([int]$Trips, [long]$Elapsed) {
    Start-Sleep -Milliseconds 1000
    [void](Assert-SelectedFeature -Window $Window -FeatureId 'FileTransfer')
    $Client.Refresh()
    if ($Client.HasExited -or !$Client.Responding) { throw 'Release client exited or stopped responding.' }
    [ordered]@{
        roundTrips = $Trips
        intervalMs = $Elapsed
        privateBytes = $Client.PrivateMemorySize64
        workingSetBytes = $Client.WorkingSet64
        handles = $Client.HandleCount
        threads = $Client.Threads.Count
        cpuMilliseconds = $Client.TotalProcessorTime.TotalMilliseconds
    }
}

Select-ReleasePage 'FileTransfer'
for ($step = 0; $step -lt 5; $step++) { Invoke-ReleaseRoundTrip }
$samples = @((Get-ReleaseSnapshot 0 0))
$count = 0
foreach ($target in @(60,300)) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    if ($IdleReference) {
        $duration = $reference.samples[$samples.Count].intervalMs
        if ($duration -le 0 -or $duration -gt 300000) { throw 'Invalid control interval.' }
        Start-Sleep -Milliseconds $duration
    } else {
        while ($count -lt $target) {
            if ($clock.ElapsedMilliseconds -gt 300000) { throw 'The Release client did not finish the navigation group in time.' }
            Invoke-ReleaseRoundTrip
            $count++
        }
    }
    $clock.Stop()
    $samples += Get-ReleaseSnapshot $count $clock.ElapsedMilliseconds
}
$mode = if ($IdleReference) { 'idle' } else { 'navigation' }
[ordered]@{
    schema = 1
    commit = $env:GITHUB_SHA
    mode = $mode
    pages = @('FileTransfer','Settings')
    warmupRoundTrips = 5
    runtime = $version
    nativeBuild = $module[0].FileVersionInfo.ProductVersion
    loadedClrSHA256 = $loaded
    files = $files
    samples = $samples
} | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 -LiteralPath $Report
Write-Host "Release desktop $mode, verified $count round trips, bundled runtime $version"
