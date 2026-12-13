param(
    [Parameter(Mandatory)][string]$ClientPath,
    [Parameter(Mandatory)][string]$Directory,
    [string]$MonitorReport,
    [string]$LanguageReport,
    [string]$NavigationReport,
    [string]$IdleReference,
    [switch]$HistoryCounterexample
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../windows-ui-automation-helpers.ps1')
Add-Type -AssemblyName WindowsBase
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DesktopCaptureWindow {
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

$pages = [ordered]@{dashboard='Dashboard';devices='DeviceDiscovery';usb='UsbManagement';transfers='FileTransfer';remote='RemoteDesktop';monitoring='SystemMonitor';settings='Settings'}
$categories = [ordered]@{general='General';network='Network';device='Devices';transfers='FileTransfer';remote='RemoteDesktop';monitoring='SystemMonitor';security='Permissions';advanced='Advanced'}
$ids = @{
    dashboard=@('Online Devices','Active Sessions','Transfer Tasks','System Status')
    devices=@('AccountDevices','LocalScan','Qr','Cloud','Code')
    usb=@('MFi Certified','Android Devices','Storage Devices','Total Devices')
    monitoring=@('CPU','Memory','Disk','Bandwidth','GPU','Thermal')
}
$listItem = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)
function Get-Rect($Element, $Frame, $DpiScale) {
    if ($null -eq $Element) { return }
    $rect = $Element.Current.BoundingRectangle
    if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { return }
    @((($rect.Left - $Frame.Left) / $DpiScale); (($rect.Top - $Frame.Top) / $DpiScale); ($rect.Width / $DpiScale); ($rect.Height / $DpiScale))
}
function Save-Scene($Window, $ClientProcess, $Folder, $Feature, $Scene, $Category) {
    [void](Assert-SelectedFeature -Window $Window -FeatureId $Feature)
    Set-WorkspaceScrollPercent -Window $Window -VerticalPercent 0
    $shell = [NativeMethods]::OwnedRoot([IntPtr]$Window.Current.NativeWindowHandle, $ClientProcess.Id)
    $dpi = [NativeMethods]::GetDpiForWindow($shell)
    $frame = $Window.Current.BoundingRectangle
    $controls = [ordered]@{}
    if ($Scene -in @('dashboard','transfers')) {
        $controls.headerIp = 'Skybridge.TopBar.IP.Pill'
        $controls.headerSpeed = 'Skybridge.TopBar.Speed.Pill'
        $controls.headerLatency = 'Skybridge.TopBar.Latency.Pill'
        $controls.headerConnection = 'Skybridge.TopBar.ConnectionStatus'
        $controls.headerBell = 'WorkspaceAction.TopBarActions.Notifications'
        $controls.headerTheme = 'WorkspaceAction.TopBarActions.Theme'
    }
    switch ($Scene) {
        { $_ -in @('dashboard','usb','monitoring') } {
            for ($i=0; $i -lt $ids[$Scene].Count; $i++) { $controls["metric$i"] = $ids[$Scene][$i] }
            if ($Scene -eq 'usb') {
                $controls.title = 'Skybridge.Usb.Title'
                $certification = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Usb.Value.MFi Certified' -TimeoutSeconds 8
                Assert-True ($certification.Current.Name -eq [string][char]0x2014) 'Windows inventory cannot infer MFi certification from an Apple USB identifier.'
            }
            if ($Scene -eq 'monitoring') {
                $controls.title = 'Skybridge.SystemMonitor.Heading'
                $controls.diagnostics = 'Skybridge.SystemMonitor.DiagnosticsHeading'
            }
        }
        { $_ -in @('devices','devices-code','devices-qr') } {
            for ($i=0; $i -lt 5; $i++) { $controls["mode$i"] = 'Skybridge.DeviceDiscovery.Mode.'+$ids.devices[$i] }
        }
        'transfers' {
            $controls.tab0='Skybridge.FileTransfer.Tab.Transfer'; $controls.tab1='Skybridge.FileTransfer.Tab.History'
            $controls.drop='Skybridge.FileTransfer.DropZone'; $controls.dropSymbol='Skybridge.FileTransfer.DropSymbol'
        }
        'remote' {
            [void](Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.RemoteDesktop.NoActiveSessions')
            $controls.active='Skybridge.RemoteDesktop.PrimaryHeading'; $controls.preview='Skybridge.RemoteDesktop.PreviewHeading'
        }
    }
    if ($Scene -eq 'devices') {
        $controls.scanTitle='Skybridge.Discovery.ScanHeading'
        $controls.myDevice='Skybridge.Discovery.ThisDeviceHeading'
    } elseif ($Scene -eq 'transfers') {
        $controls.statusHeading='Skybridge.FileTransfer.StatusHeading'
        $controls.recipientHeading='Skybridge.FileTransfer.RecipientHeading'
    } elseif ($Scene -eq 'remote') {
        $controls.emptyHeading='Skybridge.RemoteDesktop.EmptyHeading'
    }
    $selected = -1
    $bounds = [ordered]@{}
    if ($Feature -eq 'Settings') {
        $nav = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Settings.TabNav' -TimeoutSeconds 8
        $items = @($nav.FindAll([System.Windows.Automation.TreeScope]::Children,$listItem))
        Assert-True ($items.Count -eq 8) "Expected eight native settings items for $Scene."
        for ($i=0; $i -lt $items.Count; $i++) {
            $bounds["category$i"] = @(Get-Rect $items[$i] $frame ($dpi/96.0))
            if ($items[$i].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
                Assert-True ($selected -eq -1) "Multiple selected settings in $Scene."
                $selected = $i
            }
        }
        $controls.toolbarTitle = 'Skybridge.Settings.ToolbarTitle'
        $controls.navigationHeading = 'Skybridge.Settings.CategoryHeading'
        $controls.firstGroup = 'Skybridge.Settings.FirstGroup.'+$categories[$Category]
    }
    $navigation = Get-NavigationItemByFeatureId -Window $Window -FeatureId $Feature
    $bounds.selectedNavigation = @(Get-Rect $navigation.Item $frame ($dpi/96.0))
    $railKeys = if ($Scene -in @('devices','devices-code','devices-qr')) { @('mode0','mode1','mode2','mode3','mode4') } elseif ($Scene -eq 'transfers') { @('tab0','tab1') } else { @() }
    $railStatus = ''
    # Wait for real content and the renderer's present acknowledgment. Only observations are repeated.
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        foreach ($key in $controls.Keys) {
            $element = Find-ByAutomationId -Root $Window -AutomationId $controls[$key]
            $bounds[$key] = @(Get-Rect $element $frame ($dpi/96.0))
        }
        if ($railKeys) {
            $states = @($railKeys | ForEach-Object {
                $tab = Find-ByAutomationId -Root $Window -AutomationId $controls[$_]
                if ($null -eq $tab) { 'missing' } else { [string]$tab.Current.ItemStatus }
            } | Select-Object -Unique)
            $railStatus = $states -join ','
        }
        $missing = @($controls.Keys | Where-Object { $_ -ne 'diagnostics' -and $bounds[$_].Count -ne 4 })
        if (!$missing.Count -and (!$railKeys -or $railStatus -eq 'refracted')) { break }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    $point = [DesktopCaptureWindow+Point]::new()
    $point.X=[int]($frame.Left+$frame.Width/2); $point.Y=[int]($frame.Top+$frame.Height/3)
    $owner = 0u
    [void][DesktopCaptureWindow]::GetWindowThreadProcessId([DesktopCaptureWindow]::WindowFromPoint($point),[ref]$owner)
    Assert-True ($owner -eq $ClientProcess.Id) "Another window covers $Scene."
    $path = Join-Path $Folder "$Scene.png"
    $shot = Save-WindowScreenshot -Window $Window -Path $path
    Assert-True ($shot.width -eq [int]$frame.Width -and $shot.height -eq [int]$frame.Height) "Frame dimensions differ for $Scene."
    $appearance = Find-ByAutomationId -Root $Window -AutomationId 'WorkspaceAction.TopBarActions.Theme'
    $observation = [ordered]@{scene=$Scene;feature=$Feature;selectedCategory=$selected;dpi=$dpi;frame=@($shot.width,$shot.height);bounds=$bounds;rail=$railStatus;theme=$appearance.Current.ItemStatus;sha256=(Get-FileHash $path).Hash.ToLowerInvariant()}
    $groups = switch ($Scene) {
        'devices'   { 'Skybridge.Discovery.ScanToolbar' }
        'transfers' { 'Skybridge.FileTransfer.DropPickers'; 'Skybridge.FileTransfer.QuickPickers' }
        'remote'    { 'Skybridge.RemoteDesktop.SessionChoices'; 'Skybridge.RemoteDesktop.PreviewChoices' }
    }
    if ($groups) {
        $observation.actionRows = [ordered]@{}
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)
        foreach ($group in $groups) {
            $hostRow = Find-ByAutomationId -Root $Window -AutomationId $group
            Assert-True ($null -ne $hostRow) "Missing workspace action group $group"
            $buttons = $hostRow.FindAll([System.Windows.Automation.TreeScope]::Descendants,$condition)
            $observation.actionRows[$group] = @($buttons | Where-Object { $_.Current.AutomationId -like 'WorkspaceAction.*' } | ForEach-Object {
                @{id=$_.Current.AutomationId; named=![string]::IsNullOrWhiteSpace($_.Current.Name); rect=@(Get-Rect $_ $frame ($dpi/96.0))}
            })
        }
    }
    $observation | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $Folder "$Scene.json")
    Write-Host "Captured $Scene; missing landmarks [$($missing -join ',')]; glass '$railStatus'."
}
function Get-OnscreenElement($Window, $Id) {
    $element = Find-ByAutomationId -Root $Window -AutomationId $Id
    if ($null -eq $element -or $element.Current.IsOffscreen) { return }
    $r=$element.Current.BoundingRectangle; $f=$Window.Current.BoundingRectangle
    if (!$r.IsEmpty -and $r.Width -gt 0 -and $r.Height -gt 0 -and $r.Top -ge $f.Top -and $r.Bottom -le $f.Bottom) { return $element }
}

