param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path,
    [switch]$CheckOnline,
    [string]$EvidencePath = "",
    [securestring]$GitHubReleaseToken
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Contains {
    param(
        [string]$Text,
        [string]$Needle,
        [string]$Message
    )

    Assert-True -Condition ($Text.Contains($Needle)) -Message $Message
}

function Get-PackageReferenceVersion {
    param(
        [xml]$Project,
        [string]$PackageId
    )

    $package = $Project.SelectNodes("/Project/ItemGroup/PackageReference") |
        Where-Object { $_.GetAttribute("Include") -eq $PackageId } |
        Select-Object -First 1
    Assert-True -Condition ($null -ne $package) -Message "Missing PackageReference: $PackageId"
    return [string]$package.GetAttribute("Version")
}

function Get-LatestStableNuGetVersion {
    param([string]$PackageId)

    $packageLower = $PackageId.ToLowerInvariant()
    $index = Invoke-RestMethod -Uri "https://api.nuget.org/v3-flatcontainer/$packageLower/index.json"
    $stableVersions = $index.versions |
        Where-Object { $_ -notmatch "-" } |
        Sort-Object { [version]$_ } -Descending

    Assert-True -Condition ($stableVersions.Count -gt 0) -Message "NuGet package has no stable versions: $PackageId"
    return [string]($stableVersions | Select-Object -First 1)
}

function Get-CargoDependencyVersion {
    param(
        [string]$Manifest,
        [string]$Dependency
    )

    $escapedDependency = [regex]::Escape($Dependency)
    $pattern = '(?m)^\s*' + $escapedDependency + '\s*=\s*(?:"(?<simple>[^"]+)"|\{[^\r\n}]*\bversion\s*=\s*"(?<table>[^"]+)")'
    $match = [regex]::Match($Manifest, $pattern)
    Assert-True -Condition $match.Success -Message "Missing Cargo dependency version: $Dependency"
    $version = if ($match.Groups["simple"].Success) {
        $match.Groups["simple"].Value
    } else {
        $match.Groups["table"].Value
    }
    return [string]$version
}

function Get-LatestStableCrateVersion {
    param([string]$CrateName)

    $headers = @{ "User-Agent" = "Skybridge-Compass-dependency-freshness/1.0" }
    $crate = Invoke-RestMethod -Headers $headers -Uri "https://crates.io/api/v1/crates/$CrateName"
    $version = [string]$crate.crate.max_stable_version
    Assert-True -Condition (-not [string]::IsNullOrWhiteSpace($version)) -Message "Crate has no stable version: $CrateName"
    return $version
}

$sourceUris = [ordered]@{
    dotnetReleaseMetadata = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json"
    microsoftWindowsAppSdkNuGet = "https://api.nuget.org/v3-flatcontainer/microsoft.windowsappsdk/index.json"
    microsoftWindowsSdkBuildToolsNuGet = "https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.buildtools/index.json"
    qrCoderNuGet = "https://api.nuget.org/v3-flatcontainer/qrcoder/index.json"
    vorticeDirect3D12NuGet = "https://api.nuget.org/v3-flatcontainer/vortice.direct3d12/index.json"
    vorticeDxgiNuGet = "https://api.nuget.org/v3-flatcontainer/vortice.dxgi/index.json"
    vorticeMathematicsNuGet = "https://api.nuget.org/v3-flatcontainer/vortice.mathematics/index.json"
    vorticeWinUiNuGet = "https://api.nuget.org/v3-flatcontainer/vortice.winui/index.json"
    vorticeD3DCompilerNuGet = "https://api.nuget.org/v3-flatcontainer/vortice.d3dcompiler/index.json"
    protectedDataNuGet = "https://api.nuget.org/v3-flatcontainer/system.security.cryptography.protecteddata/index.json"
    sipsorceryNuGet = "https://api.nuget.org/v3-flatcontainer/sipsorcery/index.json"
    rustStableManifest = "https://static.rust-lang.org/dist/channel-rust-stable.toml"
    cratesApi = "https://crates.io/api/v1/crates"
    checkoutLatestRelease = "https://api.github.com/repos/actions/checkout/releases/latest"
    setupDotnetLatestRelease = "https://api.github.com/repos/actions/setup-dotnet/releases/latest"
    msQuicLatestRelease = "https://api.github.com/repos/microsoft/msquic/releases/latest"
    libdatachannelLatestRelease = "https://api.github.com/repos/paullouisageneau/libdatachannel/releases/latest"
}
$onlineEvidence = [ordered]@{}

