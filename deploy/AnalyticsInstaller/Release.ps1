using namespace System.IO.Compression

function Get-ReleaseDigest([byte[]] $Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Read-ReleaseAsset($Release, [string] $Name) {
    if (!$Release.Hashes.ContainsKey($Name)) { throw "Missing manifest checksum for $Name." }
    $path = Join-Path $Release.Directory $Name
    if (![IO.File]::Exists($path)) { throw "Missing release asset: $Name." }
    # Consume the bytes we checked. Never reopen a package or SQL file after approval.
    $bytes = [IO.File]::ReadAllBytes($path)
    if (!$bytes.Length -or (Get-ReleaseDigest $bytes) -ne $Release.Hashes[$Name]) {
        throw "Checksum mismatch for $Name. Obtain the original release bytes, not a working-tree copy."
    }
    return ,$bytes
}

function Read-AnalyticsRelease([string] $Directory, [string] $ExpectedHash, [string] $Action) {
    $folder = Get-Item -LiteralPath $Directory
    if ($folder -isnot [IO.DirectoryInfo]) { throw 'Select a local release directory.' }
    $path = Join-Path $folder.FullName 'release-manifest.json'
    if (![IO.File]::Exists($path)) { throw 'Missing release-manifest.json in the release directory.' }
    $bytes = [IO.File]::ReadAllBytes($path)
    $hash = Get-ReleaseDigest $bytes
    if ($ExpectedHash -and $hash -ne $ExpectedHash) { throw 'The release manifest does not match the approved SHA-256.' }
    $manifest = Read-InstallerJson $bytes 'release manifest'
    if ($manifest['commit'] -isnot [string] -or $manifest.commit -notmatch '\A[0-9a-f]{40}\z' -or
        $manifest['assets'] -isnot [array] -or $manifest['migrations'] -isnot [array]) {
        throw 'Invalid release manifest. Expected commit, assets and migrations.'
    }
    $release = @{ Directory = $folder.FullName; Commit = $manifest.commit; Hash = $hash; Hashes = @{}; Steps = @() }
    foreach ($asset in $manifest.assets) {
        if ($asset -isnot [hashtable] -or $asset['name'] -isnot [string] -or $asset.name -notmatch '\A[\w.-]+\z' -or
            $asset['sha256'] -isnot [string] -or $asset.sha256 -notmatch '\A[0-9a-f]{64}\z' -or $release.Hashes.ContainsKey($asset.name)) {
            throw 'Invalid or duplicate release asset.'
        }
        $release.Hashes[$asset.name] = $asset.sha256
    }

    if ($Action -ne 'DeployContent') {
        # The release can also contain sizing queries, repairs and edits to old scripts.
        # Only an unambiguous, contiguous chain of reviewed migration pairs is runnable.
        $ids = @(foreach ($source in $manifest.migrations) {
            if ($source -isnot [string] -or $source -cnotmatch '\Asrc/AnalyticsEngine/Common/Entities/Migrations/([0-9]{15}_\w+)\.cs\z') {
                throw 'Unrecognised migration in release manifest. Request a DBA review.'
            }
            $Matches[1]
        })
        $manual = @($release.Hashes.Keys | Where-Object { $_ -like '*.manual.sql' })
        if ($manual.Count -ne $ids.Count -or @($ids | Sort-Object -Unique).Count -ne $ids.Count) {
            throw 'Manual SQL assets do not match the release migrations. Request a DBA review.'
        }
        if (!$ids.Count -and $Action -like '*Database') { throw 'No incremental SQL in this release. This is not a database initialiser.' }
        $last = $null
        foreach ($id in ($ids | Sort-Object)) {
            $name = "$id.manual.sql"
            $sql = [Text.UTF8Encoding]::new($false, $true).GetString((Read-ReleaseAsset $release $name)).TrimStart([char]0xFEFF)
            $references = @([regex]::Matches($sql, "'([0-9]{15}_\w+)'") |
                ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            if ($references.Count -ne 2 -or $references[1] -cne $id -or ($last -and $references[0] -cne $last) -or
                $sql -match '(?im)^[ \t]*(?:USE\s|:|!!|GO[ \t]+\S)') {
                throw "Unsupported script or broken predecessor chain at $id. Use the DBA route."
            }
            if ($release.Hashes.ContainsKey("$id.sizing.sql")) {
                $null = Read-ReleaseAsset $release "$id.sizing.sql"
                Write-Host "  Sizing        Run $id.sizing.sql separately before maintenance."
            }
            $release.Steps += @{ Id = $id; Previous = $references[0]; Sql = $sql }
            $last = $id
        }
    }
    if ($Action -in 'Review','DeployContent') {
        $release.Package = New-AnalyticsPackage $release
        Write-Host '  Packages      Website and both WebJobs verified and assembled in memory.'
    }
    return $release
}

function New-AnalyticsPackage($Release) {
    # Mirror InstallAppServiceContentsTask.BuildDeploymentPackage. Do not extract to disk.
    $components = @(
        @{ Name = 'Website.zip'; Root = 'Web'; Files = @('Web.config','bin/Web.AnalyticsWeb.dll','Scripts/portal/build/index.html') }
        @{ Name = 'Office365ActivityImporter.zip'; Root = 'Office365ActivityImporter'; Files = @('settings.job','SPOInsights.WebJob.Office365ActivityImport.exe') }
        @{ Name = 'AppInsightsImporter.zip'; Root = 'AppInsightsImporter'; Files = @('settings.job','SPOInsights.WebJob.AppInsightsImporter.exe') }
    )
    $buffer = [IO.MemoryStream]::new()
    $output = [ZipArchive]::new($buffer, [ZipArchiveMode]::Create, $true)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    try {
        foreach ($component in $components) {
            $root = $component.Root
            $prefix = if ($root -eq 'Web') { '' } else { "app_data/jobs/continuous/$root/" }
            $source = [IO.MemoryStream]::new((Read-ReleaseAsset $Release $component.Name), $false)
            $zip = [ZipArchive]::new($source, [ZipArchiveMode]::Read)
            try {
                foreach ($entry in $zip.Entries) {
                    $path = $entry.FullName.Replace('\','/')
                    if ($path.EndsWith('/')) { continue }
                    if (!$path.StartsWith("$root/", [StringComparison]::Ordinal) -or
                        $path -match '[:\p{C}]|//|[. ](?:/|$)') { throw "Unexpected archive path in $($component.Name)." }
                    $relative = $path.Substring($root.Length + 1)
                    $target = $prefix + $relative
                    if (!$seen.Add($target) -or (!$prefix -and $relative -like 'app_data/jobs/*')) {
                        throw "Conflicting deployment path in $($component.Name)."
                    }
                    if ($relative -in $component.Files -and !$entry.Length) { throw "Empty $relative in $($component.Name)." }
                    $from = $entry.Open()
                    $destination = $output.CreateEntry($target, [CompressionLevel]::Fastest)
                    $destination.LastWriteTime = $entry.LastWriteTime
                    $to = $destination.Open()
                    try { $from.CopyTo($to) } finally { $from.Dispose(); $to.Dispose() }
                }
                foreach ($required in $component.Files) {
                    if (!$seen.Contains($prefix + $required)) { throw "Missing $required in $($component.Name)." }
                }
            } finally { $zip.Dispose(); $source.Dispose() }
        }
    } finally { $output.Dispose(); $buffer.Dispose() }
    return ,$buffer.ToArray()
}