function Test-AccessibleLanguage($Window, $ClientProcess, $Language) {
    $expected = @{'zh-Hans'='界面语言';'ja'='表示言語';'en-US'='UI Language'}
    $locale = $Language
    if ($Language -ceq 'system') {
        $locale = switch ([Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName) {
            'en' { 'en-US' }
            'ja' { 'ja' }
            'zh' { 'zh-Hans' }
            default { throw 'The follow-system control requires a runner with a supported display language.' }
        }
    }
    $box = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Settings.Language' -TimeoutSeconds 8
    $state = $box.Current
    Assert-True ($state.ProcessId -eq $ClientProcess.Id -and $state.ControlType -eq [System.Windows.Automation.ControlType]::ComboBox) 'Incorrect language picker.'
    Assert-True ($state.IsEnabled -and !$state.IsOffscreen -and $state.IsKeyboardFocusable) 'The language picker is inaccessible.'
    Assert-True ($state.Name -ceq $expected[$locale]) "Wrong language picker name in $Language. Read '$($state.Name)'."
    $label = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Settings.CacheSize' -TimeoutSeconds 8
    $template = @{'zh-Hans'='当前缓存占用 {0}';'ja'='キャッシュ使用量は {0} です';'en-US'='Current cache size is {0}'}
    $pattern = '^' + [regex]::Escape($template[$locale]).Replace('\{0}', '[0-9]+(?:\.[0-9]+)? (?:B|KB|MB|GB|TB)') + '$'
    $limit = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $cache = $label.Current.Name
        if ($cache -cmatch $pattern) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $limit)
    Assert-True ($cache -cmatch $pattern) "The cache measurement did not appear in $locale. Read '$cache'."
    $box.SetFocus()
    $limit = [DateTime]::UtcNow.AddSeconds(4)
    while (!$box.Current.HasKeyboardFocus -and [DateTime]::UtcNow -lt $limit) { Start-Sleep -Milliseconds 60 }
    Assert-True $box.Current.HasKeyboardFocus "The language picker did not receive keyboard focus in $Language."
    return [ordered]@{language=$Language;display=$locale;name=$state.Name;focus=$box.Current.HasKeyboardFocus;cache=$cache}
}