$winClientProjectPath = Join-Path $RepoRoot "windows/Skybridge.WinClient/Skybridge.WinClient.csproj"
$contractTestsProjectPath = Join-Path $RepoRoot "windows/Skybridge.WinClient.ContractTests/Skybridge.WinClient.ContractTests.csproj"
$webRtcHelperProjectPath = Join-Path $RepoRoot "windows/Skybridge.WebRtcHelper/Skybridge.WebRtcHelper.csproj"
$cargoManifestPath = Join-Path $RepoRoot "core/skybridge-core/Cargo.toml"
$globalJsonPath = Join-Path $RepoRoot "global.json"
$rustToolchainPath = Join-Path $RepoRoot "rust-toolchain.toml"
$workflowPath = Join-Path $RepoRoot ".github/workflows/windows-portability.yml"
$architecturePath = Join-Path $RepoRoot "docs/windows-architecture.md"
$agentsPath = Join-Path $RepoRoot "AGENTS.md"

foreach ($path in @($winClientProjectPath, $contractTestsProjectPath, $webRtcHelperProjectPath, $cargoManifestPath, $globalJsonPath, $rustToolchainPath, $workflowPath, $architecturePath, $agentsPath)) {
    Assert-True -Condition (Test-Path -LiteralPath $path) -Message "Missing stack freshness file: $path"
}

$project = [xml](Get-Content -Raw -LiteralPath $winClientProjectPath)
$targetFrameworkNode = $project.SelectSingleNode("/Project/PropertyGroup/TargetFramework")
$targetPlatformMinVersionNode = $project.SelectSingleNode("/Project/PropertyGroup/TargetPlatformMinVersion")
Assert-True -Condition ($null -ne $targetFrameworkNode) -Message "Windows client is missing TargetFramework."
Assert-True -Condition ($null -ne $targetPlatformMinVersionNode) -Message "Windows client is missing TargetPlatformMinVersion."
$targetFramework = $targetFrameworkNode.InnerText.Trim()
$targetPlatformMinVersion = $targetPlatformMinVersionNode.InnerText.Trim()
$windowsPackageTypes = @($project.SelectNodes("/Project/PropertyGroup/WindowsPackageType") |
    ForEach-Object { $_.InnerText.Trim() })
