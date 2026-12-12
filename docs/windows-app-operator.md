# Windows app operator IPC

Development implementation: public CLI 0.3.3. Native Windows acceptance is pending.
The Core diagnostic CLI remains 0.1.1 and does not provide this command family.

The public CLI selects the running `Skybridge.WinClient.exe`, then addresses
`\\.\pipe\SkyBridge.OperatorControl.v1.<PID>`. It verifies the actual pipe server
PID before sending a request. Ambiguous process discovery requires `--pid`;
process discovery alone does not establish an available operator endpoint.

```powershell
skybridge app instances --json
skybridge app --pid <pid> status --json
skybridge app --pid <pid> settings --json
skybridge app --pid <pid> settings set appearance.mode dark --json
skybridge app --pid <pid> remote-desktop interfaces --json
skybridge app --pid <pid> remote-desktop start --interface-ref <ref> --json
skybridge app --pid <pid> remote-desktop stop --generation <generation> --json
```

`MainWindow` owns the server, existing SettingsService and existing
WindowsDeviceWorkspace. Operator commands dispatch to the window thread; they
do not create a second runtime, trust store or request-file consumer. Starting
a host still requires an existing trusted controller and the actual selected
network. Incoming sessions retain the product's local approval and input-owner
rules. Stop closes the selected host generation and all of its sessions after
real resource cleanup. It is not a per-session disconnect command.

Only `appearance.mode` (`system`, `light`, `dark`) is currently writable. The
handler observes the window's RequestedTheme, saves through the existing
SettingsService and independently reloads its store. The client then requests
another settings snapshot. A successful setter response alone is insufficient.
The existing debounce writer is serialized with explicit save/readback so an
older queued save cannot overwrite the confirmed value.

Video settings are not advertised as implemented. The current video settings
properties have no live capture effect. Actual FPS/size changes belong to the
authenticated viewer/host configuration transaction and require a separate
acknowledged reconfiguration implementation. Host start succeeds only for a
confirmed enabled listener; it is not approval, first-frame or media proof.

## File recipients and verified delivery

Open the Windows app, sign in, and connect the receiver. In the folder containing
the running client, use PowerShell to list its current file recipients. Replace
`1234` with the process ID of the selected SkyBridge window.

```powershell
.\Invoke-SkyBridgeFile.ps1 -Action recipients -AppPid 1234 -Json
.\Invoke-SkyBridgeFile.ps1 -Action send -AppPid 1234 -To '<device_ref>' -Path '.\report.pdf' -TimeoutSeconds 600 -Json
```

Choose the exact `device_ref` returned for the desired connection. Each
`file-` reference binds the live route generation, device identity and signer.
Network and USB routes require authenticated receiver approval support. A
WebRTC route requires a confirmed comparison in a live room. Reconnects and
changes of file route require a fresh selection. The command sends one regular
local file and leaves the window's chosen files untouched.

The command exits successfully only after the receiver confirms delivery and
the client verifies the selected byte count and SHA-256. The delivery result
includes the transfer ID and digest. If the final receipt is missing, check
the receiver before trying again. The receiver decides whether to accept.

The bundled script uses `SkyBridge.OperatorControl.v1.<PID>.Files` with the
same local pipe controls as the short commands below. It checks the application
PID, Windows user SID and access rules before writing. Keeping this command
channel separate lets the existing app client read status or stop a desktop
while a transfer waits for approval. The original status schema stays intact.

Each request uses the existing version 1 envelope. `crossnet.file.recipients`
takes an empty parameter object. `crossnet.file.send` takes exactly `device_ref`,
`path` and `timeout_seconds` (1 through 3600). The channel accepts one active
request and withdraws the transfer on client disconnect or app shutdown.

## Wire and failure contract

One NDJSON request/response per connection; protocol `skybridge-app-control/1`,
UUID request ID, explicit method and exact parameter object. Frames are bounded
to 64 KiB. Each mutation requires an installed-app capability preflight and
independent result readback. Failed commands emit structured stderr JSON and
exit nonzero. Requests that may already have been written are never retried.

The client has one 30-second command deadline. The server retains execution
ownership until actual mutation/cancellation cleanup completes, even when the
client has stopped waiting. Cancelling a queued dispatcher action prevents it
from later mutating the app. App shutdown stops admission and awaits the same
execution owner before disposing runtime resources. An unconfirmed mutation
requires a fresh status read; timeout does not prove rollback.

The Windows pipe has an explicit current-user SID ACL, first-instance ownership,
non-inherited handle and `PIPE_REJECT_REMOTE_CLIENTS`. The native pipe flag is
necessary because an authenticated SMB client must not acquire local operator
access. The client retains Tokio's identification-only security level.
See [Microsoft CreateNamedPipe](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createnamedpipea)
and [Tokio ClientOptions](https://docs.rs/tokio/1.53.1/tokio/net/windows/named_pipe/struct.ClientOptions.html).

The .NET contract-test client verifies the Windows pipe's owner against
`WindowsIdentity.User` and checks its explicit single-user ACL before writing a
request. .NET 10's `PipeOptions.CurrentUserOnly` client instead compares with
`WindowsIdentity.Owner`, which can be an administrator group rather than the
actual user ([runtime issue](https://github.com/dotnet/runtime/issues/123903)).
The Unix test client retains `CurrentUserOnly`. This test-client correction does
not change the product server's ACL, local-only flag or the public CLI's PID
verification and identification-only security level.

## Acceptance status

On 2026-10-18, the complete Debug `win-x64` WinUI application built successfully
on the native Windows CI runner at `03dadc9627fafffdcf7864dca2f483402390e931`.
Core and FLAC compiled, the upstream libFLAC test passed, and notification
signature and shader validation completed. The contract executable also built;
its run stopped at the .NET test-client owner mismatch described above. This
closes the native compilation observation for that commit, not interactive
startup, CLI-to-App acceptance, device audio playback or release admission.
The [run and retained build receipts](https://github.com/billlza/Skybridge-Compass-Windows/actions/runs/39123244349)
preserve the successful build and the failed contract execution separately.

On 2026-09-13, SSH access to the Windows workstation was verified using its
existing pinned key. A new source snapshot was staged separately from the
installed app. Its first native App build was blocked before managed App
compilation: Code Integrity event 3077 rejected the `serde_core` build script
with OS error 4551. No usable code-signing certificate was found in the current
user's certificate store. The security policy was not changed and the native
target was not skipped. Therefore this document describes implemented source,
not a validated Windows release or proven live App control.

Remaining acceptance: workstation code-integrity admission, real CLI-to-App named-pipe exchange,
wrong-owner/remote-client rejection, setting mutation and independent UI/store
readback with restoration, host start/stop with unchanged identity/trust data,
stale-generation refusal, and shutdown/cancellation on the Windows desktop.