function Test-MonitorScroll($Window, $ClientProcess, $Folder) {
    $heroId='Skybridge.SystemMonitor.Heading'
    $detailId='Skybridge.SystemMonitor.DiagnosticsHeading'
    $actionId='WorkspaceAction.QuantumDiagnosticsHeader.RunDiagnostics'
    $hero=Get-OnscreenElement $Window $heroId
    Assert-True ($null -ne $hero) 'The live snapshot did not open at the top of the monitor.'
    $initialY=$hero.Current.BoundingRectangle.Top
    $initialDetail=Get-OnscreenElement $Window $detailId
    $frame=$Window.Current.BoundingRectangle
    $point=[DesktopCaptureWindow+Point]::new()
    $point.X=[int]($frame.Left + $frame.Width*0.65); $point.Y=[int]($frame.Top + $frame.Height*0.60)
    $owner=0u
    [void][DesktopCaptureWindow]::GetWindowThreadProcessId([DesktopCaptureWindow]::WindowFromPoint($point),[ref]$owner)
    Assert-True ($owner -eq $ClientProcess.Id) 'Monitor scroll input would land outside the product.'
    Assert-True ([NativeMethods]::SetCursorPos($point.X,$point.Y)) 'Could not place the pointer over the monitor.'
    $revealed=$false
    $actionSeen=$false
    $steps=0
    for (; $steps -lt 48; ) {
        [NativeMethods]::MouseEvent(0x0800,0,0,-120,[UIntPtr]::Zero)
        $steps++
        Start-Sleep -Milliseconds 110
        $detail=Get-OnscreenElement $Window $detailId
        $action=Get-OnscreenElement $Window $actionId
        if ($null -ne $detail -and $null -ne $action) {
            $revealed=$true; $actionSeen=$true
            [void](Save-WindowScreenshot -Window $Window -Path (Join-Path $Folder 'monitor-diagnostics.png'))
            break
        }
    }
    # Return through the same user-visible scroll path. Verify the same heading and initial Y.
    $restored=$false
    for ($i=0; $i -lt ($steps+8); $i++) {
        [NativeMethods]::MouseEvent(0x0800,0,0,120,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 90
        $hero=Get-OnscreenElement $Window $heroId
        if ($null -ne $hero -and [Math]::Abs($hero.Current.BoundingRectangle.Top-$initialY) -le 1) { $restored=$true; break }
    }
    @{initiallyVisible=($null -ne $initialDetail); revealed=$revealed; actionVisible=$actionSeen; wheelNotches=$steps; restored=$restored} |
        ConvertTo-Json | Set-Content (Join-Path $Folder 'monitor-scroll.json')
}

# A fresh profile owns no receiving listener. Both built-in entry points
# must explain that state without manufacturing a route or opening a port.
function Test-LanShareWithoutListener($Window, $Surface) {
    $entry = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId "Skybridge.LanShare.$Surface"
    Assert-True ($entry.Current.IsEnabled -and ![string]::IsNullOrWhiteSpace($entry.Current.Name)) "Missing accessible LAN action on $Surface."
    $entry.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $refresh = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.LanShare.Refresh' -TimeoutSeconds 10
    foreach ($phase in 'open','refresh') {
        if ($phase -eq 'refresh') { $refresh.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        $status = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.LanShare.Status'
        $button = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.LanShare.Copy'
        $preview = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.LanShare.Image'
        Assert-True ($status.Current.Name -match '接收|reception|受信') "The LAN owner did not explain how to enable reception on $Surface during $phase."
        Assert-True (!$button.Current.IsEnabled -and ($null -eq $preview -or $preview.Current.IsOffscreen)) 'A stopped listener exposed a copy action or a code.'
    }
    $refresh.SetFocus()
    $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
    Assert-True ($focus.Current.ProcessId -eq $Window.Current.ProcessId) 'Cannot dismiss a foreign LAN dialog.'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    do {
        $sheet = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.LanShare.Refresh'
        if ($null -eq $sheet -or $sheet.Current.IsOffscreen) { break }
        Start-Sleep -Milliseconds 80
    } until ([DateTime]::UtcNow -ge $deadline)
    Assert-True ($null -eq $sheet -or $sheet.Current.IsOffscreen) 'LAN share dialog did not close.'
    Write-Host "LAN share $Surface verified without a listener, including refresh and disabled copy."
}

# No audio endpoint, account or USB hardware is assumed on the runner.
# Select the real cable option and confirm that this alone grants nothing.
function Test-UsbAudioChoice($Window) {
    $section = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.Audio.Reception'
    $panel = $section.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $panel.Expand()
    $box = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.Audio.Network'
    $menu = $box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $menu.Expand()
    $item = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Audio.UsbOnly' -TimeoutSeconds 8
    Assert-True ($item.Current.IsEnabled -and $item.Current.Name -match 'USB') 'Verified USB must be available before network enumeration.'
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($menu.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $menu.Collapse() }
    $status = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Audio.ReceiveStatus' -TimeoutSeconds 6
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    while ($status.Current.Name -notmatch 'USB' -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 80 }
    Assert-True ($status.Current.Name -match 'USB') 'USB selection did not reach the audio reception controller.'
    foreach ($id in 'EnableReception','StopReception','CopyConnectionInfo') {
        $button = Wait-ForElementByAutomationId -Root $Window -AutomationId "Skybridge.Audio.$id" -TimeoutSeconds 6
        Assert-True (!$button.Current.IsEnabled) "USB selection alone unexpectedly enabled $id."
    }
    $panel.Collapse()
    Write-Host 'USB audio selected before network enumeration, signed-out controls inactive.'
}

function Test-DiscoveryPanels($Window, $ClientProcess, $Folder) {
    $railId = 'Skybridge.DeviceDiscovery.Mode.Code'
    $rail = Assert-VisibleByAutomationId -Root $Window -AutomationId $railId
    $top = $rail.Current.BoundingRectangle.Top
    Set-WorkspaceScrollPercent -Window $Window -VerticalPercent 100
    $scroll = (Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.Workspace.ScrollViewer').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    Assert-True ($scroll.Current.VerticalScrollPercent -ge 90) 'Local Scan did not reach the end of its content.'
    $rail = Get-OnscreenElement $Window $railId
    Assert-True ($null -ne $rail -and [Math]::Abs($rail.Current.BoundingRectangle.Top - $top) -le 1) 'The discovery mode picker scrolled away with the page body.'
    $rail.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $join = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.CrossNetwork.CodeInput'
    $hostButton = Assert-VisibleByAutomationId -Root $Window -AutomationId 'WorkspaceAction.CrossNetworkCodePrimary.GenerateCode'
    Assert-True ($hostButton.Current.BoundingRectangle.Right -le $join.Current.BoundingRectangle.Left) 'The invitation issuer and joiner must occupy distinct left and right columns.'
    foreach ($hiddenId in 'WorkspaceAction.CrossNetworkQr.GenerateQrCode','WorkspaceAction.DeviceDiscoveryScan.ManualConnect') {
        $hidden = Find-ByAutomationId -Root $Window -AutomationId $hiddenId
        Assert-True ($null -eq $hidden -or $hidden.Current.IsOffscreen) "An unrelated action is visible in the code page: $hiddenId."
    }
    Save-Scene $Window $ClientProcess $Folder 'DeviceDiscovery' 'devices-code'
    $qr = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.DeviceDiscovery.Mode.Qr'
    $qr.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Assert-VisibleByAutomationId -Root $Window -AutomationId 'WorkspaceAction.CrossNetworkQr.GenerateQrCode')
    $hidden = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.CrossNetwork.CodeInput'
    Assert-True ($null -eq $hidden -or $hidden.Current.IsOffscreen) 'The code entry remains on the QR page.'
    Save-Scene $Window $ClientProcess $Folder 'DeviceDiscovery' 'devices-qr'
    Test-LanShareWithoutListener $Window 'Qr'
    $local = Assert-VisibleByAutomationId -Root $Window -AutomationId 'Skybridge.DeviceDiscovery.Mode.LocalScan'
    $local.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Assert-VisibleByAutomationId -Root $Window -AutomationId 'WorkspaceAction.DeviceDiscoveryScan.ManualConnect')
    Test-LanShareWithoutListener $Window 'Nearby'
    Test-UsbAudioChoice $Window
}

# Exercise the shipped manual picker through UIA. No host credentials or
# product account are injected and the action never submits a connection.
function Test-AdvancedConnectionForm($Window) {
    Activate-TestWindow -Window $Window
    Select-Feature -Window $Window -FeatureId 'RemoteDesktop' -AnchorAutomationId 'Skybridge.RemoteDesktop.PrimaryHeading'
    # The command catalog replaces its item containers as the workspace changes.
    # Read readiness on the button currently in the session row, not a detached UIA peer.
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $row = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.RemoteDesktop.SessionChoices'
        $action = if ($null -ne $row) { Find-ByAutomationId -Root $row -AutomationId 'WorkspaceAction.RemoteDesktop.AdvancedConnect' }
        if ($null -ne $action -and $action.Current.IsOffscreen) { Try-ScrollIntoView -Element $action }
        $ready = $null -ne $action -and $action.Current.IsEnabled -and !$action.Current.IsOffscreen
        if (!$ready) { Start-Sleep -Milliseconds 80 }
    } until ($ready -or [DateTime]::UtcNow -ge $deadline)
    Assert-True ($null -ne $action) 'Missing native advanced action in the current session row.'
    Assert-True $action.Current.IsEnabled 'The native advanced picker needs no preselected SkyBridge peer.'
    Assert-True (!$action.Current.IsOffscreen) 'Cannot reach the native advanced picker in the current window.'
    Invoke-OrClickElement -Element $action
    $protocol = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Protocol' -TimeoutSeconds 10
    $address = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Address'
    $port = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Port'
    $portValue = $port.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    Assert-True ($portValue.Current.Value -ceq '3389') 'RDP did not start with port 3389.'
    foreach ($expected in '5900','22','camera') {
        $protocol.SetFocus()
        $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
        Assert-True ($focus.Current.ProcessId -eq $Window.Current.ProcessId -and $focus.Current.AutomationId -eq 'Skybridge.Advanced.Protocol') 'The connection protocol selector did not acquire focus.'
        [System.Windows.Forms.SendKeys]::SendWait('{DOWN}')
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        do {
            $port = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Port'
            if ($expected -eq 'camera') {
                $name = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Name'
                $ready = $null -ne $name -and !$name.Current.IsOffscreen -and ($null -eq $port -or $port.Current.IsOffscreen)
            } else {
                $ready = $null -ne $port -and $port.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq $expected
            }
            if (!$ready) { Start-Sleep -Milliseconds 80 }
        } until ($ready -or [DateTime]::UtcNow -ge $deadline)
        Assert-True $ready "Manual protocol did not switch to $expected."
        if ($expected -eq '5900') {
            $vncNotice = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Consent' -TimeoutSeconds 6
            $vncToggle = $vncNotice.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            Assert-True ($vncToggle.Current.ToggleState -eq 'Off') 'VNC consent was initially enabled.'
            $vncToggle.Toggle()
            Assert-True ($vncToggle.Current.ToggleState -eq 'On') 'Could not confirm the VNC notice.'
            $vncPort = $port.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            $vncPort.SetValue('5901')
            Assert-True ($vncPort.Current.Value -ceq '5901' -and $vncToggle.Current.ToggleState -eq 'Off') 'Consent persisted across VNC ports.'
        }
    }
    $value = $address.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue('rtsp://192.168.1.20/live')
    $consent = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Consent' -TimeoutSeconds 6
    $toggle = $consent.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Assert-True ($toggle.Current.ToggleState -eq 'Off') 'Plain RTSP consent was initially enabled.'
    $toggle.Toggle()
    Assert-True ($toggle.Current.ToggleState -eq 'On') 'Could not confirm the RTSP notice.'
    $value.SetValue('rtsp://192.168.1.21/other')
    Assert-True ($value.Current.Value -ceq 'rtsp://192.168.1.21/other') 'Camera address edit was not applied.'
    Assert-True ($toggle.Current.ToggleState -eq 'Off') 'Consent persisted across camera endpoints.'
    $address.SetFocus()
    $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
    Assert-True ($focus.Current.ProcessId -eq $Window.Current.ProcessId) 'Cannot dismiss a foreign dialog.'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $dialog = Find-ByAutomationId -Root $Window -AutomationId 'Skybridge.Advanced.Protocol'
        if ($null -eq $dialog -or $dialog.Current.IsOffscreen) { break }
        Start-Sleep -Milliseconds 80
    } until ([DateTime]::UtcNow -ge $deadline)
    Assert-True ($null -eq $dialog -or $dialog.Current.IsOffscreen) 'Remote connection form did not close.'
    Write-Output 'Advanced connection form passed: RDP VNC SSH camera and per-endpoint consent.'
}