$windowsAppSdkVersion = Get-PackageReferenceVersion -Project $project -PackageId "Microsoft.WindowsAppSDK"
$buildToolsVersion = Get-PackageReferenceVersion -Project $project -PackageId "Microsoft.Windows.SDK.BuildTools"
$previewProject = [xml](Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'Scripts/DesktopPreviewSmoke/DesktopPreviewSmoke.csproj'))
foreach ($id in @('Microsoft.WindowsAppSDK','Microsoft.Windows.SDK.BuildTools')) {
    $previewVersion = Get-PackageReferenceVersion -Project $previewProject -PackageId $id
    Assert-True -Condition ($previewVersion -eq (Get-PackageReferenceVersion -Project $project -PackageId $id)) -Message "The preview host must use the client version of $id"
}
$qrCoderVersion = Get-PackageReferenceVersion -Project $project -PackageId "QRCoder"
$qrReaderVersion = Get-PackageReferenceVersion -Project $project -PackageId "ZXing.Net"
$vorticeDirect3D12Version = Get-PackageReferenceVersion -Project $project -PackageId "Vortice.Direct3D12"
$vorticeDxgiVersion = Get-PackageReferenceVersion -Project $project -PackageId "Vortice.DXGI"
$vorticeMathematicsVersion = Get-PackageReferenceVersion -Project $project -PackageId "Vortice.Mathematics"
$vorticeWinUiVersion = Get-PackageReferenceVersion -Project $project -PackageId "Vortice.WinUI"
$vorticeD3DCompilerVersion = Get-PackageReferenceVersion -Project $project -PackageId "Vortice.D3DCompiler"
$protectedDataVersion = Get-PackageReferenceVersion -Project $project -PackageId "System.Security.Cryptography.ProtectedData"
$contractTestsProject = [xml](Get-Content -Raw -LiteralPath $contractTestsProjectPath)
$contractReaderVersion = Get-PackageReferenceVersion -Project $contractTestsProject -PackageId "ZXing.Net"
Assert-True -Condition ($qrReaderVersion -eq '0.16.11' -and $contractReaderVersion -eq $qrReaderVersion) -Message "Windows and its QR tests require ZXing.Net 0.16.11."
$contractQrVersion = Get-PackageReferenceVersion -Project $contractTestsProject -PackageId "QRCoder"
Assert-True -Condition ($contractQrVersion -eq $qrCoderVersion) -Message "ContractTests QRCoder must match the product renderer."
$contractProtectedDataVersion = Get-PackageReferenceVersion -Project $contractTestsProject -PackageId "System.Security.Cryptography.ProtectedData"
$runtimeSmoke = [xml](Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'windows/Skybridge.WinClient.RuntimeSmoke/Skybridge.WinClient.RuntimeSmoke.csproj'))
$commandGateSource = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'Scripts/verify-windows-command-gates.ps1')
$commandGateProject = [xml]([regex]::Match($commandGateSource, '(?s)<Project Sdk="Microsoft.NET.Sdk">.*?</Project>').Value)
$portablePqc = Get-PackageReferenceVersion -Project $project -PackageId 'BouncyCastle.Cryptography'
Assert-True -Condition ($portablePqc -eq '2.7.0') -Message 'Unexpected portable PQC provider version.'
$mediaPins = [ordered]@{ "Vortice.Direct3D11" = "3.8.3"; "Vortice.MediaFoundation" = "3.8.3"; "Concentus" = "2.2.3" }
$mediaVersions = [ordered]@{}
$smokeServices = [xml](Get-Content -Raw -LiteralPath (Join-Path $RepoRoot "windows/WinClientSmokeServices.props"))
foreach ($consumer in @($contractTestsProject, $runtimeSmoke, $smokeServices, $commandGateProject)) {
    $consumerVersion = Get-PackageReferenceVersion -Project $consumer -PackageId 'BouncyCastle.Cryptography'
    Assert-True -Condition ($consumerVersion -eq $portablePqc) -Message 'The signed handshake and its acceptance gates must use the same portable PQC provider.'
}
$messageDatabase = Get-PackageReferenceVersion -Project $project -PackageId 'Microsoft.Data.Sqlite'
foreach ($consumer in @($project, $contractTestsProject, $smokeServices, $commandGateProject)) {
    $consumerVersion = Get-PackageReferenceVersion -Project $consumer -PackageId 'Microsoft.Data.Sqlite'
    Assert-True -Condition ($consumerVersion -eq $messageDatabase) -Message 'The device history provider must match in the app, contracts and WinUI smoke projects.'
    $schemas = @($consumer.SelectNodes("/Project/ItemGroup/EmbeddedResource") | Where-Object {
        $_.LogicalName -ceq 'SkyBridge.Messages.Schema' -and $_.Include.Replace('\', '/').EndsWith('Services/Messaging/schema.sql', [StringComparison]::Ordinal)
    })
    Assert-True -Condition ($schemas.Count -eq 1) -Message 'Every device history consumer must embed the message schema exactly once.'
}
foreach ($id in $mediaPins.Keys) {
    $version = Get-PackageReferenceVersion -Project $project -PackageId $id
    Assert-True -Condition ($version -eq $mediaPins[$id]) -Message "$id product pin differs from the approved version: product=$version approved=$($mediaPins[$id])"
    foreach ($consumer in @($contractTestsProject, $smokeServices)) {
        $consumerVersion = Get-PackageReferenceVersion -Project $consumer -PackageId $id
        Assert-True -Condition ($consumerVersion -eq $version) -Message "$id version differs between the product and a test consumer: product=$version tests=$consumerVersion"
    }
    $key = $id.Replace(".", "")
    $mediaVersions[$key] = $version
    $sourceUris[$key + "NuGet"] = "https://api.nuget.org/v3-flatcontainer/$($id.ToLowerInvariant())/index.json"
}
$webRtcHelperProject = [xml](Get-Content -Raw -LiteralPath $webRtcHelperProjectPath)
$transportRoot = Join-Path $RepoRoot 'windows/SIPSorcery'
$transport = [xml](Get-Content -Raw -LiteralPath (Join-Path $transportRoot 'SIPSorcery.csproj'))
$sipsorceryVersion = [string]$transport.Project.PropertyGroup.Version
foreach ($consumer in @($webRtcHelperProject, $contractTestsProject)) {
    $references = @($consumer.SelectNodes('//ProjectReference[@Include="../SIPSorcery/SIPSorcery.csproj"]'))
    Assert-True -Condition ($references.Count -eq 1) -Message 'Both WebRTC consumers must build the authenticated ICE transport'
    Assert-True -Condition ($null -eq $consumer.SelectSingleNode('//PackageReference[@Include="SIPSorcery"]')) -Message 'The stock transport must not mask the authenticated build'
}
Assert-True -Condition ((Get-PackageReferenceVersion -Project $transport -PackageId 'SIPSorceryMedia.Abstractions') -eq $sipsorceryVersion) -Message 'Media abstractions and transport source versions differ'
$archiveHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $transportRoot 'source.zip')).Hash
Assert-True -Condition ($archiveHash -ceq [string]$transport.Project.PropertyGroup.SourceArchiveHash) -Message 'Unexpected WebRTC source archive'
Assert-True -Condition (Test-Path -LiteralPath (Join-Path $RepoRoot 'windows/Skybridge.WinClient/ThirdPartyNotices/SIPSorcery.txt')) -Message 'WebRTC license missing'
$cargoManifest = Get-Content -Raw -LiteralPath $cargoManifestPath
$globalJson = Get-Content -Raw -LiteralPath $globalJsonPath | ConvertFrom-Json
$rustToolchain = Get-Content -Raw -LiteralPath $rustToolchainPath
$workflow = Get-Content -Raw -LiteralPath $workflowPath
$architecture = Get-Content -Raw -LiteralPath $architecturePath
$agents = Get-Content -Raw -LiteralPath $agentsPath

