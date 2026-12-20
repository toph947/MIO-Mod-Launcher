#Requires -Version 7.3
<#
.SYNOPSIS
Previews appending an official NativeMapTeleport player ZIP to the launcher catalog.
.EXAMPLE
.\tools\Add-TeleportRelease.ps1 -ZipPath .\NativeMapTeleport-0.2.9.zip
.EXAMPLE
.\tools\Add-TeleportRelease.ps1 -ZipPath .\NativeMapTeleport-0.2.9.zip -Write
.PARAMETER ExpectedZipSha256
Optional SHA-256 from an independently trusted source for the release ZIP.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [string]$ZipPath,
    [string]$CatalogPath = (Join-Path $PSScriptRoot '../catalog/v1.json'),
    [ValidatePattern('\A[0-9a-fA-F]{64}\z')]
    [string]$ExpectedZipSha256,
    [switch]$Write
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$modId = 'local.mio.native-map-teleport'
$dllName = 'NativeMapTeleport.dll'
$compatName = 'runtime-compatibility.json'

function Assert-UniqueJsonKeys([Text.Json.JsonElement]$element) {
    switch ($element.ValueKind) {
        Object {
            $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($property in $element.EnumerateObject()) {
                if (!$keys.Add($property.Name)) { throw "Duplicate JSON key: $($property.Name)" }
                Assert-UniqueJsonKeys $property.Value
            }
        }
        Array {
            foreach ($item in $element.EnumerateArray()) { Assert-UniqueJsonKeys $item }
        }
    }
}

function Read-JsonBytes([byte[]]$bytes) {
    $text = $utf8.GetString($bytes)
    if ($text.StartsWith("`u{FEFF}", [StringComparison]::Ordinal)) { $text = $text.Substring(1) }
    $document = [Text.Json.JsonDocument]::Parse($text, [Text.Json.JsonDocumentOptions]::new())
    try { Assert-UniqueJsonKeys $document.RootElement }
    finally { $document.Dispose() }
    ConvertFrom-Json -InputObject $text -AsHashtable -NoEnumerate
}

function Get-Sha256([byte[]]$bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
}

function Read-ZipEntry([IO.Compression.ZipArchiveEntry]$entry) {
    $stream = $entry.Open()
    try {
        # Read at most the declared length plus one byte, even if the ZIP is malformed.
        $bytes = [byte[]]::new([int]$entry.Length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $count = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($count -eq 0) { throw "Truncated ZIP entry: $($entry.FullName)" }
            $offset += $count
        }
        if ($stream.ReadByte() -ne -1) { throw "Invalid ZIP entry length: $($entry.FullName)" }
        return ,$bytes
    } finally {
        $stream.Dispose()
    }
}

function Assert-Assembly([byte[]]$bytes, [string]$version, [string]$compatHash) {
    $stream = [IO.MemoryStream]::new($bytes, $false)
    $pe = $null
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $assembly = $metadata.GetAssemblyDefinition()
        if ($metadata.GetString($assembly.Name) -cne 'NativeMapTeleport') {
            throw 'The DLL assembly name must be NativeMapTeleport.'
        }
        $versions = @(
            foreach ($handle in $assembly.GetCustomAttributes()) {
                $attribute = $metadata.GetCustomAttribute($handle)
                if ($attribute.Constructor.Kind -ne [Reflection.Metadata.HandleKind]::MemberReference) { continue }
                $member = $metadata.GetMemberReference([Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
                if ($member.Parent.Kind -ne [Reflection.Metadata.HandleKind]::TypeReference) { continue }
                $type = $metadata.GetTypeReference([Reflection.Metadata.TypeReferenceHandle]$member.Parent)
                if ($metadata.GetString($type.Namespace) -ceq 'System.Reflection' -and
                    $metadata.GetString($type.Name) -ceq 'AssemblyInformationalVersionAttribute') {
                    $value = $metadata.GetBlobReader($attribute.Value)
                    if ($value.ReadUInt16() -ne 1) { throw 'Invalid DLL version metadata.' }
                    $value.ReadSerializedString()
                }
            }
        )
        if ($versions.Count -ne 1 -or $versions[0] -cne $version) {
            throw "The DLL informational version must equal the ZIP version: $version."
        }

        $expectedResource = "NativeMapTeleport.$compatName"
        $resources = @(
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if ($metadata.GetString($resource.Name) -ceq $expectedResource) { $resource }
            }
        )
        if ($resources.Count -ne 1 -or !$resources[0].Implementation.IsNil) {
            throw "The DLL must embed $expectedResource."
        }
        $directory = $pe.PEHeaders.CorHeader.ResourcesDirectory
        $offset = [int]$resources[0].Offset
        $reader = $pe.GetSectionData($directory.RelativeVirtualAddress).GetReader($offset, $directory.Size - $offset)
        $length = $reader.ReadInt32()
        if ($length -lt 1 -or $length -gt $reader.RemainingBytes -or
            (Get-Sha256 ($reader.ReadBytes($length))) -cne $compatHash) {
            throw "The compatibility table in the DLL differs from the packaged $compatName."
        }
    } finally {
        if ($null -ne $pe) { $pe.Dispose() }
        $stream.Dispose()
    }
}