function Test-ConnectionCodeInput($Window) {
    $nav = Get-NavigationItemByFeatureId -Window $Window -FeatureId 'DeviceDiscovery'
    $nav.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Assert-SelectedFeature -Window $Window -FeatureId 'DeviceDiscovery')
    $tab = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.DeviceDiscovery.Mode.Code'
    $tab.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $editor = Assert-PresentAndVisibleByAutomationId -Root $Window -AutomationId 'Skybridge.CrossNetwork.CodeInput'
    $value = $editor.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $original = $value.Current.Value
    try {
        Activate-TestWindow -Window $Window
        $editor.SetFocus()
        foreach ($sample in 'ABCD2345', 'ABCDEFGH23456789') {
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            Assert-True ($focused.Current.ProcessId -eq $Window.Current.ProcessId -and $focused.Current.AutomationId -eq $editor.Current.AutomationId) 'Connection code editor did not acquire focus.'
            [System.Windows.Forms.SendKeys]::SendWait('^a')
            [System.Windows.Forms.SendKeys]::SendWait($sample)
            # SendInput can return before the receiving WinUI process handles the last key.
            # Observe that single input, requiring focus and the exact complete value.
            $delivery = [Diagnostics.Stopwatch]::StartNew()
            do {
                $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
                Assert-True ($focused.Current.ProcessId -eq $Window.Current.ProcessId -and $focused.Current.AutomationId -eq $editor.Current.AutomationId) 'Connection code editor lost focus while accepting keyboard input.'
                $observed = $value.Current.Value
                if ($observed -ceq $sample) { break }
                Start-Sleep -Milliseconds 20
            } while ($delivery.ElapsedMilliseconds -lt 2000)
            Assert-True ($observed -ceq $sample) "The native code editor received $($observed.Length) characters for the $($sample.Length)-character invitation and did not preserve its exact value."
            Write-Host "Verified all $($sample.Length) characters after $($delivery.ElapsedMilliseconds) ms."
        }
    } finally {
        $value.SetValue($original)
    }
}