Assert-True -Condition ($targetFramework -eq "net10.0-windows10.0.22621.0") -Message "Windows client must target net10.0-windows10.0.22621.0, got $targetFramework"
Assert-True -Condition ($targetPlatformMinVersion -eq "10.0.19041.0") -Message "Windows client must keep TargetPlatformMinVersion=10.0.19041.0, got $targetPlatformMinVersion"
Assert-True -Condition ($windowsPackageTypes -contains "None") -Message "Windows client must keep a default WindowsPackageType=None path so unpackaged WinUI auto-initializes the Windows App SDK runtime. Actual=[$($windowsPackageTypes -join ', ')]"
Assert-True -Condition ($windowsAppSdkVersion -eq "2.7.2") -Message "Windows App SDK must stay on latest stable 2.7.2, got $windowsAppSdkVersion"
Assert-True -Condition ($buildToolsVersion -eq "10.0.28000.3231") -Message "Windows SDK BuildTools must stay on latest stable 10.0.28000.3231, got $buildToolsVersion"
Assert-True -Condition ($qrCoderVersion -eq "1.9.0") -Message "QRCoder must stay on latest stable 1.9.0, got $qrCoderVersion"
foreach ($vorticeVersion in @($vorticeDirect3D12Version, $vorticeDxgiVersion, $vorticeWinUiVersion, $vorticeD3DCompilerVersion)) {
    Assert-True -Condition ($vorticeVersion -eq "3.8.3") -Message "All Vortice packages must stay aligned on latest stable 3.8.3, got $vorticeVersion"
}
Assert-True -Condition ($vorticeMathematicsVersion -eq "2.1.1") -Message "Vortice.Mathematics must stay on latest stable 2.1.1, got $vorticeMathematicsVersion"
Assert-True -Condition ($protectedDataVersion -eq "11.0.1") -Message "ProtectedData must stay on latest stable 11.0.1, got $protectedDataVersion"
Assert-True -Condition ($contractProtectedDataVersion -eq $protectedDataVersion) -Message "ContractTests ProtectedData version must match the product project. product=$protectedDataVersion tests=$contractProtectedDataVersion"
Assert-True -Condition ($sipsorceryVersion -eq "10.0.22") -Message "SIPSorcery must stay on latest stable 10.0.22, got $sipsorceryVersion"
Assert-Contains -Text $cargoManifest -Needle 'edition = "2021"' -Message "Rust core must stay on Rust 2021 edition until a dedicated migration is scheduled."
Assert-Contains -Text $cargoManifest -Needle 'crate-type = ["rlib", "cdylib"]' -Message "Rust core must build both reusable rlib and native cdylib artifacts."
Assert-True -Condition ([string]$globalJson.sdk.version -eq "10.0.405") -Message "global.json must pin the latest .NET 10 SDK 10.0.405."
Assert-True -Condition ([string]$globalJson.sdk.rollForward -eq "latestPatch") -Message "global.json must roll forward only within the pinned feature band."
Assert-True -Condition (-not [bool]$globalJson.sdk.allowPrerelease) -Message "global.json must reject prerelease SDKs."
Assert-Contains -Text $rustToolchain -Needle 'channel = "1.100.1"' -Message "rust-toolchain.toml must pin stable Rust 1.100.1."
Assert-Contains -Text $workflow -Needle 'actions/checkout@v7.0.1' -Message "Windows CI must pin actions/checkout v7.0.1."
Assert-Contains -Text $workflow -Needle 'actions/setup-dotnet@v6.1.0' -Message "Windows CI must pin actions/setup-dotnet v6.1.0."
Assert-Contains -Text $workflow -Needle 'global-json-file: global.json' -Message "Windows CI must consume the repository .NET SDK pin."
Assert-Contains -Text $workflow -Needle 'cargo install cargo-llvm-cov --version 0.9.4 --locked' -Message "Windows CI must pin cargo-llvm-cov 0.9.4."

