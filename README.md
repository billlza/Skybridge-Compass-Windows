# SkyBridge Compass Windows

This workspace contains the native Windows client and its portable core. Source implementation, host contract checks, native Windows startup, and real-device interoperability are separate evidence states.

## Windows compatibility

Use the same x64 package on Windows 10 21H2 or newer. Standard connections use ML-DSA-65 with X-Wing or ML-KEM-768. Existing forward-secret peers retain their X25519 contribution when negotiated. Windows 11 22H2 (build 22621) and newer can additionally use Q-Periapt after native and signed-policy checks. A peer requiring only Q needs another admitted Q peer. Older hosts do not publish a Q key.

Go to **Settings → Advanced → Handshake mode** to select Automatic, Q-Periapt, X-Wing or ML-KEM-768. A specified mode limits new handshakes to that algorithm. Restart after changing the mode. An unavailable Q requirement stays saved. On an older system explicitly select a compatible mode to make new connections.

## Adjust the desktop appearance

Use the top bar's appearance menu to choose a background. **Animations** and **Glass effects** are independent. Pausing animations keeps the selected scene and still allows weather updates. Windows reduced motion takes priority over the app setting. Turning off glass removes refraction and uses a darker backing so text stays readable over a bright image.

Under **Settings → Advanced**, the background modes target 60, 30 and 15 FPS. Windows energy saver limits animation to 15 FPS. These preferences leave remote video settings unchanged. **Verbose logging** uses Debug immediately and restores your selected threshold when turned off.

## Connect from a phone on the same LAN

Sign in and start file or audio reception on the intended adapter. On the discovery page, choose **Connect to this PC** in Nearby or **Connect over LAN** in the QR tab. Scan the code with SkyBridge on the phone. You can also copy the public connection information and paste it into the phone's direct connection form. Verify the device identity on both screens.

The code contains the current IPv4 address, MAIN port, public device information and signer fingerprint. It grants no trust or account access. The sheet does not start reception. After an adapter, account or listener change, select the receiver again and refresh. An already copied address may become unreachable.

## Receive captured audio

In discovery, expand **Audio reception**, choose the adapter and playback device, and enable reception. Connect the signed-in sender on the same account. Verify the sender, playback mode and output in the approval prompt for each stream. Disable reception before switching outputs.

- **System PCM** accepts Float32 capture only when the selected Windows mix has the same sample rate and mono or stereo layout. The system can mix in other applications. The receiver buffers a second before playback. A verified shorter recording plays through its actual end.
- **Strict PCM** and original files require exclusive output. An unavailable exact format stops playback. Changing modes requires a new request.

Account verification lasts up to an hour. During a long playback the app checks membership again, first two minutes before expiry. A temporary network problem allows up to two further attempts within the existing grant. Playback stops if the grant expires or a device is revoked. Sign-in changes and new connections require fresh authorization.

The app does not change the Windows mix format or master volume. Completion means that the endpoint timeline reached the last source frame and the client released its resources. Physical output quality needs separate device testing.

## Desktop connections

When sharing the desktop, select the display on this PC. With multiple monitors, LAN approval asks which one to share. WebRTC includes the selection in the permission dialog. Each viewer keeps its own selection when you hand over control. A removed or moved display requires fresh approval.

### Nearby media receivers

Open **Settings → Devices → AirPlay** and start a search. Enable network discovery first. Automatic searching on page entry is opt-in. HomePod and other receiver filters apply to the current results. Moving away from the page cancels the search. A result is a local DNS-SD name, which can be advertised by more than one service or device. These names never grant pairing, access to a screen or media playback.

### Video and pointer settings

In **Settings → Remote Desktop**, choose the frame rate, key frame interval and low-latency mode before connecting. The viewer requests a refresh period in frames, a jitter buffer of one frame in low-latency mode or two otherwise, and the corresponding recovery policy. The Apple Silicon option is a request to a compatible host. The host still determines the encoder, performance budget and actual delivery rate.