# Each click builds a new MenuFlyout. A closed popup may still have an
# offscreen automation peer with exactly the same ID as the next popup.
function Wait-AppearanceSwitch($Window, [string]$Id, [bool]$Open) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$Window.Current.ProcessId),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id))
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $state = 'not observed'
    $previous = $null
    do {
        try {
            $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
                [System.Windows.Automation.TreeScope]::Descendants, $condition)
            $visible = @($all | Where-Object { !$_.Current.IsOffscreen })
            $state = "matches=$($all.Count) visible=$($visible.Count)"
            if (!$Open -and $visible.Count -eq 0) {
                if ($previous -ceq 'closed') {
                    Write-Host "Closed $Id ($state)."
                    return
                }
                $previous = 'closed'
            } elseif ($Open -and $visible.Count -eq 1) {
                $target = $visible[0]
                $rect = $target.Current.BoundingRectangle
                $enabled = $target.Current.IsEnabled
                $named = ![string]::IsNullOrWhiteSpace($target.Current.Name)
                $state += " enabled=$enabled named=$named width=$($rect.Width) height=$($rect.Height)"
                $instance = $target.GetRuntimeId() -join '.'
                if ($enabled -and $named -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $instance) {
                    if ($previous -ceq $instance) {
                        Write-Host "Opened $Id ($state)."
                        return $target
                    }
                    $previous = $instance
                } else { $previous = $null }
            } else { $previous = $null }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            $state = 'popup retired during enumeration'
            $previous = $null
        }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 8)
    throw "Appearance switch $Id did not reach open=$Open within 8 seconds ($state)."
}