$approvedCargoVersions = [ordered]@{
    "thiserror" = "2.0.21"
    "async-trait" = "0.1.92"
    "tokio" = "1.54.2"
    "serde" = "1.0.230"
    "serde_json" = "1.0.157"
    "time" = "0.3.55"
    "p256" = "0.14.0"
    "getrandom" = "0.4.4"
    "aes-gcm" = "0.11.1"
    "hkdf" = "0.13.0"
    "sha2" = "0.11.3"
    "zeroize" = "1.9.2"
    "ml-kem" = "0.3.8"
    "ml-dsa" = "0.1.3"
    "x-wing" = "0.1.1"
    "x25519-dalek" = "3.0.0"
}
$cargoVersions = [ordered]@{}
foreach ($dependency in $approvedCargoVersions.Keys) {
    $cargoVersions[$dependency] = Get-CargoDependencyVersion -Manifest $cargoManifest -Dependency $dependency
    Assert-True -Condition ($cargoVersions[$dependency] -eq $approvedCargoVersions[$dependency]) -Message "Cargo dependency $dependency must stay on latest stable $($approvedCargoVersions[$dependency]), got $($cargoVersions[$dependency])"
}

foreach ($architectureSignal in @(
    'Technology stack check',
    'net10.0-windows10.0.22621.0',
    'TargetPlatformMinVersion `10.0.19041.0`',
    'Windows App SDK `2.7.2`',
    'Windows SDK BuildTools `10.0.28000.3231`',
    '`WindowsPackageType=None`',
    'QRCoder `1.9.0`',
    'ZXing.Net `0.16.11`',
    '.NET 10',
    '11.0.1',
    '10.0.405',
    'November 14, 2028',
    'MsQuic v2.6.5',
    'libdatachannel',
    'v0.25.0',
    'SIPSorcery `10.0.22`',
    'Rust 2021 edition',
    'verify-windows-stack-freshness.ps1',
    '-EvidencePath <json>',
    'source URIs',
    'online latest-version results',
    'Stack sources refreshed on 2026-11-29'
)) {
    Assert-Contains -Text $architecture -Needle $architectureSignal -Message "Architecture stack freshness doc missing signal: $architectureSignal"
}

foreach ($agentSignal in @(
    'WinUI 3 + .NET 10',
    'net10.0-windows10.0.22621.0',
    'TargetPlatformMinVersion `10.0.19041.0`',
    'Windows App SDK `2.7.2`',
    'Windows SDK BuildTools `10.0.28000.3231`',
    'QRCoder `1.9.0`',
    '-EvidencePath <json>',
    'verify-windows-stack-freshness.ps1'
)) {
    Assert-Contains -Text $agents -Needle $agentSignal -Message "AGENTS.md stack guidance missing signal: $agentSignal"
}
Assert-True -Condition (-not $agents.Contains("Target WinUI 3 + .NET 9")) -Message "AGENTS.md must not point Windows agents back to the retired .NET 9 target."

$runtimePin = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'Scripts/desktop-layout/runtime-win-x64.json') | ConvertFrom-Json
Assert-True -Condition ($runtimePin.version -ceq '10.0.16' -and $runtimePin.architecture -ceq 'win-x64' -and
    $runtimePin.sha512 -cmatch '^[0-9a-f]{128}$' -and
    $runtimePin.files.'coreclr.dll' -cmatch '^[0-9a-f]{64}$' -and
    $runtimePin.files.'System.Private.CoreLib.dll' -cmatch '^[0-9a-f]{64}$') -Message 'Incomplete Release CLR reference.'
