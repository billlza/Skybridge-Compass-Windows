param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'The XAML counterexample requires an isolated CI checkout.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$source = Join-Path $repo 'windows/Skybridge.WinClient/MainWindow.xaml'
$project = Join-Path $repo 'windows/Skybridge.WinClient/Skybridge.WinClient.csproj'
$exe = Join-Path (Split-Path $project) 'bin/Release/net10.0-windows10.0.22621.0/win-x64/Skybridge.WinClient.exe'
$original = [IO.File]::ReadAllBytes($source)
$originalHash = (Get-FileHash $source).Hash
try {
    $xaml = [IO.File]::ReadAllText($source)
    $pattern = '<Button\b[^>]*AutomationProperties\.AutomationId="Skybridge\.FileTransfer\.Tab\.History"[^>]*>'
    $matchesFound = [regex]::Matches($xaml,$pattern)
    if ($matchesFound.Count -ne 1) { throw 'Expected one native History button.' }
    $at = $matchesFound[0].Index + $matchesFound[0].Length
    $change = '<Button.RenderTransform><TranslateTransform Y="36" /></Button.RenderTransform>'
    $xaml = $xaml.Insert($at,$change)
    $theme = [regex]::Matches($xaml,'<Button\b[^>]*AutomationProperties\.AutomationId="WorkspaceAction\.TopBarActions\.Theme"[^>]*>')
    if ($theme.Count -ne 1) { throw 'Expected one native appearance button.' }
    $offset = $theme[0].Index + $theme[0].Length
    $xaml = $xaml.Insert($offset,'<Button.RenderTransform><TranslateTransform Y="-32" /></Button.RenderTransform>')
    [IO.File]::WriteAllText($source,$xaml)
    dotnet build $project -c Release --no-restore /p:TreatWarningsAsErrors=true
    if ($LASTEXITCODE -ne 0) { throw 'The counterexample failed to build.' }
    & (Join-Path $PSScriptRoot 'capture.ps1') -ClientPath $exe -Directory $Directory -HistoryCounterexample
} finally {
    [IO.File]::WriteAllBytes($source,$original)
    if ((Get-FileHash $source).Hash -ne $originalHash) { throw 'XAML did not restore exactly.' }
}