function Test-AppearanceEffects($Window, $SettingsPath) {
    $nav = Get-NavigationItemByFeatureId -Window $Window -FeatureId 'FileTransfer'
    $nav.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Assert-SelectedFeature -Window $Window -FeatureId 'FileTransfer')
    $rail = 'Skybridge.FileTransfer.Tab.Transfer'
    $theme = 'WorkspaceAction.TopBarActions.Theme'
    foreach ($step in @(
        @{id='Animations'; motion=$false; glass=$true;  material='refracted'},
        @{id='GlassEffects'; motion=$false; glass=$false; material='material'},
        @{id='Animations'; motion=$true;  glass=$false; material='material'},
        @{id='GlassEffects'; motion=$true;  glass=$true;  material='refracted'}
    )) {
        Activate-TestWindow -Window $Window
        $button = Assert-VisibleByAutomationId -Root $Window -AutomationId $theme
        $target = $button.Current
        Write-Host "Opening appearance for $($step.id) enabled=$($target.IsEnabled) background=$($target.ItemStatus)."
        Assert-True ($target.IsEnabled -and ![string]::IsNullOrWhiteSpace($target.Name)) 'The visible appearance button must remain enabled and named.'
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        # WinUI hosts the flyout outside the page. Only accept this process's menu.
        $id = 'Skybridge.Appearance.' + $step.id
        $item = Wait-AppearanceSwitch $Window $id $true
        Invoke-OrClickElement -Element $item
        Wait-AppearanceSwitch $Window $id $false
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        do {
            $tab = Find-ByAutomationId -Root $Window -AutomationId $rail
            $saved = Get-Content -Raw -LiteralPath $SettingsPath | ConvertFrom-Json
            $ok = $tab -and !$tab.Current.IsOffscreen -and $tab.Current.ItemStatus -ceq $step.material -and
                $saved.PSObject.Properties.Name -contains 'EnableAnimations' -and
                $saved.PSObject.Properties.Name -contains 'EnableGlassEffects' -and
                $saved.EnableAnimations -is [bool] -and $saved.EnableAnimations -eq $step.motion -and
                $saved.EnableGlassEffects -is [bool] -and $saved.EnableGlassEffects -eq $step.glass -and
                $saved.BackgroundTheme -ceq 'custom' -and $button.Current.ItemStatus -ceq 'custom'
            if ($ok) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        Assert-True $ok "The $id choice did not reach the rendered tab and persisted profile."
        Write-Host "Appearance verified motion=$($step.motion) glass=$($step.glass) tab=$($tab.Current.ItemStatus)"
    }
}

function Test-SidebarToggle($Window, $Folder) {
    $toggle = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Skybridge.Navigation.ToggleSidebar' -TimeoutSeconds 5
    $pattern = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $metric = Wait-ForElementByAutomationId -Root $Window -AutomationId 'Online Devices' -TimeoutSeconds 5
    $open = [System.Windows.Automation.ToggleState]::On
    Assert-True ($pattern.Current.ToggleState -eq $open) 'Sidebar must initially expose its expanded state.'
    $label = $toggle.Current.Name
    $start = $metric.Current.BoundingRectangle.Left
    $toggleStart = $toggle.Current.BoundingRectangle.Left
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $pattern.Toggle()
        do {
            $collapsed = $metric.Current.BoundingRectangle.Left
            if ($start - $collapsed -gt 0.6 * ($toggleStart - $Window.Current.BoundingRectangle.Left)) { break }
            Start-Sleep -Milliseconds 16
        } while ($clock.Elapsed.TotalSeconds -lt 3)
        Assert-True ($pattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off -and $toggle.Current.Name -ne $label -and
            $start - $collapsed -gt 0.6 * ($toggleStart - $Window.Current.BoundingRectangle.Left) -and
            $toggle.Current.BoundingRectangle.Left -lt $toggleStart) 'Closing the pane must reclaim its width and leave the show control visible.'
        $closedInMs = $clock.Elapsed.TotalMilliseconds
    } finally {
        if ($pattern.Current.ToggleState -ne $open) { $pattern.Toggle() }
    }
    $clock.Restart()
    do {
        $restored = $metric.Current.BoundingRectangle.Left
        if ([Math]::Abs($start - $restored) -le 2 -and $toggle.Current.Name -eq $label) { break }
        Start-Sleep -Milliseconds 16
    } while ($clock.Elapsed.TotalSeconds -lt 3)
    Assert-True ($pattern.Current.ToggleState -eq $open -and $toggle.Current.Name -eq $label -and [Math]::Abs($start - $restored) -le 2) 'Opening the sidebar must restore the original page geometry and action.'
    @{expandedX=$start;collapsedX=$collapsed;restoredX=$restored;closedObservedMs=$closedInMs;openedObservedMs=$clock.Elapsed.TotalMilliseconds} |
        ConvertTo-Json | Set-Content (Join-Path $Folder 'sidebar-toggle.json')
}

function Test-TabPadding($Window, $ClientProcess, $Folder) {
    $results = @()
    foreach ($tab in @('History','Transfer')) {
        $id = "Skybridge.FileTransfer.Tab.$tab"
        $button = Assert-VisibleByAutomationId -Root $Window -AutomationId $id
        $box = $button.Current.BoundingRectangle
        $point = [DesktopCaptureWindow+Point]::new()
        $point.X = [int][Math]::Round($box.Left + 9)
        $point.Y = [int][Math]::Round($box.Top + $box.Height / 2)
        $owner = 0u
        [void][DesktopCaptureWindow]::GetWindowThreadProcessId([DesktopCaptureWindow]::WindowFromPoint($point),[ref]$owner)
        Assert-True ($owner -eq $ClientProcess.Id) "The physical click did not target the client: $id."
        Assert-True ([NativeMethods]::SetCursorPos($point.X,$point.Y)) "Could not position the pointer at $id."
        [NativeMethods]::MouseEvent(2,0,0,0,[UIntPtr]::Zero)
        [NativeMethods]::MouseEvent(4,0,0,0,[UIntPtr]::Zero)
        $visible = if ($tab -eq 'History') { 'Skybridge.FileTransfer.HistoryHeading' } else { 'Skybridge.FileTransfer.DropSymbol' }
        [void](Assert-VisibleByAutomationId -Root $Window -AutomationId $visible)
        $other = if ($tab -eq 'History') { 'Skybridge.FileTransfer.DropSymbol' } else { 'Skybridge.FileTransfer.HistoryHeading' }
        $inactive = Find-ByAutomationId -Root $Window -AutomationId $other
        Assert-True ($null -eq $inactive -or $inactive.Current.IsOffscreen) "The inactive pane is still shown after selecting $tab."
        $results += @{button=$id;firstClick=$true;visible=$visible;insetPixels=9}
    }
    ConvertTo-Json -InputObject $results | Set-Content (Join-Path $Folder 'tab-clicks.json')
}