# Compile the repository's parser so the script and launcher apply the same feed rules.
$repo = Split-Path -Parent $PSScriptRoot
$types = Add-Type -Path (Join-Path $repo 'Catalog.cs'), (Join-Path $repo 'Feed.cs') -PassThru
$feedType = $types | Where-Object FullName -CEQ 'MioLauncher.Feed'
$catalogType = $types | Where-Object FullName -CEQ 'MioLauncher.Catalog'
$gameHash = $catalogType::GameHash
$expectedFiles = [ordered]@{
    'mio.exe' = $gameHash
    'mio-mod-loader/MioBinds.dll' = $catalogType::LoaderFiles['mio-mod-loader/MioBinds.dll']
    'mio-mod-loader/MioModLoader.dll' = $catalogType::LoaderFiles['mio-mod-loader/MioModLoader.dll']
    'mio-mod-loader/PolyHook2.NET.dll' = $catalogType::LoaderFiles['mio-mod-loader/PolyHook2.NET.dll']
    'mods/MioModdingApi/MioModdingApi.dll' = $catalogType::ApiFiles['MioModdingApi.dll']
}

$zipFile = Get-Item -LiteralPath $ZipPath
if ($zipFile -isnot [IO.FileInfo] -or $zipFile.Name -cnotmatch '\ANativeMapTeleport-(?<version>[0-9A-Za-z.+-]{1,100})\.zip\z') {
    throw 'Expected the official player ZIP name NativeMapTeleport-<version>.zip.'
}
$version = $Matches.version
$catalogItem = Get-Item -LiteralPath $CatalogPath
if ($catalogItem -isnot [IO.FileInfo] -or ($catalogItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'CatalogPath must name an ordinary catalog file.'
}
$catalogFile = $catalogItem.FullName
if ($catalogItem.Length -gt 64KB) { throw 'The catalog exceeds the launcher size limit.' }
$original = [IO.File]::ReadAllBytes($catalogFile)
$catalog = Read-JsonBytes $original
if ($catalog['schema'] -isnot [long] -or $catalog['schema'] -ne 1 -or
    $catalog['revision'] -isnot [long] -or $catalog['revision'] -lt 1 -or $catalog['revision'] -ge [int]::MaxValue -or
    $catalog['gameSha256'] -ne $gameHash -or $catalog['loaderVersion'] -cne '2.0.3' -or $catalog['apiVersion'] -cne '2.0.3' -or
    $catalog['mods'][$modId] -isnot [array]) {
    throw 'Expected the v1 catalog for r21756 and Loader/API 2.0.3.'
}
$history = $catalog['mods'][$modId]

$source = [IO.File]::OpenRead($zipFile.FullName)
$zip = $null
try {
    if ($source.Length -eq 0 -or $source.Length -gt 4MB) { throw 'The player ZIP exceeds the launcher size limit or is empty.' }
    $zipHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source))
    if ($ExpectedZipSha256 -and $zipHash -ne $ExpectedZipSha256) { throw 'ZIP SHA-256 differs from ExpectedZipSha256.' }
    $source.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($source, [IO.Compression.ZipArchiveMode]::Read, $true)
    $entries = @{}
    $expandedLength = 0L
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName
        $expandedLength += $entry.Length
        if ($name -notmatch '\A[A-Za-z0-9_-][A-Za-z0-9_.-]*\z' -or $entries.ContainsKey($name) -or
            $entry.Length -gt 4MB -or $expandedLength -gt 32MB) {
            throw "Invalid or duplicate player ZIP entry: $name"
        }
        $entries.Add($name, $entry)
    }
    foreach ($name in 'FILES.json', 'mod.json', $dllName, $compatName) {
        if (!$entries.ContainsKey($name) -or $entries[$name].FullName -cne $name) { throw "Missing ZIP entry: $name" }
    }

    $files = Read-JsonBytes (Read-ZipEntry $entries['FILES.json'])
    if ($files -isnot [array] -or $files.Count -ne ($entries.Count - 1)) {
        throw 'FILES.json must list all player ZIP entries except itself.'
    }
    $hashes = @{}
    $payload = @{}
    foreach ($file in $files) {
        $name = $file['path']
        if ($name -isnot [string] -or $name -eq 'FILES.json' -or !$entries.ContainsKey($name) -or
            $entries[$name].FullName -cne $name -or $hashes.ContainsKey($name)) {
            throw "Invalid or duplicate FILES.json path: $name"
        }
        $bytes = Read-ZipEntry $entries[$name]
        $hash = Get-Sha256 $bytes
        if ($file['bytes'] -isnot [long] -or $bytes.Length -ne $file['bytes'] -or $hash -ne $file['sha256']) {
            throw "FILES.json mismatch: $name"
        }
        $hashes.Add($name, $hash)
        if ($name -cin 'mod.json', $dllName, $compatName) { $payload.Add($name, $bytes) }
    }

    $manifest = Read-JsonBytes $payload['mod.json']
    if ($manifest['id'] -cne $modId -or $manifest['main'] -cne $dllName -or
        $manifest['dependencies'] -isnot [array] -or $manifest['dependencies'].Count -ne 1 -or
        $manifest['dependencies'][0] -cne $catalogType::ApiId -or
        ($manifest.Contains('version') -and $manifest['version'] -cne $version)) {
        throw 'mod.json identity, dependency, or version does not match the player release.'
    }

    $compat = Read-JsonBytes $payload[$compatName]
    if ($compat['schemaVersion'] -isnot [long] -or $compat['schemaVersion'] -ne 1 -or $compat['platform'] -cne 'windows-x64' -or
        $compat['game']['steamAppId'] -cne '1672810' -or $compat['game']['steamBuildId'] -cne '22054367' -or
        $compat['game']['displayBuild'] -cne 'r21756' -or $compat['files'] -isnot [array] -or
        $compat['files'].Count -ne $expectedFiles.Count) {
        throw 'Invalid compatibility table for the supported Steam r21756 build.'
    }
    foreach ($file in $compat['files']) {
        $path = $file['path']
        if ($path -cnotin $expectedFiles.Keys -or $file['sha256'] -ne $expectedFiles[$path]) {
            throw "Unexpected or incompatible runtime file in ${compatName}: $path"
        }
        $expectedFiles.Remove($path)
    }
    Assert-Assembly $payload[$dllName] $version $hashes[$compatName]
} finally {
    if ($null -ne $zip) { $zip.Dispose() }
    $source.Dispose()
}

