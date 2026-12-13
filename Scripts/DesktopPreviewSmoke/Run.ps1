[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Project,
    [Parameter(Mandatory)][string] $Report
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectFile = (Resolve-Path -LiteralPath $Project).Path
$reportPath = [IO.Path]::GetFullPath($Report, $PWD.Path)
if (Test-Path -LiteralPath $reportPath) { throw 'Use a new preview report path.' }
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($reportPath)) | Out-Null
dotnet build $projectFile -c Release /p:TreatWarningsAsErrors=true
if ($LASTEXITCODE) { throw 'Native file preview build failed' }
$exe = Join-Path (Split-Path $projectFile) 'bin/Release/net10.0-windows10.0.22621.0/win-x64/DesktopPreviewSmoke.exe'
$preview = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru -Environment @{
    SKYBRIDGE_PREVIEW_RESULTS = $reportPath
}
try {
    if (!$preview.WaitForExit(180000)) {
        $preview.Kill()
        throw 'The preview process did not release its windows.'
    }
    $records = @(Get-Content -LiteralPath $reportPath -ErrorAction Stop)
    $records | Write-Output
    if ($preview.ExitCode -ne 0 -or $records.Count -ne 5 -or @($records -cnotlike 'PASS native WinUI preview *').Count) {
        throw 'Native file preview verification failed'
    }
}
finally {
    $preview.Dispose()
}
