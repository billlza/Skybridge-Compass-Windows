param(
    [Parameter(Mandatory)][string]$ClientPath,
    [Parameter(Mandatory)][string]$EvidenceDir,
    [string]$LayoutDir
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'windows-ui-automation-helpers.ps1')
Add-Type -AssemblyName WindowsBase
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class TabDisplayProbe {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X; public int Y; }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll",SetLastError=true)] public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr window, System.Text.StringBuilder text, int size);
    [DllImport("user32.dll",SetLastError=true)] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    public static string Owner(IntPtr h) {
        uint pid; GetWindowThreadProcessId(h, out pid);
        if (pid == 0) return "no window";
        var name = new System.Text.StringBuilder(128);
        GetClassName(h, name, name.Capacity);
        return System.Diagnostics.Process.GetProcessById((int)pid).ProcessName + "/" + name.ToString();
    }
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
}
"@
function Save-LayoutObservation($Window, $Process, $Directory, $Feature, $Scene, $Category = '') {
    $selected = Assert-SelectedFeature -Window $Window -FeatureId $Feature
    Set-WorkspaceScrollPercent -Window $Window -VerticalPercent 0
    Start-Sleep -Milliseconds 450
    $frame = $Window.Current.BoundingRectangle
    $windowHandle = [IntPtr]$Window.Current.NativeWindowHandle
    $dpi = [NativeMethods]::GetDpiForWindow($windowHandle)
    $point = [TabDisplayProbe+Point]::new()
    $point.X = [int]($frame.Left + $frame.Width / 2)
    $point.Y = [int]($frame.Top + $frame.Height / 3)
    $pointOwner = 0u
    [void][TabDisplayProbe]::GetWindowThreadProcessId([TabDisplayProbe]::WindowFromPoint($point),[ref]$pointOwner)
    Assert-True ($pointOwner -eq $Process.Id) "Another window covers scene $Scene."
    $file = Join-Path $Directory "$Scene.png"
    $shot = Save-WindowScreenshot -Window $Window -Path $file
    Assert-True ($shot.width -eq [int]$frame.Width -and $shot.height -eq [int]$frame.Height) 'Screenshot dimensions differ from the native frame.'
    $ids = @('Skybridge.Navigation.List','Skybridge.SelectedFeature.Title','Skybridge.Workspace.ScrollViewer','Skybridge.Settings.TabNav',
        'Skybridge.FileTransfer.Tab.Transfer','Skybridge.FileTransfer.Tab.History','Skybridge.SystemMonitor.Insights',
        'WorkspaceAction.QuantumDiagnosticsHeader.RunDiagnostics','WorkspaceAction.SettingsToolbar.ExportSettings',
        'Skybridge.DeviceDiscovery.Mode.AccountDevices','Skybridge.DeviceDiscovery.Mode.LocalScan','Skybridge.DeviceDiscovery.Mode.Qr',
        'Skybridge.DeviceDiscovery.Mode.Cloud','Skybridge.DeviceDiscovery.Mode.Code')
    $landmarks = [ordered]@{}
    foreach ($id in $ids) {
        $element = Find-ByAutomationId -Root $Window -AutomationId $id
        if ($null -ne $element -and -not $element.Current.IsOffscreen) {
            $rect = $element.Current.BoundingRectangle
            $landmarks[$id] = @($rect.Left - $frame.Left; $rect.Top - $frame.Top; $rect.Width; $rect.Height)
        }
    }
    return [pscustomobject]@{scene=$Scene;selectedFeature=$Feature;category=$Category;dpi=$dpi;width=$shot.width;height=$shot.height;sha256=(Get-FileHash $file).Hash;bounds=$landmarks}
}

