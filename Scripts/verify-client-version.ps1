param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path,
    [string]$ProductDirectory
)
$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$client = Join-Path $RepoRoot 'windows/Skybridge.WinClient'
$project = [xml](Get-Content -Raw -LiteralPath (Join-Path $client 'Skybridge.WinClient.csproj'))
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version')
if (!$version -or $version.InnerText -cnotmatch '^(\d+\.\d+\.\d+)-beta\.([1-9]\d*)$') {
    throw 'Expected a versioned Windows beta project'
}
$display = $version.InnerText
$numeric = "$($Matches[1]).$($Matches[2])"
$fileVersion = $project.SelectSingleNode('/Project/PropertyGroup/FileVersion')
if (!$fileVersion -or $fileVersion.InnerText -cne $numeric) {
    throw 'FileVersion does not correspond to the product version'
}
if ($env:GITHUB_REF -like 'refs/heads/release/*' -and $env:GITHUB_REF -cne "refs/heads/release/$display") {
    throw 'Windows client version differs from the release branch'
}

$source = Get-Content -Raw -LiteralPath (Join-Path $client 'Services/CurrentPathSignalingClient.cs')
if ($source -cnotmatch 'public const string DefaultClientVersion = "([^"]+)";' -or $Matches[1] -cne $display) {
    throw 'Client requests and product identity have different versions'
}
foreach ($item in @(
    @{ Path = 'app.manifest'; Node = 'assemblyIdentity'; Attribute = 'version' },
    @{ Path = 'Package.appxmanifest'; Node = 'Identity'; Attribute = 'Version' }
)) {
    $doc = [xml](Get-Content -Raw -LiteralPath (Join-Path $client $item.Path))
    $identity = $doc.SelectSingleNode("/*/*[local-name()='$($item.Node)']")
    if (!$identity -or $identity.GetAttribute($item.Attribute) -cne $numeric) {
        throw "Incorrect application version in $($item.Path)"
    }
}
if ($ProductDirectory) {
    $assembly = (Resolve-Path -LiteralPath (Join-Path $ProductDirectory 'Skybridge.WinClient.dll')).Path
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly)
    if (!$info.ProductVersion -or $info.ProductVersion.Split('+')[0] -cne $display -or $info.FileVersion -cne $numeric) {
        throw 'Compiled Windows client version differs from the manifest'
    }
}
Write-Output "Windows release identity verified ($display, $numeric)"