$release = [ordered]@{
    version = $version
    zipSha256 = $zipHash
    dllSha256 = $hashes[$dllName]
    jsonSha256 = $hashes['mod.json']
}
$catalog['mods'][$modId] = @($release) + $history
$catalog['revision'] += 1
$json = (ConvertTo-Json -InputObject $catalog -Depth 8).Replace("`r`n", "`n") + "`n"
$updated = $utf8.GetBytes($json)
$candidate = $feedType::Parse($updated)
$latest = $candidate.Latest | Where-Object Id -CEQ $modId
if ($latest.Version -cne $version) { throw "The ZIP version must be newer than every recorded version ($($latest.Version))." }

if ($Write) {
    $directory = [IO.Path]::GetDirectoryName($catalogFile)
    $temporary = Join-Path $directory ('.catalog-' + [guid]::NewGuid().ToString('N') + '.tmp')
    # Serialize writes to this catalog from other invocations of this tool.
    $lockName = 'MioLauncherCatalog-' + (Get-Sha256 ($utf8.GetBytes($catalogFile.ToUpperInvariant())))
    $mutex = [Threading.Mutex]::new($false, $lockName)
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(10000) }
        catch [Threading.AbandonedMutexException] { $locked = $true }
        if (!$locked) { throw 'Another catalog update is still running. Retry after it finishes.' }
        [IO.File]::WriteAllBytes($temporary, $updated)
        if ((Get-Sha256 ([IO.File]::ReadAllBytes($catalogFile))) -cne (Get-Sha256 $original)) {
            throw 'The catalog changed during validation. Retry with the current file.'
        }
        [IO.File]::Replace($temporary, $catalogFile, [NullString]::Value)
    } finally {
        [IO.File]::Delete($temporary)
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

[pscustomobject]@{
    Written = [bool]$Write
    CatalogPath = $catalogFile
    Revision = $catalog['revision']
    Version = $version
    ZipSha256 = $zipHash
    DllSha256 = $release.dllSha256
    JsonSha256 = $release.jsonSha256
}
