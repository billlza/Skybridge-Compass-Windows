# Strict ALAC native boundary

This directory imports the unchanged `SkyBridgeALACDecoder.c` and public header
qualified by the Apple audio implementation. `provider-source-lock.json` retains
the official FFmpeg 9.0.2 archive/signature/key, strict-error patch, build patches,
license hashes and source revision. The Windows-only patch corrects LLP64
function probes and explicit-width arithmetic without suppressing diagnostics
or changing the shared ALAC decoder boundary. `source-lock.json` additionally binds this
repository's C boundary, ABI exports, linker exports, build inputs and licenses.
The receipt is a local byte/configuration record, not a release attestation.

The shared patches use zero context and retain the original Apple patch
checksums in `applePatchSha256`. Each resulting source file must match the
Apple post-patch digest before the Windows portability patch is applied.

Only the ALAC decoder in libavcodec and libavutil is admitted. The shared C
boundary preserves integer PCM at 16/20/24/32 valid bits, checks exact indexed
packet/frame counts, and requires a clean codec EOF. It performs no file/network
I/O or audio output. The caller owns the verified file, packet index, account
authorization and serialized lifetime. Every native failure invalidates the
operation's output, including any partially written PCM buffer.

`SkyBridgeALACABI.c` adds four ABI version/size exports to the six shared decoder
operations. The .NET binding checks all ten exports, structure sizes, provider
contract and linked version before allocating a decoder. Its resolver accepts
only the library in the application directory; there is no system codec fallback.
An absent optional library is distinct from a present but incompatible library.

## Qualification

The original-file receiver inspects M4A boxes and packet boundaries, checks all
packets and codec EOF before opening the output, and plays a second bounded
decode of the same private file. A terminal receipt requires the declared
frame count, device drain, native release and file cleanup. Progress reports
use native queue retirement and the negotiated capability on that MAIN session.

The contract runner includes the shared 24-file corpus at 44.1, 48 and 96 kHz,
mono and stereo, with 16, 20, 24 and 32 valid bits. Use the
`--audio-alac-metadata`, `--audio-alac-decoder` and `--audio-alac-product`
options to isolate each stage. The decoder checks compare every PCM byte with
the independent references. The product tests exercise real file streams and
controlled output, including cable return, listener lifecycle and role withdrawal.
Physical cable and audio device trials require separate evidence.

## Building

CMake consumes `SKYBRIDGE_ALAC_PROVIDER_RECEIPT`, validates its pinned version,
archive hash, minimal components, patched files, installed codec header and two
static-library hashes, then builds only the SkyBridge boundary. An Apple host
build requires an explicit `CMAKE_OSX_ARCHITECTURES=arm64` and a macOS provider.
A Windows build requires a qualified receipt naming `windows-x64` or
`windows-arm64`, matching an explicit MSVC generator platform.

`Scripts/build-windows-alac.ps1` selects the installed MSVC target environment and
invokes the source-locked Python recipe. It requires Visual Studio 2026 C/C++
tools for the selected target, CMake, native Python 3.12 or newer, and an explicit
MSYS2 root with make, patch, diffutils and GnuPG. Run the build from the repository root.

```powershell
.\Scripts\build-windows-alac.ps1 -Architecture x64 -WorkDirectory C:\SkyBridgeBuild\alac-x64 -MsysRoot C:\msys64
```

Use a fresh work directory without spaces. Incomplete builds are retained for
diagnosis and are never silently cleaned or reused. The recipe verifies the
archive, signature and signing key, applies only pinned patches without fuzz,
requires the minimal ALAC component set and Windows thread/runtime support,
builds static release CRT libraries serially, then checks the DLL's PE target,
ten exports and allowed system imports. Compiler warning failures stay enabled.
A cache hit rechecks the exact recipe, target and all bound output bytes.

`windows/NativeAlac.targets` runs this gate before the Windows app and contract
builds, then copies the decoder DLL and attribution files into output/publish.
The work directory defaults to `artifacts/native-alac/<architecture>` and the
MSYS2 path to `SKYBRIDGE_MSYS2_ROOT` or `C:\msys64`; callers can override the
`SkybridgeAlacWorkDirectory` and `SkybridgeAlacMsysRoot` build properties.

The source package in `Licenses/ALAC-sources.zip` includes the archive, its
signature, the public verification key, build patches, notices, native sources
and build scripts. Run the PowerShell build command above from the extracted
tree with `-InputDirectory` pointing to that tree to use the offline inputs.
The Visual Studio, CMake, Python and MSYS2 prerequisites still apply.
The library and its ABI stay separate from the application.

Windows Portability builds and validates the provider in each job, checks
the packaged bytes and runs the native and managed tests. Retain the run
and commit when reporting results, including any missing hardware trials.
