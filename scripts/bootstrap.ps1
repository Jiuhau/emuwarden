# Run in Windows PowerShell 5.1 or newer. -Version accepts an exact release tag.
param([ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')][string]$Version = 'latest')

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$endpoint = if ($Version -eq 'latest') { 'latest' } else { "tags/$Version" }
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/Jiuhau/emuwarden/releases/$endpoint"
$archives = @($release.assets | Where-Object { $_.name -cmatch '^emuwarden-[0-9]+(?:\.[0-9]+)+\.zip$' })
if ($archives.Count -ne 1) { throw 'Expected one EmuWarden ZIP in this release.' }
$name = $archives[0].name
$checks = @($release.assets | Where-Object { $_.name -ceq "$name.sha256" })
if ($checks.Count -ne 1) { throw "Expected $name.sha256 in this release." }

$root = Join-Path ([IO.Path]::GetTempPath()) ("emuwarden-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $zip = Join-Path $root $name
    $dest = Join-Path $root 'package'
    Invoke-WebRequest -UseBasicParsing -Uri $checks[0].browser_download_url -OutFile "$zip.sha256"
    $record = [IO.File]::ReadAllText("$zip.sha256").Trim()
    $pattern = '^([a-fA-F0-9]{64})(?:[ \t]+\*?' + [regex]::Escape($name) + ')?$'
    if ($record -cnotmatch $pattern) { throw 'Invalid SHA-256 record.' }
    $expected = $Matches[1]
    Invoke-WebRequest -UseBasicParsing -Uri $archives[0].browser_download_url -OutFile $zip
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($zip)
    try {
        $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
    } finally {
        $stream.Dispose()
        $sha.Dispose()
    }
    if ($actual -ine $expected) {
        throw 'SHA-256 mismatch. Installation stopped.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $dest)
    Push-Location -LiteralPath $dest
    try {
        & .\install.cmd
        if ($LASTEXITCODE -ne 0) { throw "install.cmd failed ($LASTEXITCODE)" }
    } finally { Pop-Location }
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
