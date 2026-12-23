param(
    [string]$Output = (Join-Path $PSScriptRoot '..\..\artifacts'),
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$plugin = Join-Path $PSScriptRoot 'plugin\com.kiisum.rawr.sdPlugin'
$staging = Join-Path ([IO.Path]::GetTempPath()) ('rawr-streamdeck-' + [Guid]::NewGuid().ToString('N'))
$folder = Join-Path $staging 'com.kiisum.rawr.sdPlugin'

New-Item -ItemType Directory -Force $folder | Out-Null
Copy-Item (Join-Path $plugin '*') $folder -Recurse
if ($Version) {
    $parts = [Version]$Version
    $stamp = '{0}.{1}.{2}.{3}' -f $parts.Major, $parts.Minor, [Math]::Max($parts.Build, 0), [Math]::Max($parts.Revision, 0)
    $manifest = Join-Path $folder 'manifest.json'
    $json = [IO.File]::ReadAllText($manifest) -replace '("Version":\s*")[^"]+', ("`${1}" + $stamp)
    [IO.File]::WriteAllText($manifest, $json)
}
dotnet publish (Join-Path $PSScriptRoot 'Rawr.StreamDeck.csproj') -c Release -o $folder --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

New-Item -ItemType Directory -Force $Output | Out-Null
$target = Join-Path (Resolve-Path $Output) 'com.kiisum.rawr.streamDeckPlugin'
if (Test-Path $target) { Remove-Item $target }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($target, [IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem $staging -Recurse -File | ForEach-Object {
        $entry = $_.FullName.Substring($staging.Length + 1).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
    }
}
finally {
    $zip.Dispose()
}
Remove-Item $staging -Recurse -Force
Write-Host ("{0}: {1:N1} MB" -f $target, ((Get-Item $target).Length / 1MB))
