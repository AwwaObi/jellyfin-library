param(
    [Parameter(Mandatory = $true)][string]$Inbox,
    [Parameter(Mandatory = $true)][string]$Shows,
    [Parameter(Mandatory = $true)][string]$StateDirectory,
    [string]$Server = 'http://127.0.0.1:8096',
    [string]$ServerShows,
    [string]$TokenPath,
    [string]$OtherLibraries,
    [switch]$NoOpen,
    [switch]$ListSeries,
    [string]$SeriesId,
    [string]$LibraryId,
    [switch]$Structured
)

$ErrorActionPreference = 'Stop'
$Inbox = (Get-Item -LiteralPath $Inbox).FullName
$Shows = (Get-Item -LiteralPath $Shows).FullName
$server = $Server.TrimEnd('/')
if (-not $ServerShows) { $ServerShows = $Shows }
$serverShowsRoot = $ServerShows.Replace('\', '/').TrimEnd('/')
if (-not $TokenPath) { $TokenPath = Join-Path $StateDirectory 'jellyfin-session.dpapi' }
$reportPath = Join-Path $Inbox 'Subtitle Report.txt'
$encoding = New-Object Text.UTF8Encoding($true)

function Write-Report([string[]]$Lines) {
    [IO.File]::WriteAllLines($reportPath,$Lines,$encoding)
    if (-not $NoOpen) { Start-Process -FilePath $reportPath -WindowStyle Normal }
}

function Convert-ToLocalLibraryPath([string]$Path) {
    if (-not $Path) { return }
    $prefix = $serverShowsRoot + '/'
    $normalized = $Path.Replace('\', '/')
    if (-not $normalized.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return }
    $relative = $normalized.Substring($prefix.Length)
    if ($relative -match '(^|/)\.{1,2}(/|$)|[:*?"<>|]') { return }
    try {
        $localPath = [IO.Path]::GetFullPath((Join-Path $Shows $relative.Replace('/', '\')))
        if ($localPath.StartsWith("$Shows\", 'OrdinalIgnoreCase')) { return $localPath }
    } catch [ArgumentException] {}
}

try {
    Add-Type -AssemblyName System.Security
    $encrypted = [Convert]::FromBase64String([IO.File]::ReadAllText($tokenPath).Trim())
    $bytes = [Security.Cryptography.ProtectedData]::Unprotect($encrypted,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        $client = 'MediaBrowser Client="Episode Inbox", Device="Windows", DeviceId="episode-inbox-windows", Version="1.1"'
        $headers = @{Authorization=($client + ', Token="' + [Text.Encoding]::UTF8.GetString($bytes) + '"')}
        $libraries = Invoke-RestMethod "$server/Library/VirtualFolders" -Headers $headers -MaximumRedirection 0 -TimeoutSec 8
        # The main library first, then the other TV libraries the sorter searches.
        $roots = @([pscustomobject]@{ Shows = $Shows; ServerShows = $ServerShows })
        if ($OtherLibraries) {
            foreach ($entry in (ConvertFrom-Json $OtherLibraries)) {
                try { $roots += [pscustomobject]@{ Shows = (Get-Item -LiteralPath $entry.Shows).FullName.TrimEnd('\'); ServerShows = [string]$entry.ServerShows } }
                catch { continue }
            }
        }
        $catalog = [Collections.Generic.List[object]]::new()
        $found = [Collections.Generic.List[object]]::new()
        foreach ($root in $roots) {
            $Shows = $root.Shows
            $ServerShows = if ($root.ServerShows) { $root.ServerShows } else { $root.Shows }
            $serverShowsRoot = $ServerShows.Replace('\', '/').TrimEnd('/')
            $library = $libraries | Where-Object {
                $kind = [string]$_.CollectionType
                $paths = @($_.Locations | Where-Object { $_ } | ForEach-Object { $_.Replace('\','/').TrimEnd('/') })
                ($kind -in 'tvshows','mixed','') -and $(if ($ServerShows.StartsWith('/')) { $paths -ccontains $serverShowsRoot } else { $paths -contains $serverShowsRoot })
            } | Sort-Object { $_.CollectionType -ne 'tvshows' } | Select-Object -First 1
            if (-not $library.ItemId) {
                if ($root -eq $roots[0]) { throw 'No TV Shows or Mixed library matches this folder. Use Find Library in the destination settings.' }
                continue
            }
            $id = [guid]::Parse($library.ItemId).ToString('N')
            if ($ListSeries) {
                $showsList = (Invoke-RestMethod "$server/Items?parentId=$id&recursive=true&includeItemTypes=Series&enableUserData=false" -Headers $headers -MaximumRedirection 0 -TimeoutSec 30).Items
                foreach($show in $showsList) {
                    if ($show.Id -and $show.Name) {
                        $catalog.Add(@{Name=[string]$show.Name; Id=[guid]::Parse($show.Id).ToString('N'); Library=$id; Folder=$root.ServerShows})
                    }
                }
                continue
            }
            if ($SeriesId) {
                if ($id -ne $LibraryId) { continue }
                $id=[guid]::Parse($SeriesId).ToString('N')
            }
            $items = (Invoke-RestMethod "$server/Items?parentId=$id&recursive=true&includeItemTypes=Episode&fields=Path,MediaStreams&enableUserData=false" -Headers $headers -MaximumRedirection 0 -TimeoutSec 20).Items
            # Each library's paths are turned into Windows paths while its folders are current.
            foreach ($item in @($items)) {
                $localPath = Convert-ToLocalLibraryPath $item.Path
                if ($localPath -and (Test-Path -LiteralPath $localPath -PathType Leaf)) {
                    $found.Add(($item | Add-Member -NotePropertyName LocalPath -NotePropertyValue $localPath -PassThru))
                }
            }
        }
    } finally {
        [Array]::Clear($bytes,0,$bytes.Length)
        $headers = $null
    }
} catch {
    if(-not $ListSeries -and -not $SeriesId){Write-Report @('Unable to check subtitles.', 'Check that Jellyfin is running and that the episode sorter is connected to your account.', $_.Exception.Message)}
    throw
}

if($ListSeries){ @{ Catalog=$catalog.ToArray() } | ConvertTo-Json -Depth 4 -Compress; return }
$byFolder = @{}
$withoutExternal = [Collections.Generic.List[string]]::new()
$withoutAny = [Collections.Generic.List[string]]::new()
$localNotIndexed = [Collections.Generic.List[string]]::new()
$rows = [Collections.Generic.List[object]]::new()
$episodes = @($found | Sort-Object SeriesName,ParentIndexNumber,IndexNumber,Name)

foreach ($episode in $episodes) {
    $tracks = @($episode.MediaStreams | Where-Object Type -EQ 'Subtitle')
    $external = @($tracks | Where-Object IsExternal)
    $tracks = @($tracks | Where-Object { -not $_.IsExternal })

    $number = if ($null -ne $episode.ParentIndexNumber -and $null -ne $episode.IndexNumber) {
        'S{0:D2}E{1:D2}' -f $episode.ParentIndexNumber,$episode.IndexNumber
    } else { 'Not indexed' }
    $entry = "$($episode.SeriesName) | $number | $($episode.Name)"
    $absolute = $null
    $nfo = [IO.Path]::ChangeExtension($episode.LocalPath,'.nfo')
    if (-not $external.Count -and (Test-Path -LiteralPath $nfo -PathType Leaf)) {
        $metadata = Get-Content -LiteralPath $nfo -Raw -ErrorAction SilentlyContinue
        if ($metadata -match 'Episode Inbox: original absolute episode (\d+)') {
            $absolute = [int]$Matches[1]
            $entry += " | Absolute episode number: $absolute"
        }
    }
    $languages = @($tracks | ForEach-Object Language | Where-Object { $_ } | Sort-Object -Unique)
    if ($languages.Count) { $entry += " | Embedded subtitles: $($languages -join ', ')" }
    elseif ($tracks.Count) { $entry += ' | Embedded subtitles: language unknown' }
    elseif (-not $external.Count) { $withoutAny.Add($entry) }

    $folder = [IO.Path]::GetDirectoryName($episode.LocalPath)
    if (-not $byFolder.ContainsKey($folder)) {
        $byFolder[$folder] = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Extension -In '.ass','.srt','.ssa','.vtt','.sub','.sup','.smi')
    }
    $stem = [IO.Path]::GetFileNameWithoutExtension($episode.LocalPath)
    $local = @($byFolder[$folder] | Where-Object { $_.BaseName -eq $stem -or $_.BaseName.StartsWith("$stem.",'OrdinalIgnoreCase') })
    if ($external.Count) { } elseif ($local.Count) {
        $localNotIndexed.Add("$entry | Files: $($local.Name -join ', ')")
    } else {
        $withoutExternal.Add($entry)
    }
    if ($Structured) {
        $rows.Add([pscustomobject]@{
            Series=$episode.SeriesName; Season=$episode.ParentIndexNumber; Number=$number; AbsoluteNumber=$absolute
            Title=$episode.Name; Embedded=$languages; HasEmbedded=($tracks.Count -gt 0); HasUnindexedFile=($local.Count -gt 0 -and -not $external.Count)
            External=($external.Count -gt 0 -or $local.Count -gt 0)
            Sidecars=@($local | Where-Object { $_.Extension -in '.srt','.ass' } | ForEach-Object { $_.Name.Substring($stem.Length+1) })
            VideoPath=$episode.LocalPath
        })
    }
}

$lines = [Collections.Generic.List[string]]::new()
$lines.Add('Jellyfin Subtitle Report')
$lines.Add("Scan time: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
$lines.Add("Episodes scanned: $($episodes.Count)")
$lines.Add('')
$lines.Add("Episodes without external subtitle files ($($withoutExternal.Count))")
if ($withoutExternal.Count) { $lines.AddRange($withoutExternal) } else { $lines.Add('None.') }
$lines.Add('')
$lines.Add("Subtitle files present on disk but not indexed by Jellyfin ($($localNotIndexed.Count))")
if ($localNotIndexed.Count) { $lines.AddRange($localNotIndexed) } else { $lines.Add('None.') }
$lines.Add('')
$lines.Add("Episodes without any subtitle tracks in Jellyfin ($($withoutAny.Count))")
if ($withoutAny.Count) { $lines.AddRange($withoutAny) } else { $lines.Add('None.') }
if(-not $SeriesId){Write-Report $lines.ToArray()}
$summary = @{Episodes=$episodes.Count;MissingExternal=$withoutExternal.Count;UnindexedSidecars=$localNotIndexed.Count;NoTrack=$withoutAny.Count}
if ($Structured) { $summary.Rows = $rows.ToArray() }
$summary | ConvertTo-Json -Depth 5 -Compress