function Save-ReleaseDesktopLayout($Window, $Process, $Directory, $Assembly) {
    [void](New-Item -ItemType Directory -Path $Directory)
    $shell = [IntPtr]$Window.Current.NativeWindowHandle
    $initialBounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $resizeDesktop = Get-Command Set-DisplayResolution -ErrorAction SilentlyContinue
    try {
        if ($resizeDesktop -and ($initialBounds.Width -lt 1280 -or $initialBounds.Height -lt 850)) {
            try {
                Set-DisplayResolution -Width 1600 -Height 900 -Force -ErrorAction Stop | Out-Null
                Start-Sleep -Milliseconds 1200
            } catch { Write-Output "Using the runner's available display: $($_.Exception.Message)" }
        }
        $area = [NativeMethods]::GetMonitorWorkArea($shell)
        $scale = [NativeMethods]::GetDpiForWindow($shell) / 96.0
        $sizes = @(@{width=1024;height=680})
        if (($area.Right - $area.Left) / $scale -ge 1280 -and ($area.Bottom - $area.Top) / $scale -ge 772) {
            $sizes += @{width=1280;height=772}
        }
        $pages = [ordered]@{dashboard='Dashboard';devices='DeviceDiscovery';usb='UsbManagement';transfers='FileTransfer';remote='RemoteDesktop';monitoring='SystemMonitor';settings='Settings'}
        $categories = @('general','network','device','transfers','remote','monitoring','security','advanced')
        foreach ($size in $sizes) {
            Restore-TestWindow -Window $Window
            Set-TestWindowLogicalSize -Window $Window -Width $size.width -Height $size.height
            $folder = Join-Path $Directory ([string]$size.width)
            [void](New-Item -ItemType Directory -Path $folder)
            $observations = @()
            foreach ($page in $pages.GetEnumerator()) {
                $navigation = Get-NavigationItemByFeatureId -Window $Window -FeatureId $page.Value
                $navigation.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                [void](Assert-SelectedFeature -Window $Window -FeatureId $page.Value)
                $observations += Save-LayoutObservation $Window $Process $folder $page.Value $page.Key
            }
            $nav = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Settings.TabNav' -TimeoutSeconds 8
            $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)
            $items = @($nav.FindAll([System.Windows.Automation.TreeScope]::Children,$condition))
            Assert-True ($items.Count -eq $categories.Count) "Expected eight settings categories, found $($items.Count)."
            for ($i=0; $i -lt $categories.Count; $i++) {
                $choice = $items[$i].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
                $choice.Select()
                Assert-True ($choice.Current.IsSelected) "Settings selection failed for $($categories[$i])."
                $observations += Save-LayoutObservation $Window $Process $folder 'Settings' ("settings-"+$categories[$i]) $items[$i].Current.Name
            }
            Assert-True ($observations.Count -eq 15) 'Incomplete Windows scene inventory.'
            [pscustomobject]@{assemblySHA256=(Get-FileHash $Assembly).Hash;logicalWidth=$size.width;logicalHeight=$size.height;observations=$observations} | ConvertTo-Json -Depth 7 | Set-Content (Join-Path $folder 'layout.json')
            Write-Output "Observed 15 release window scenes at $($size.width) x $($size.height)."
        }
    } finally {
        $actual = [Windows.Forms.Screen]::PrimaryScreen.Bounds
        if ($resizeDesktop -and ($actual.Width -ne $initialBounds.Width -or $actual.Height -ne $initialBounds.Height)) {
            Set-DisplayResolution -Width $initialBounds.Width -Height $initialBounds.Height -Force -ErrorAction Stop | Out-Null
        }
    }
}

