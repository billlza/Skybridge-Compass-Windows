param(
    [Parameter(Mandatory)][string]$ClientPath,
    [Parameter(Mandatory)][string]$EvidenceDir
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'windows-ui-automation-helpers.ps1')
Add-Type -AssemblyName WindowsBase
$context = [NativeMethods]::SetThreadDpiAwarenessContext([IntPtr](-4))
Assert-True ($context -ne [IntPtr]::Zero) 'Unable to measure physical screen coordinates.'
$client = (Resolve-Path $ClientPath).Path
$assembly = Join-Path (Split-Path $client) 'Skybridge.WinClient.dll'
$process = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -PassThru
$records = @()
try {
    $window = Wait-ForMainWindow -Process $process -TimeoutSeconds 55
    Restore-TestWindow -Window $window
    Activate-TestWindow -Window $window
    Select-Feature -Window $window -FeatureId 'FileTransfer' -AnchorAutomationId 'Skybridge.FileTransfer.Tab.Transfer'
    [void](New-Item -ItemType Directory -Force -Path $EvidenceDir)
    foreach ($name in @('History','Transfer')) {
        $id = "Skybridge.FileTransfer.Tab.$name"
        $target = Assert-PresentAndVisibleByAutomationId -Root $window -AutomationId $id
        Assert-True ($target.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and $target.Current.Name -eq $name) "Unexpected native button or label: $id"
        $box = $target.Current.BoundingRectangle
        $x = [int][Math]::Round($box.Left + 9)
        $y = [int][Math]::Round($box.Top + $box.Height / 2)
        $hit = [System.Windows.Automation.AutomationElement]::FromPoint([System.Windows.Point]::new($x,$y))
        $hitButton = Get-AncestorByControlType -Element $hit -ControlType ([System.Windows.Automation.ControlType]::Button)
        Assert-True ($null -ne $hitButton -and $hitButton.Current.ProcessId -eq $process.Id -and $hitButton.Current.AutomationId -eq $id) "Tab padding did not hit the native button: $id"
        Assert-True ([NativeMethods]::SetCursorPos($x,$y)) 'Could not place the pointer.'
        [NativeMethods]::MouseEvent(2,0,0,0,[UIntPtr]::Zero)
        [NativeMethods]::MouseEvent(4,0,0,0,[UIntPtr]::Zero)
        $heading = if ($name -eq 'History') { 'Transfer History' } else { 'Transfer Queue' }
        $titleCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $heading)
        $limit = [DateTime]::UtcNow.AddSeconds(6)
        do {
            $title = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$titleCondition)
            if ($null -ne $title -and -not $title.Current.IsOffscreen) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $limit)
        Assert-True ($null -ne $title -and -not $title.Current.IsOffscreen) "The first click did not show $heading."
        $left = (Find-ByAutomationId -Root $window -AutomationId 'Skybridge.FileTransfer.Tab.Transfer').Current.BoundingRectangle
        $right = (Find-ByAutomationId -Root $window -AutomationId 'Skybridge.FileTransfer.Tab.History').Current.BoundingRectangle
        Assert-True ([Math]::Abs($left.Width - $right.Width) -le 2 -and [Math]::Abs($left.Right - $right.Left) -le 2) 'Native tab columns differ or have an unreachable gap.'
        $width = [int][Math]::Round($right.Right - $left.Left)
        $height = [int][Math]::Round($left.Height)
        $bitmap = [Drawing.Bitmap]::new($width,$height)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CopyFromScreen([int][Math]::Round($left.Left),[int][Math]::Round($left.Top),0,0,$bitmap.Size)
            } finally { $graphics.Dispose() }
            $colors = [Collections.Generic.HashSet[int]]::new()
            for ($px=0; $px -lt $width; $px+=4) {
                for ($py=0; $py -lt $height; $py+=2) { [void]$colors.Add($bitmap.GetPixel($px,$py).ToArgb()) }
            }
            Assert-True ($colors.Count -gt 8) 'The native screenshot did not contain painted tabs.'
            $bitmap.Save((Join-Path $EvidenceDir "$name.png"),[Drawing.Imaging.ImageFormat]::Png)
        } finally { $bitmap.Dispose() }
        $records += [pscustomobject]@{tab=$name; firstClick=$true; visibleHeading=$heading; nativeWidth=$box.Width; nativeHeight=$box.Height}
    }
    [pscustomobject]@{assemblySHA256=(Get-FileHash $assembly).Hash; fileTabs=$records} | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $EvidenceDir 'tabs.json')
} finally {
    if (-not $process.HasExited) {
        [void]$process.CloseMainWindow()
        if (-not $process.WaitForExit(10000)) { $process.Kill(); $process.WaitForExit() }
    }
    $process.Dispose()
}