Pointer and scroll sensitivity range from 0.1 to 5.0. Acceleration depends on movement in frame pixels. You can turn off right-click menus or wheel and trackpad scrolling while retaining normal pointer motion. These choices apply in the built-in LAN, WebRTC and VNC viewers. For a paired LAN session the client also sends the double-click count, with an interval of 200–1,000 ms. The system RDP client uses its own input settings.

The Windows frame-rate selector supports 15 through 120 FPS in steps of five. **Match frame rate** requests one key frame per second, preserving the timing of earlier Windows profiles.

### Network and sharing

After both peers approve a WebRTC session, an unexpected loss of the signaling
socket can leave the authenticated data channel running. The app records the
interruption and keeps the original peer and heartbeat deadline. An explicit
leave, server close, protocol error or interrupted pairing ends the session.

The WebRTC helper accepts the TURN addresses and temporary account supplied with
the session. A TLS relay must present a certificate valid for its own name and
trusted by the system. If a relay fails that check, fix its certificate or use
another endpoint explicitly provided by the service. Keep the packaged WebRTC
folder together when installing updates.

For a paired **LAN desktop**, enable clipboard sync in Remote Desktop settings and sign in. In the viewer, select clipboard sharing before connecting. The host must separately approve sharing when giving control. Viewing alone cannot transfer clipboard content. Each grant starts with the next copy. A handoff ends the previous grant. Turning the setting off ends a connection that requested sharing.

When the viewer and host both acknowledge desktop termination, the viewer identifies an intentional stop, withdrawal of permission or capture failure. The notice belongs to the last accepted stream on this secure connection. An older host can still share its screen without providing an end reason. A missing or unrelated notice cannot explain why a connection dropped.

New text and images can travel both ways. Keep sharing off while copying anything private. Windows sends UTF-8 text or PNG, reads single-frame PNG, JPEG and TIFF images, and treats URI lists as text. It skips file drops and clipboard privacy markers. The limit is 4 MiB per item and 16,777,216 pixels per image. Incoming writes disable [Windows history and roaming](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.clipboardcontentoptions). Other applications and devices can have their own retention settings.

For other hosts, choose the manual connection action from Remote Desktop.

- **RDP** opens the system client. Complete sign-in in the Windows window. An unverifiable server certificate stops the connection.
- **SSH** starts an interactive terminal. Check the SHA-256 fingerprint with the server operator before accepting it. A different key on a saved host stops sign-in.
- **VNC** opens an interactive viewer. Classic VNC is unencrypted. Verify the network, host and port before confirming the warning.
- **Camera** plays one H.264 stream over interleaved RTSP or RTSPS. Use a private IPv4 or unique-local IPv6 address. Enter credentials separately. Plain RTSP requires confirmation for the selected endpoint. Basic authentication requires TLS.

In a VNC or camera window, choose **Stats** to see the frame size, picture payload rate and mean frame interval. Camera sessions also show decode and pixel conversion time. These readings require two frames. They disappear after three seconds without a new picture. **Copy session information** includes only current readings.

For **USB**, pair the phone first and keep its SkyBridge app active. Select the physical cable entry and its trusted signing identity. Apple connections need a local usbmux service. Android accessory mode needs a compatible driver and explicit permission to switch modes. The verified state requires a fresh authenticated handshake. File delivery on the cable also requires a file endpoint on the same device.

A Linux device using discovery protocol v2 can identify a file recipient before it advertises a file port. Select the device, compare the pairing code when prompted, and keep reception enabled on Linux. Windows waits for the authenticated session to confirm the receiver’s port and file approval capability.

For **classic file resume**, enable reception on the receiver. Select the same source and paired recipient after an interruption. If both sides advertise support, the receiver confirms the retained prefix before transmission continues. Retry settings apply to recoverable interruptions before completion. WebRTC uses its own delivery receipt. A missing final receipt remains unconfirmed.

## Offline media preview test