$context = [NativeMethods]::SetThreadDpiAwarenessContext([IntPtr](-4))
Assert-True ($context -ne [IntPtr]::Zero) 'Unable to measure physical screen coordinates.'
$client = (Resolve-Path $ClientPath).Path
$assembly = Join-Path (Split-Path $client) 'Skybridge.WinClient.dll'
$initialForeground = [TabDisplayProbe]::Owner([TabDisplayProbe]::GetForegroundWindow())
Assert-True ($initialForeground -ne 'PickerHost/Shell_SystemDialog') 'A picker predated the candidate on the runner.'
$process = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -PassThru
$records = @()
try {
    $window = Wait-ForMainWindow -Process $process -TimeoutSeconds 55
    Restore-TestWindow -Window $window
    Activate-TestWindow -Window $window
    $handle = [IntPtr]($window.Current.NativeWindowHandle)
    $workArea = [NativeMethods]::GetMonitorWorkArea($handle)
    $initial = $window.Current.BoundingRectangle
    Write-Output "Window $initial; display work area $($workArea.Left),$($workArea.Top) to $($workArea.Right),$($workArea.Bottom)"
    if ($initial.Right -gt $workArea.Right -or $initial.Bottom -gt $workArea.Bottom -or $initial.Left -lt $workArea.Left -or $initial.Top -lt $workArea.Top) {
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
    }
    Select-Feature -Window $window -FeatureId 'FileTransfer' -AnchorAutomationId 'Skybridge.FileTransfer.Tab.Transfer'
    # Make the disposable candidate the uppermost application on the runner before sending physical input.
    Write-Output "Foreground before display isolation: $([TabDisplayProbe]::Owner([TabDisplayProbe]::GetForegroundWindow()))"
    $foreground = [TabDisplayProbe]::GetForegroundWindow()
    if ([TabDisplayProbe]::Owner($foreground) -eq 'PickerHost/Shell_SystemDialog') {
        $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($foreground)
        $nodes = @($dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition))
        $labels = @($dialog.Current.Name) + @($nodes | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
        $buttons = @($nodes | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button })
        $isLocation = ($labels -join ' ') -match '(?i)location'
        $identifiesClient = ($labels -join ' ') -match '(?i)skybridge'
        Write-Output "Picker dialog kind: location=$isLocation; identifies SkyBridge=$identifiesClient; buttons=$(@($buttons | ForEach-Object { $_.Current.Name }) -join ', ')"
        $decline = @($buttons | Where-Object { $_.Current.Name -match "^(Not now|Cancel|No|Don't allow|Don't Allow|Deny)$" })
        Assert-True ($isLocation -and $decline.Count -le 1) 'Unrecognized OS picker covers the release window.'
        if ($decline.Count -eq 1) {
            $decline[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        } else {
            # The first-launch location picker can expose only its title to UIA.
            # Request normal window dismissal without choosing a consent response.
            Assert-True ([TabDisplayProbe]::PostMessage($foreground,0x0010,[IntPtr]::Zero,[IntPtr]::Zero)) 'The OS picker declined a normal close request.'
        }
        $limit = [DateTime]::UtcNow.AddSeconds(8)
        while ([TabDisplayProbe]::GetForegroundWindow() -eq $foreground -and [DateTime]::UtcNow -lt $limit) {
            Start-Sleep -Milliseconds 100
        }
        Assert-True ([TabDisplayProbe]::GetForegroundWindow() -ne $foreground) 'The location consent dialog did not close.'
    }
    Assert-True ([TabDisplayProbe]::SetWindowPos($handle,[IntPtr](-1),0,0,0,0,0x0043)) 'Cannot make the candidate visible on the runner.'
    Activate-TestWindow -Window $window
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
        $got = if ($null -ne $hitButton) { $hitButton.Current.AutomationId } else { $hit.Current.ControlType.ProgrammaticName }
        $point = [TabDisplayProbe+Point]::new()
        $point.X = $x
        $point.Y = $y
        $owner = 0u
        [void][TabDisplayProbe]::GetWindowThreadProcessId([TabDisplayProbe]::WindowFromPoint($point),[ref]$owner)
        Write-Output "Tab $name bounds $box; padding $x,$y; UIA hit $got; native owner $([TabDisplayProbe]::Owner([TabDisplayProbe]::WindowFromPoint($point))); native window belongs to product: $($owner -eq $process.Id)"
        Assert-True ($owner -eq $process.Id -and $x -ge $workArea.Left -and $x -lt $workArea.Right -and $y -ge $workArea.Top -and $y -lt $workArea.Bottom) "Tab padding is not on the visible product window: $id"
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
        $records += [pscustomobject]@{tab=$name; firstClick=$true; pointOwnerVerified=$true; accessibilityHit=$got; visibleHeading=$heading; nativeWidth=$box.Width; nativeHeight=$box.Height}
    }
    [pscustomobject]@{assemblySHA256=(Get-FileHash $assembly).Hash; fileTabs=$records} | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $EvidenceDir 'tabs.json')
    if ($LayoutDir) { Save-ReleaseDesktopLayout $window $process $LayoutDir $assembly }
} finally {
    if (-not $process.HasExited) {
        [void]$process.CloseMainWindow()
        if (-not $process.WaitForExit(10000)) { $process.Kill(); $process.WaitForExit() }
    }
    $process.Dispose()
}
