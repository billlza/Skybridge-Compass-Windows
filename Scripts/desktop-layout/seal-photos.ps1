param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$cert = Join-Path $env:RUNNER_TEMP 'desktop-layout-recipient.der'
$pem = Join-Path $env:RUNNER_TEMP 'desktop-layout-recipient.pem'
$zip = Join-Path $env:RUNNER_TEMP 'desktop-layout-private.zip'
$openssl = Join-Path $env:ProgramFiles 'Git/usr/bin/openssl.exe'
try {
    [IO.File]::WriteAllBytes($cert,[Convert]::FromBase64String($env:LAYOUT_RECIPIENT))
    & $openssl x509 -inform DER -in $cert -out $pem
    if ($LASTEXITCODE) { throw 'Invalid review recipient.' }
    Compress-Archive -Path (Join-Path $Source '*') -DestinationPath $zip
    & $openssl cms -encrypt -binary -aes-256-cbc -outform DER -in $zip -out $Destination $pem
    if ($LASTEXITCODE) { throw 'Could not seal the native captures.' }
} finally {
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
}