if ($env:GITHUB_ACTIONS -ne 'true') { throw 'The native display capture uses a disposable GitHub Windows desktop.' }
$client = (Resolve-Path -LiteralPath $ClientPath).Path
$wallpaper = (Resolve-Path (Join-Path $PSScriptRoot 'background.png')).Path
$reference = Get-Content -Raw (Join-Path $PSScriptRoot 'signed-mac.json') | ConvertFrom-Json
$wallHash = (Get-FileHash $wallpaper).Hash.ToLowerInvariant()
Assert-True ($wallHash -ceq $reference.backgroundSHA256) 'The signed Mac capture used a different wallpaper.'
$context = [NativeMethods]::SetThreadDpiAwarenessContext([IntPtr](-4))
Assert-True ($context -ne [IntPtr]::Zero) 'Unable to measure physical screen coordinates.'
$initialBounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
$settings = Join-Path $env:LOCALAPPDATA 'SkyBridge/settings.json'
[void](New-Item -ItemType Directory -Force (Split-Path $settings))
$prior = if ([IO.File]::Exists($settings)) { ,([IO.File]::ReadAllBytes($settings)) }
$proc = $null
try {
    if ($initialBounds.Width -lt 1500 -or $initialBounds.Height -lt 890) {
        Set-DisplayResolution -Width 1600 -Height 900 -Force -ErrorAction Stop | Out-Null
    }
    $captureSettings=@{SchemaVersion=1;BackgroundTheme='custom';CustomBackgroundPath=$wallpaper;AppearanceMode='dark';EnableRealTimeWeather=$false;Language='zh-Hans'}
    if ($MonitorReport) { $captureSettings.EnableAutoRefresh=$false; $captureSettings.SystemMonitorRefreshInterval=1.0; $captureSettings.AutoScanOnStartup=$true; $captureSettings.ScanInterval=30 }
    if ($NavigationReport -or $LanguageReport) {
        $captureSettings.EnableAutoRefresh=$false
        $captureSettings.AutoScanOnStartup=$false
        $captureSettings.CloseToTray=$false
    }
    $captureSettings | ConvertTo-Json | Set-Content $settings
    $initialForeground = [DesktopCaptureWindow]::Owner([DesktopCaptureWindow]::GetForegroundWindow())
    Assert-True ($initialForeground -ne 'PickerHost/Shell_SystemDialog') 'A system picker predated this capture.'
    $proc = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -PassThru
    $window=Wait-ForMainWindow -Process $proc -TimeoutSeconds 55
    Restore-TestWindow -Window $window
    Activate-TestWindow -Window $window
    $handle=[NativeMethods]::OwnedRoot([IntPtr]$window.Current.NativeWindowHandle, $proc.Id)
    $appearance=Wait-ForElementByAutomationId -Root $window -AutomationId 'WorkspaceAction.TopBarActions.Theme' -TimeoutSeconds 15
    $limit=[DateTime]::UtcNow.AddSeconds(12)
    while ($appearance.Current.ItemStatus -ne 'custom' -and [DateTime]::UtcNow -lt $limit) { Start-Sleep -Milliseconds 120 }
    Assert-True ($appearance.Current.ItemStatus -eq 'custom') 'The product did not load the shared wallpaper.'

    $foreground = [DesktopCaptureWindow]::GetForegroundWindow()
    if ([DesktopCaptureWindow]::Owner($foreground) -eq 'PickerHost/Shell_SystemDialog') {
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
            Assert-True ([DesktopCaptureWindow]::PostMessage($foreground,0x0010,[IntPtr]::Zero,[IntPtr]::Zero)) 'The OS picker declined a normal close request.'
        }
        $limit = [DateTime]::UtcNow.AddSeconds(8)
        while ([DesktopCaptureWindow]::GetForegroundWindow() -eq $foreground -and [DateTime]::UtcNow -lt $limit) {
            Start-Sleep -Milliseconds 100
        }
        Assert-True ([DesktopCaptureWindow]::GetForegroundWindow() -ne $foreground) 'The location consent dialog did not close.'
    }
    Assert-True ([DesktopCaptureWindow]::SetWindowPos($handle,[IntPtr](-1),0,0,0,0,0x0043)) 'Cannot make the candidate visible on the runner.'

    Activate-TestWindow -Window $window
    [void](New-Item -ItemType Directory -Force $Directory)
    $assembly=Join-Path (Split-Path $client) 'Skybridge.WinClient.dll'
    if ($LanguageReport) {
        $results = @()
        $modes = @('zh-Hans','ja','en-US','system','zh-Hans')
        for ($index=0; $index -lt $modes.Count; $index++) {
            $language = $modes[$index]
            Assert-True ((Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json).Language -ceq $language) 'Unexpected saved language on restart.'
            if ($index -gt 0) {
                $proc = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -PassThru
                $window = Wait-ForMainWindow -Process $proc -TimeoutSeconds 55
                Activate-TestWindow -Window $window
            }
            Restore-TestWindow -Window $window
            Set-TestWindowLogicalSize -Window $window -Width 1280 -Height 772
            $tab = Get-NavigationItemByFeatureId -Window $window -FeatureId 'Settings'
            $tab.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            [void](Assert-SelectedFeature -Window $window -FeatureId 'Settings')
            $results += Test-AccessibleLanguage $window $proc $language
            Write-Host "Verified the localized picker and actual keyboard focus after starting in $language."
            if ($index + 1 -lt $modes.Count) {
                $next = $modes[$index+1]
                $key = if ($next -ceq 'system') { '{HOME}' } else { '{DOWN}' }
                [Windows.Forms.SendKeys]::SendWait($key)
                $limit = [DateTime]::UtcNow.AddSeconds(10)
                do {
                    Start-Sleep -Milliseconds 150
                    $saved = (Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json).Language
                } until ($saved -ceq $next -or [DateTime]::UtcNow -ge $limit)
                Assert-True ($saved -ceq $next) "The keyboard choice from $language to $next was not persisted (read $saved)."
            }
            if (!$proc.CloseMainWindow() -or !$proc.WaitForExit(12000) -or $proc.ExitCode -ne 0) {
                throw "The settings client did not exit cleanly after checking $language."
            }
            $proc.Dispose()
            $proc = $null
        }
        @{schema=1;commit=$env:GITHUB_SHA;assemblySHA256=(Get-FileHash $assembly).Hash.ToLowerInvariant();observations=$results} |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $LanguageReport
        return
    }
    if ($NavigationReport) {
        Restore-TestWindow -Window $window
        Set-TestWindowLogicalSize -Window $window -Width 1280 -Height 772
        & (Join-Path $PSScriptRoot 'navigation.ps1') -Window $window -Client $proc -Report $NavigationReport -IdleReference $IdleReference
        if (!$proc.CloseMainWindow() -or !$proc.WaitForExit(12000) -or $proc.ExitCode -ne 0) {
            throw 'The navigation client did not exit cleanly.'
        }
        return
    }
    if ($MonitorReport) {
        Restore-TestWindow -Window $window
        Set-TestWindowLogicalSize -Window $window -Width 1280 -Height 772
        & (Join-Path $PSScriptRoot '../measure-windows-monitor.ps1') -ProcessId $proc.Id -OutputPath $MonitorReport -VerifyTransitions
        return
    }
    $bundle = Split-Path $client
    $assets = @(Get-ChildItem -LiteralPath $bundle -Recurse -File | Where-Object {
        $_.Name -in @('Skybridge.WinClient.dll','Skybridge.WinClient.pri','MainWindow.xbf')
    } | Sort-Object FullName | ForEach-Object { ([IO.Path]::GetRelativePath($bundle,$_.FullName)) + '=' + (Get-FileHash $_.FullName).Hash })
    Assert-True ($assets.Count -ge 2) 'Missing native Windows UI resources.'
    $bundleDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($assets -join "\n")))).ToLowerInvariant()
    @{bundleSHA256=$bundleDigest;assemblySHA256=(Get-FileHash $assembly).Hash.ToLowerInvariant();backgroundSHA256=$wallHash;commit=$env:GITHUB_SHA;negative=[bool]$HistoryCounterexample} | ConvertTo-Json | Set-Content (Join-Path $Directory 'product.json')
    $sizes=@(@{w=1280;h=772},@{w=1440;h=820},@{w=1024;h=680})
    if ($HistoryCounterexample) { $sizes=@($sizes[0]) }
    foreach ($size in $sizes) {
        Restore-TestWindow -Window $window
        Set-TestWindowLogicalSize -Window $window -Width $size.w -Height $size.h
        $folder=Join-Path $Directory ([string]$size.w)
        [void](New-Item -ItemType Directory -Force $folder)
        foreach ($page in $pages.GetEnumerator()) {
            if ($HistoryCounterexample -and $page.Key -ne 'transfers') { continue }
            $nav=Get-NavigationItemByFeatureId -Window $window -FeatureId $page.Value
            $nav.Item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            [void](Assert-SelectedFeature -Window $window -FeatureId $page.Value)
            if ($page.Key -ne 'settings') {
                Save-Scene $window $proc $folder $page.Value $page.Key ''
                if ($page.Key -eq 'dashboard') { Test-SidebarToggle $window $folder }
                if ($page.Key -eq 'devices') { Test-DiscoveryPanels $window $proc $folder }
                if ($page.Key -eq 'monitoring') { Test-MonitorScroll $window $proc $folder }
                if ($page.Key -eq 'transfers' -and !$HistoryCounterexample) { Test-TabPadding $window $proc $folder }
                continue
            }
            $navList=Wait-ForElementByAutomationId -Root $window -AutomationId 'Skybridge.Settings.TabNav' -TimeoutSeconds 8
            $items=@($navList.FindAll([System.Windows.Automation.TreeScope]::Children,$listItem))
            Assert-True ($items.Count -eq 8) 'Incomplete settings category list.'
            $i=0
            foreach ($category in $categories.Keys) {
                $choice=$items[$i].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
                $choice.Select()
                Assert-True $choice.Current.IsSelected "Native settings selection failed for $category."
                if ($i -eq 0) { Save-Scene $window $proc $folder 'Settings' 'settings' 'general' }
                Save-Scene $window $proc $folder 'Settings' "settings-$category" $category
                $i++
            }
        }
    }
    if (!$HistoryCounterexample) {
        Test-ConnectionCodeInput $window
        Test-AdvancedConnectionForm $window
        Test-AppearanceEffects $window $settings
    }
} finally {
    if ($null -ne $proc) {
        if (!$proc.HasExited) { [void]$proc.CloseMainWindow(); if (!$proc.WaitForExit(8000)) { $proc.Kill(); $proc.WaitForExit() } }
        $proc.Dispose()
    }
    if ($null -ne $prior) { [IO.File]::WriteAllBytes($settings,$prior) } elseif ([IO.File]::Exists($settings)) { [IO.File]::Delete($settings) }
    $actual=[Windows.Forms.Screen]::PrimaryScreen.Bounds
    if ($actual.Size -ne $initialBounds.Size) { Set-DisplayResolution -Width $initialBounds.Width -Height $initialBounds.Height -Force -ErrorAction Stop | Out-Null }
    [void][NativeMethods]::SetThreadDpiAwarenessContext($context)
}

