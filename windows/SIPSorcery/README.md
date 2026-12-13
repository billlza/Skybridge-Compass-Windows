# WebRTC transport source

Both Windows consumers reference `SIPSorcery.csproj`. It compiles the C# files from [SIPSorcery 10.0.22](https://www.nuget.org/packages/SIPSorcery/10.0.22) with one local change in [the ICE channel](https://github.com/sipsorcery-org/sipsorcery/blob/4c9b48c211cbeae457d9390c174aa281a529e3b2/src/SIPSorcery/net/ICE/RtpIceChannel.cs#L2758).

The TLS handshake uses the server name in the ICE URI and the system trust store on the stream that will carry the allocation. The transport waits up to eight seconds for authentication and closes the stream and socket on failure. A failed handshake never publishes a stream. SkyBridge still checks its own remote identity and file receipts.

## Verify or refresh the source

The source archive contains 284 C# files and the upstream license. The upstream project targets several frameworks. This build targets .NET 10, uses the desktop project's Concentus version and omits the library's demo media. Polyfill is an upstream build dependency. The compiler checks the archive SHA-256 and the number of source files on every build. Normal builds use the committed archive without a second Git checkout.

To reproduce the archive from a local upstream Git clone containing the revision recorded in the NuGet package, run these commands from this directory.

```sh
python3 -B build_sources.py "$SIPSORCERY_REPO" /tmp/rtc-rebuilt.zip
cmp source.zip /tmp/rtc-rebuilt.zip
dotnet build SIPSorcery.csproj -c Release -warnaserror
```

[The reproduction script](build_sources.py) selects source files from the pinned Git tree and checks the original channel and license hashes before applying the edit. The full [license and additional terms](../Skybridge.WinClient/ThirdPartyNotices/SIPSorcery.txt) ship in the desktop bundle.

For an update, compare upstream TLS behavior and the full license before changing the source pin. Review the framework dependencies, recreate the archive, and check the transport and application builds. When upstream supplies equivalent certificate checks, the consumers can use its published library directly. Keep the release, trust and failure tests in place.

## Run the trust regression

From the Windows repository root, run the contract project with `--file-transfer-regressions`. [The TLS test](../Skybridge.WinClient.ContractTests/WebRtcIceTrustTests.cs) starts a private loopback endpoint with a short-lived certificate. One client trusts that certificate only for the local control. The actual WebRTC client must terminate before the first TURN byte. A timeout fails the test. No certificate is added to the system trust store.
