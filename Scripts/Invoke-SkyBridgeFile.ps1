# Local commands for the running, unpackaged Windows app.
# Use -Action recipients first. Sending always waits for receiver authorization
# and a verified receipt. Never retry a missing response automatically.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('recipients','send')][string]$Action,
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$AppPid,
    [string]$To,
    [string]$Path,
    [ValidateRange(1,3600)][int]$TimeoutSeconds = 600,
    [switch]$Json
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Run this command on the Windows desktop that owns the application.'
}
if ($Action -eq 'send') {
    if ($To -cnotmatch '\Afile-[0-9a-f]{64}\z' -or [string]::IsNullOrWhiteSpace($Path)) {
        throw 'Use -To with a current file reference and -Path with one local file.'
    }
} elseif ($PSBoundParameters.ContainsKey('To') -or $PSBoundParameters.ContainsKey('Path')) {
    throw 'Only a send command takes a recipient and path.'
}

if (-not ('SkyBridge.Files.LocalPipe' -as [type])) {
    Add-Type -Namespace SkyBridge.Files -Name LocalPipe -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverPid);
'@
}

$process = Get-Process -Id $AppPid -ErrorAction Stop
$packaged = Join-Path $PSScriptRoot 'Skybridge.WinClient.exe'
if ($process.ProcessName -ne 'Skybridge.WinClient' -or
    ((Test-Path -LiteralPath $packaged -PathType Leaf) -and $process.Path -ne $packaged)) {
    throw 'The process must be the selected SkyBridge client.'
}

function Invoke-SkyBridgeFileCommand {
    param([string]$Method, [hashtable]$Parameters, [int]$BudgetSeconds)
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SkyBridge.OperatorControl.v1.$AppPid.Files",
        [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous,
        [Security.Principal.TokenImpersonationLevel]::Identification)
    $memory = [IO.MemoryStream]::new()
    try {
        $pipe.Connect(5000)
        [uint32]$ownerPid = 0
        if (-not [SkyBridge.Files.LocalPipe]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$ownerPid) -or
            $ownerPid -ne $AppPid -or $process.HasExited) {
            throw 'The application changed before the command could be sent.'
        }
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            if ($PSVersionTable.PSEdition -eq 'Desktop') {
                $security = $pipe.GetAccessControl()
            } else {
                $security = [IO.Pipes.PipesAclExtensions]::GetAccessControl($pipe)
            }
            $sid = [Security.Principal.SecurityIdentifier]
            $rules = $security.GetAccessRules($true,$true,$sid)
            if (-not $identity.User.Equals($security.GetOwner($sid)) -or
                $rules.Count -ne 1 -or -not $identity.User.Equals($rules[0].IdentityReference) -or
                $rules[0].AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
                $rules[0].PipeAccessRights -ne [IO.Pipes.PipeAccessRights]::FullControl -or $rules[0].IsInherited) {
                throw 'The operator pipe is not private to the current user.'
            }
        } finally { $identity.Dispose() }
        $id = [guid]::NewGuid().ToString('D')
        $protocol = 'skybridge-app-control/1'
        $request = @{ protocol = $protocol; id = $id; method = $Method; params = $Parameters }
        $encoding = [Text.UTF8Encoding]::new($false,$true)
        $bytes = $encoding.GetBytes((ConvertTo-Json -InputObject $request -Depth 4 -Compress) + [char]10)
        if ($bytes.Length -gt 65537) { throw 'The file command exceeds the request limit.' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $writing = $pipe.WriteAsync($bytes,0,$bytes.Length)
        if (-not $writing.Wait(5000)) { throw 'File command write timed out.' }
        $buffer = [byte[]]::new(4096)
        do {
            $remaining = $BudgetSeconds * 1000 - [int]$clock.ElapsedMilliseconds
            if ($remaining -le 0) { throw 'The file command has no confirmed result.' }
            $reading = $pipe.ReadAsync($buffer,0,$buffer.Length)
            if (-not $reading.Wait($remaining)) { throw 'The file command has no confirmed result.' }
            $count = $reading.Result
            if ($count -eq 0 -or $memory.Length + $count -gt 65537) { throw 'Invalid application response.' }
            $newline = [Array]::IndexOf($buffer,[byte]10,0,$count)
            if ($newline -ge 0 -and $newline -ne $count - 1) { throw 'Unexpected trailing application data.' }
            $memory.Write($buffer,0,$count)
        } while ($newline -lt 0)
        $reply = ConvertFrom-Json -InputObject $encoding.GetString($memory.ToArray())
        if ($reply.protocol -cne $protocol -or $reply.id -cne $id -or $reply.success -isnot [bool]) {
            throw 'The application response does not belong to this command.'
        }
        if (-not $reply.success) {
            if ($reply.error.code -cnotmatch '\A[a-z_]{1,64}\z') { throw 'Unexpected application error.' }
            throw "SkyBridge file command failed ($($reply.error.code))."
        }
        if ($reply.result.runtime_target -cne 'windows_app_runtime') { throw 'Unexpected application runtime.' }
        return $reply.result
    } finally {
        $memory.Dispose()
        $pipe.Dispose()
    }
}