if ($CheckOnline) {
    $dotnet10 = Invoke-RestMethod -Uri $sourceUris.dotnetReleaseMetadata
    Assert-True -Condition ($dotnet10."channel-version" -eq "10.0") -Message ".NET release metadata channel mismatch."
    Assert-True -Condition ($dotnet10."support-phase" -eq "active") -Message ".NET 10 must remain active."
    Assert-True -Condition ($dotnet10."eol-date" -eq "2028-11-14") -Message ".NET 10 EOL date changed: $($dotnet10.'eol-date')"
    Assert-True -Condition ($dotnet10."latest-runtime" -eq "10.0.16") -Message ".NET 10 latest runtime changed: $($dotnet10.'latest-runtime')"
    $distribution = @($dotnet10.releases | Where-Object { $_.'release-version' -ceq $runtimePin.version } |
        ForEach-Object { $_.runtime.files } |
        Where-Object { $_.rid -ceq $runtimePin.architecture -and $_.name -ceq 'dotnet-runtime-win-x64.zip' })
    Assert-True -Condition ($distribution.Count -eq 1 -and $distribution[0].url -ceq $runtimePin.source -and
        $distribution[0].hash.ToLowerInvariant() -ceq $runtimePin.sha512) -Message 'Windows CLR reference differs from Microsoft release metadata.'
    Assert-True -Condition ($dotnet10."latest-sdk" -eq [string]$globalJson.sdk.version) -Message ".NET 10 SDK pin is stale: project=$($globalJson.sdk.version) latest=$($dotnet10.'latest-sdk')"

    $latestWindowsAppSdk = Get-LatestStableNuGetVersion -PackageId "Microsoft.WindowsAppSDK"
    Assert-True -Condition ($latestWindowsAppSdk -eq $windowsAppSdkVersion) -Message "Microsoft.WindowsAppSDK package is not current stable: project=$windowsAppSdkVersion latest=$latestWindowsAppSdk"

    $latestBuildTools = Get-LatestStableNuGetVersion -PackageId "Microsoft.Windows.SDK.BuildTools"
    Assert-True -Condition ($latestBuildTools -eq $buildToolsVersion) -Message "Microsoft.Windows.SDK.BuildTools package is not current stable: project=$buildToolsVersion latest=$latestBuildTools"

    $latestQrReader = Get-LatestStableNuGetVersion -PackageId "ZXing.Net"
    Assert-True -Condition ($latestQrReader -eq $qrReaderVersion) -Message "ZXing.Net version differs from stable. Project $qrReaderVersion, latest $latestQrReader."
    $latestQrCoder = Get-LatestStableNuGetVersion -PackageId "QRCoder"
    Assert-True -Condition ($latestQrCoder -eq $qrCoderVersion) -Message "QRCoder package is not current stable: project=$qrCoderVersion latest=$latestQrCoder"

    $latestVorticeDirect3D12 = Get-LatestStableNuGetVersion -PackageId "Vortice.Direct3D12"
    $latestVorticeDxgi = Get-LatestStableNuGetVersion -PackageId "Vortice.DXGI"
    $latestVorticeMathematics = Get-LatestStableNuGetVersion -PackageId "Vortice.Mathematics"
    $latestVorticeWinUi = Get-LatestStableNuGetVersion -PackageId "Vortice.WinUI"
    $latestVorticeD3DCompiler = Get-LatestStableNuGetVersion -PackageId "Vortice.D3DCompiler"
    Assert-True -Condition ($latestVorticeDirect3D12 -eq $vorticeDirect3D12Version) -Message "Vortice.Direct3D12 is not current stable: project=$vorticeDirect3D12Version latest=$latestVorticeDirect3D12"
    Assert-True -Condition ($latestVorticeDxgi -eq $vorticeDxgiVersion) -Message "Vortice.DXGI is not current stable: project=$vorticeDxgiVersion latest=$latestVorticeDxgi"
    Assert-True -Condition ($latestVorticeMathematics -eq $vorticeMathematicsVersion) -Message "Vortice.Mathematics is not current stable: project=$vorticeMathematicsVersion latest=$latestVorticeMathematics"
    Assert-True -Condition ($latestVorticeWinUi -eq $vorticeWinUiVersion) -Message "Vortice.WinUI is not current stable: project=$vorticeWinUiVersion latest=$latestVorticeWinUi"
    Assert-True -Condition ($latestVorticeD3DCompiler -eq $vorticeD3DCompilerVersion) -Message "Vortice.D3DCompiler is not current stable: project=$vorticeD3DCompilerVersion latest=$latestVorticeD3DCompiler"

    $latestMedia = [ordered]@{}
    foreach ($id in $mediaPins.Keys) {
        $key = $id.Replace(".", "")
        $latestMedia[$key] = Get-LatestStableNuGetVersion -PackageId $id
        Assert-True -Condition ($latestMedia[$key] -eq $mediaVersions[$key]) -Message "$id package is not current stable: project=$($mediaVersions[$key]) latest=$($latestMedia[$key])"
    }

    $latestProtectedData = Get-LatestStableNuGetVersion -PackageId "System.Security.Cryptography.ProtectedData"
    Assert-True -Condition ($latestProtectedData -eq $protectedDataVersion) -Message "ProtectedData is not current stable: project=$protectedDataVersion latest=$latestProtectedData"

    $latestSipsorcery = Get-LatestStableNuGetVersion -PackageId "SIPSorcery"
    Assert-True -Condition ($latestSipsorcery -eq $sipsorceryVersion) -Message "SIPSorcery is not current stable: project=$sipsorceryVersion latest=$latestSipsorcery"

    $rustStableManifest = Invoke-RestMethod -Uri $sourceUris.rustStableManifest
    $rustVersionMatch = [regex]::Match([string]$rustStableManifest, '(?ms)^\[pkg\.rust\]\s+version\s*=\s*"(?<version>\d+\.\d+\.\d+)\s')
    Assert-True -Condition $rustVersionMatch.Success -Message "Official Rust stable manifest does not contain pkg.rust.version."
    $latestRustStable = $rustVersionMatch.Groups["version"].Value
    Assert-True -Condition ($latestRustStable -eq "1.100.1") -Message "Rust stable toolchain changed: $latestRustStable"

    $latestCrates = [ordered]@{}
    foreach ($dependency in $approvedCargoVersions.Keys) {
        $latestCrates[$dependency] = Get-LatestStableCrateVersion -CrateName $dependency
        Assert-True -Condition ($latestCrates[$dependency] -eq $cargoVersions[$dependency]) -Message "Cargo dependency $dependency is not current stable: project=$($cargoVersions[$dependency]) latest=$($latestCrates[$dependency])"
    }
    $latestCargoLlvmCov = Get-LatestStableCrateVersion -CrateName "cargo-llvm-cov"
    Assert-True -Condition ($latestCargoLlvmCov -eq "0.9.4") -Message "cargo-llvm-cov latest stable changed: $latestCargoLlvmCov"

    # Only the four pinned GitHub endpoints receive the optional workflow
    # authorization. Do not forward it to a redirected host or to registries.
    $releaseRequest = @{ MaximumRedirection = 0; TimeoutSec = 30 }
    if ($null -ne $GitHubReleaseToken) {
        $releaseRequest.Authentication = "Bearer"
        $releaseRequest.Token = $GitHubReleaseToken
    }
    $checkoutLatest = Invoke-RestMethod @releaseRequest -Uri $sourceUris.checkoutLatestRelease
    Assert-True -Condition ($checkoutLatest.tag_name -eq "v7.0.1") -Message "actions/checkout latest stable changed: $($checkoutLatest.tag_name)"
    Assert-True -Condition (-not [bool]$checkoutLatest.prerelease) -Message "actions/checkout latest release must not be a prerelease."
    $setupDotnetLatest = Invoke-RestMethod @releaseRequest -Uri $sourceUris.setupDotnetLatestRelease
    Assert-True -Condition ($setupDotnetLatest.tag_name -eq "v6.1.0") -Message "actions/setup-dotnet latest stable changed: $($setupDotnetLatest.tag_name)"
    Assert-True -Condition (-not [bool]$setupDotnetLatest.prerelease) -Message "actions/setup-dotnet latest release must not be a prerelease."

    $msquicLatest = Invoke-RestMethod @releaseRequest -Uri $sourceUris.msQuicLatestRelease
    Assert-True -Condition ($msquicLatest.tag_name -eq "v2.6.5") -Message "MsQuic latest stable changed: $($msquicLatest.tag_name)"
    Assert-True -Condition (-not [bool]$msquicLatest.prerelease) -Message "MsQuic latest release must not be a prerelease."

    $libdatachannelLatest = Invoke-RestMethod @releaseRequest -Uri $sourceUris.libdatachannelLatestRelease
    Assert-True -Condition ($libdatachannelLatest.tag_name -eq "v0.25.0") -Message "libdatachannel latest stable changed: $($libdatachannelLatest.tag_name)"
    Assert-True -Condition (-not [bool]$libdatachannelLatest.prerelease) -Message "libdatachannel latest release must not be a prerelease."

    $onlineEvidence = [ordered]@{
        dotnet10 = [ordered]@{
            channelVersion = [string]$dotnet10."channel-version"
            supportPhase = [string]$dotnet10."support-phase"
            latestRuntime = [string]$dotnet10."latest-runtime"
            latestSdk = [string]$dotnet10."latest-sdk"
            eolDate = [string]$dotnet10."eol-date"
        }
        nugetLatestStable = [ordered]@{
            MicrosoftWindowsAppSdk = $latestWindowsAppSdk
            MicrosoftWindowsSdkBuildTools = $latestBuildTools
            QRCoder = $latestQrCoder
            ZXingNet = $latestQrReader
            VorticeDirect3D12 = $latestVorticeDirect3D12
            VorticeDxgi = $latestVorticeDxgi
            VorticeMathematics = $latestVorticeMathematics
            VorticeWinUi = $latestVorticeWinUi
            VorticeD3DCompiler = $latestVorticeD3DCompiler
            ProtectedData = $latestProtectedData
            SIPSorcery = $latestSipsorcery
        } + $latestMedia
        cratesLatestStable = $latestCrates
        rustStable = $latestRustStable
        cargoLlvmCov = $latestCargoLlvmCov
        githubLatestStable = [ordered]@{
            Checkout = [ordered]@{
                tagName = [string]$checkoutLatest.tag_name
                prerelease = [bool]$checkoutLatest.prerelease
            }
            SetupDotnet = [ordered]@{
                tagName = [string]$setupDotnetLatest.tag_name
                prerelease = [bool]$setupDotnetLatest.prerelease
            }
            MsQuic = [ordered]@{
                tagName = [string]$msquicLatest.tag_name
                prerelease = [bool]$msquicLatest.prerelease
            }
            libdatachannel = [ordered]@{
                tagName = [string]$libdatachannelLatest.tag_name
                prerelease = [bool]$libdatachannelLatest.prerelease
            }
        }
    }
}