The Windows media preview workflow produces a separate x64 test bundle. Extract it into a new writable folder. Run `CheckPlayback.cmd` with an audio output enabled. It opens local, silent fixtures and writes a new `preview-playback-*.log` in that folder. Playback must begin paused, advance when started, and release the file on close. The test requires no account, developer tools, network or audio driver installation.

On a system with no audio output, `CheckPlayback.cmd --no-output` exercises the unavailable-output message and file release. That result does not establish playback. The client bundle contains neither this test tool nor a virtual audio driver.

## Current entrypoints

| Area | Entry |
| --- | --- |
| Engineering and configured stack | [AGENTS.md](AGENTS.md), project manifests and lockfiles |
| Architecture and runtime ownership | [Windows architecture](docs/windows-architecture.md) |
| Product operation | [App operator](docs/windows-app-operator.md) |
| UI and interaction contract | [UI contract](docs/windows-ui-parity-contract.md), [matrix](docs/windows-ui-parity-matrix.md) |
| Transport and acceptance | [Proof schema](docs/windows-webrtc-proof-schema.md), [acceptance map](docs/windows-portability-acceptance-map.md) |
| SSH and recovery | [Stable connection](docs/windows-stable-ssh-connection.md), [relay lifecycle](docs/windows-reverse-ssh-relay-lifecycle.md) |
| License and redistribution | [LICENSING.md](LICENSING.md) |

The shared account-device contract lives in the paired Apple checkout at `Docs/account-device-lifecycle.md`. Verified login registers the exact committed identity even for a nonempty account. My Devices uses the same confirmed removal endpoint and complete signing identity as the other native clients. A revoked identity cannot silently register itself again.

## Source layout

- `windows/Skybridge.WinClient/`: native UI, services and runtime integration.
- `windows/Skybridge.WinClient.ContractTests/`: portable service/state contract checks.
- `core/skybridge-core/`: existing portable core and FFI contracts.
- `Scripts/`: stack, portability and native acceptance gates.

Run portable account checks with:

```sh
dotnet run --project windows/Skybridge.WinClient.ContractTests/Skybridge.WinClient.ContractTests.csproj -- --account-devices
```

For native Windows work, follow the existing smoke scripts and project rules. Portable test success does not prove WinUI startup, desktop visuals, received files, remote input or cross-device parity. Native Windows acceptance remains pending while the workstation is unavailable.

The Windows workflow first restores and builds the actual unpackaged WinUI application, including its native Core and FLAC decoder, with compiler warnings treated as errors. It then runs the product contract executable on Windows. Build logs and hashes identify the outputs; they do not establish interactive launch or device playback. The existing portability, online stack-freshness and coverage checks remain required and still run after a native check fails. Outdated stack pins can therefore fail CI without hiding the separate native build result.

The checksum-bound FLAC source directory is checked out without Git line-ending conversion. Its original hashes remain authoritative on Windows and other hosts; `core.autocrlf` must not rewrite the shared decoder, patch or license bytes before CMake verifies them.

The build's Windows PowerShell 5.1 child processes use the Windows module directory for notification-signature and shader validation. PowerShell 7 module paths inherited through MSBuild can otherwise resolve incompatible Security and Utility modules. The child environment is isolated; global module paths and both validation checks remain unchanged. This follows the [PowerShell process-inheritance boundary](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_psmodulepath).

The dated research synthesis and parity-gap audits retain their original findings and open gates. Refresh source, build identity and real-device receipts before making a current completion claim; the earlier generic macOS/web project description is no longer the Windows entrypoint.

## Platform repository

This checkout publishes to [Windows](https://github.com/billlza/Skybridge-Compass-Windows). The Apple client remains in
[Skybridge-Compass](https://github.com/billlza/Skybridge-Compass); its repository is
a read-only protocol/reference source for this platform, never this checkout's push target.
Native runtime and device acceptance remain separate from source upload. Local credentials,
build output and device recordings are excluded. Required vendored runtime files and their
licenses remain part of the source snapshot.