try {
    $catalog = Invoke-SkyBridgeFileCommand -Method 'crossnet.file.recipients' -Parameters @{} -BudgetSeconds 10
    $destinations = @{}
    foreach ($row in $catalog.recipients) {
        if ($row.device_ref -cnotmatch '\Afile-[0-9a-f]{64}\z' -or $destinations.ContainsKey($row.device_ref) -or
            $row.transport -cnotin @('network','usb','webrtc') -or [string]::IsNullOrWhiteSpace($row.name)) {
            throw 'The file recipient list is invalid or ambiguous.'
        }
        $destinations[$row.device_ref] = $row
    }
    if ($Action -eq 'recipients') {
        if ($Json) { ConvertTo-Json -InputObject $catalog -Depth 4 -Compress }
        elseif ($destinations.Count -eq 0) { Write-Output 'No authenticated file recipients.' }
        else { $catalog.recipients }
        return
    }
    if (-not $destinations.ContainsKey($To)) { throw 'The selected file session is no longer current.' }
    $source = Get-Item -LiteralPath $Path -Force
    if ($source -isnot [IO.FileInfo] -or $source.FullName -cnotmatch '\A[A-Za-z]:\\' -or
        ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Select one regular local source file.'
    }
    # Keep the selected file read-only across the app's verified send.
    $selected = [IO.File]::Open($source.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($selected.Length -gt 2GB) { throw 'The file exceeds the 2 GiB transfer limit.' }
        $hash = (Get-FileHash -InputStream $selected -Algorithm SHA256).Hash.ToLowerInvariant()
        $parameters = @{ device_ref = $To; path = $source.FullName; timeout_seconds = $TimeoutSeconds }
        $outcome = Invoke-SkyBridgeFileCommand -Method 'crossnet.file.send' -Parameters $parameters -BudgetSeconds ($TimeoutSeconds + 15)
        $receipt = $outcome.delivery
        $transfer = [guid]::Empty
        if ($outcome.device_ref -cne $To -or $outcome.transport -cne $destinations[$To].transport -or
            $outcome.receipt_verified -isnot [bool] -or -not $outcome.receipt_verified -or
            -not [guid]::TryParseExact($receipt.transfer_id, 'D', [ref]$transfer) -or $transfer -eq [guid]::Empty -or
            $receipt.bytes -ne $selected.Length -or $receipt.sha256 -cne $hash) {
            throw 'The file receipt did not match the selection.'
        }
    } catch {
        throw "Delivery was not confirmed. Check the receiving device before resending. $($_.Exception.Message)"
    } finally { $selected.Dispose() }
    if ($Json) { ConvertTo-Json -InputObject $outcome -Depth 4 -Compress }
    else { $receipt }
} finally { $process.Dispose() }