if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) {
    $resolvedEvidencePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidencePath)
    $evidenceDirectory = Split-Path -Parent $resolvedEvidencePath
    if (-not [string]::IsNullOrWhiteSpace($evidenceDirectory)) {
        New-Item -ItemType Directory -Force -Path $evidenceDirectory | Out-Null
    }

    $onlineEvidenceValue = if ($CheckOnline) { $onlineEvidence } else { $null }
    [ordered]@{
        generatedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
        checkOnline = [bool]$CheckOnline
        project = [ordered]@{
            targetFramework = $targetFramework
            targetPlatformMinVersion = $targetPlatformMinVersion
            windowsPackageTypes = @($windowsPackageTypes)
            packageVersions = [ordered]@{
                MicrosoftWindowsAppSdk = $windowsAppSdkVersion
                MicrosoftWindowsSdkBuildTools = $buildToolsVersion
                QRCoder = $qrCoderVersion
                ZXingNet = $qrReaderVersion
                VorticeDirect3D12 = $vorticeDirect3D12Version
                VorticeDxgi = $vorticeDxgiVersion
                VorticeMathematics = $vorticeMathematicsVersion
                VorticeWinUi = $vorticeWinUiVersion
                VorticeD3DCompiler = $vorticeD3DCompilerVersion
                ProtectedData = $protectedDataVersion
                SIPSorcery = $sipsorceryVersion
            } + $mediaVersions
        }
        rustCore = [ordered]@{
            edition = "2021"
            crateTypes = @("rlib", "cdylib")
            toolchain = "1.100.1"
            dependencies = $cargoVersions
        }
        approvedVersions = [ordered]@{
            dotnetLatestRuntime = "10.0.16"
            dotnetLatestSdk = "10.0.405"
            dotnetEolDate = "2028-11-14"
            rustStable = "1.100.1"
            cargoLlvmCov = "0.9.4"
            checkout = "v7.0.1"
            setupDotnet = "v6.1.0"
            sipsorcery = "10.0.22"
            sipsorcerySourceSha256 = $archiveHash
            msquic = "v2.6.5"
            libdatachannel = "v0.25.0"
        }
        sourceUris = $sourceUris
        online = $onlineEvidenceValue
    } |
        ConvertTo-Json -Depth 8 |
        Set-Content -LiteralPath $resolvedEvidencePath -Encoding UTF8
    Write-Output "windows-stack-freshness: evidence=$resolvedEvidencePath"
}

Write-Output "windows-stack-freshness: ok"
