param(
    [Parameter(Mandatory = $true)][string]$Inbox,
    [Parameter(Mandatory = $true)][string]$Shows,
    [Parameter(Mandatory = $true)][string]$StateDirectory,
    [string]$Server = 'http://127.0.0.1:8096',
    [string]$ServerShows,
    [string]$ShowsLabel = 'Anime',
    [string]$OtherLibraries,
    # The Movies library: movie subtitles in the Inbox go beside their movie there (Find-MovieVideo).
    [string]$Movies,
    [string]$MoviesLabel = 'Movies',
    [string]$TokenPath,
    [string]$IntegrationEventsFile,
    [string]$UploadShare,
    [string]$TransferScript,
    [ValidateRange(2, 300)][int]$IntervalSeconds = 8,
    [ValidateRange(0, 86400)][int]$RunForSeconds = 0,
    [string[]]$RepairEpisodePaths = @(),
    [string[]]$RepairSubtitlePaths = @(),
    [switch]$Refresh,
    [switch]$NoPrompt,
    [switch]$Report,
    [switch]$Once,
    # Files the app copied into the Inbox itself: complete, so they need no settling time.
    [string]$ReadyList,
    # Prints "##P|stage|current|total|percent|name" lines for the app's progress bar.
    [switch]$ProgressLines,
    # Looks up missing episode titles for every show in the main library (slow); otherwise only changed shows.
    [switch]$FullTitleScan,
    # Tries the files in UNFOUND again now instead of waiting for the 6-hour retry.
    [switch]$RetryUnfound,
    # Files left in the Inbox from before that the user has not agreed to sort: this run leaves them alone.
    [string]$OnlyList,
    [switch]$ManualReplace,
    [string]$SkipList,
    [string]$TimingPath,
    [switch]$PreviewOnly,
    [switch]$UndoTiming,
    [ValidateRange(-180000,180000)][int]$DelayMs=0,
    [ValidateSet('All','Arabic','English')][string]$Track='All',
    # A list of episode videos whose subtitles already in the library are synced again (Subtitles tab).
    [string]$SyncList
)

$ErrorActionPreference = 'Stop'
if ($TimingPath) {
    Add-Type -Path $TimingPath
    [SubtitleTiming]::CacheDirectory = Join-Path $StateDirectory 'TimingCache'
}
if ($SyncList -and -not $TimingPath) { throw 'Timing component is missing.' }
# The upload script also holds the list of half-made files (Add-PartialFile), used without uploads too.
if (-not $TransferScript) { $TransferScript = Join-Path $PSScriptRoot 'send-protected-media.ps1' }
if ($UploadShare -and -not (Test-Path -LiteralPath $TransferScript -PathType Leaf)) { throw 'The upload component is missing.' }
# Dot-sourcing binds the upload script's own parameters here too, so the shared -ProgressLines switch is kept.
if (Test-Path -LiteralPath $TransferScript -PathType Leaf) {
    $keepProgressLines = [bool]$ProgressLines
    . $TransferScript
    $ProgressLines = $keepProgressLines
    # Its other parameters are left here as typed variables ([string]$Library ...). PowerShell names ignore
    # case, so a later "$library" holding a library object would be turned into text: remove them.
    Remove-Variable -Name Upload, Library, Root, Source, Destination, Batch, Journal -Scope Script -Force -ErrorAction SilentlyContinue
} else {
    function Add-PartialFile { }
    function Remove-PartialFile { }
    function Clear-PartialFiles { }
}
$partialJournal = Join-Path $StateDirectory 'partial-files.txt'
$videoExtensions = '.mkv','.mp4','.m4v','.avi','.mov','.webm','.wmv','.ts','.m2ts','.mpg','.mpeg'
$subtitleExtensions = '.srt','.ass'
$subtitleFlags = 'default','forced','foreign','sdh','cc','hi'
$subtitleLanguageNames = @{arabic='ar'; english='en'; japanese='ja'; french='fr'; spanish='es'; korean='ko'; chinese='zh'; german='de'; turkish='tr'}
$subtitleLanguages = @{}
foreach ($culture in [Globalization.CultureInfo]::GetCultures([Globalization.CultureTypes]::NeutralCultures)) {
    if ($culture.Name) {
        $subtitleLanguages[$culture.TwoLetterISOLanguageName] = $true
        $subtitleLanguages[$culture.ThreeLetterISOLanguageName] = $true
    }
}
$seen = @{}
# Seconds spent reading both copies of a file to compare them (a same-size duplicate, a finished upload).
$verifySeconds = 0.0
$uploadQueue = New-Object 'System.Collections.Generic.List[object]'
$readyFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
if ($ReadyList -and (Test-Path -LiteralPath $ReadyList -PathType Leaf)) {
    foreach ($line in Get-Content -LiteralPath $ReadyList -Encoding UTF8) { if ($line) { [void]$readyFiles.Add($line.Trim()) } }
}
$allowed = @{}
if ($OnlyList) {
    foreach ($key in [IO.File]::ReadAllLines($OnlyList)) {
        $fields=$key.Split('|')
        if ($fields.Count -ne 3) { throw 'Invalid selection record.' }
        $allowed[$fields[0]]=$key
    }
}
$skipFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
if ($SkipList -and (Test-Path -LiteralPath $SkipList -PathType Leaf)) {
    foreach ($line in Get-Content -LiteralPath $SkipList -Encoding UTF8) { if ($line) { [void]$skipFiles.Add($line.Trim()) } }
}
$diagnosed = @{}
$folderCache = $null
# TVmaze's TVDB id for a show name, asked once per run (0 = none found).
$tvdbLookups = @{}
$listingCache = @{}
$ffprobeMissingNoted = $false
$diagnosticBuffer = $null
$lastSearchNote = ''
$episodeCatalogs = @{}
$movieSubtitlesAdded = $false
$statusFile = Join-Path $StateDirectory 'status.txt'
$logFile = Join-Path $StateDirectory 'activity.log'
$diagnosticFile = Join-Path $StateDirectory 'sort-diagnostic.log'
# Problems already written to the diagnostic log (file name|size, then a hash of its lines), kept between
# sorts so a file that keeps failing the same way (one waiting in UNFOUND) is written only once.
$diagnosedFile = Join-Path $StateDirectory 'diagnosed-files.txt'
if (Test-Path -LiteralPath $diagnosedFile -PathType Leaf) {
    foreach ($line in Get-Content -LiteralPath $diagnosedFile -Encoding UTF8) {
        $parts = $line -split "`t"
        if ($parts.Count -eq 2) { $diagnosed[$parts[0]] = $parts[1] }
    }
}
function Get-TextHash([string]$Text) {
    $sha = [Security.Cryptography.SHA1]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '') }
    finally { $sha.Dispose() }
}
$pendingRefreshFile = Join-Path $StateDirectory 'refresh-pending.txt'
$pendingTitlesFile = Join-Path $StateDirectory 'titles-pending.txt'
$tokenFile = if ($TokenPath) { $TokenPath } else { Join-Path $StateDirectory 'jellyfin-session.dpapi' }
$server = $Server.TrimEnd('/')
$clientHeader = 'MediaBrowser Client="Episode Inbox", Device="Windows", DeviceId="episode-inbox-windows", Version="1.1"'
$ffmpeg = Join-Path $env:ProgramFiles 'Jellyfin\Server\ffmpeg.exe'
$ffprobe = Join-Path $env:ProgramFiles 'Jellyfin\Server\ffprobe.exe'
if (-not (Test-Path -LiteralPath $ffmpeg -PathType Leaf)) {
    $command = Get-Command ffmpeg.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $ffmpeg = $command.Source }
}
if (-not (Test-Path -LiteralPath $ffprobe -PathType Leaf)) {
    $command = Get-Command ffprobe.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $ffprobe = $command.Source }
}
$episodePatterns = @(
    '^(?<title>.*?)(?<![\p{L}\d])S(?<season>\d{1,2})[ ._-]*E(?<episode>\d{1,4})(?<tail>.*)$',
    '^(?<title>.*?)(?<![\p{L}\d])(?<season>\d{1,2})x(?<episode>\d{1,4})(?<tail>.*)$',
    '^(?<title>.*?)(?<![\p{L}\d])(?:Episode|Ep)[ ._-]*(?<episode>\d{1,4})(?<tail>.*)$',
    '^(?<title>.+?)\s+-\s+(?<episode>\d{1,3})(?<tail>.*)$',
    '^(?<title>)(?<episode>\d{1,3})(?<tail>(?:v\d+)?(?:\s*\[.*\])*)$'
)

function Write-Activity([string]$Message) {
    if ((Test-Path -LiteralPath $logFile) -and (Get-Item -LiteralPath $logFile).Length -ge 1MB) {
        Move-Item -LiteralPath $logFile -Destination (Join-Path $StateDirectory 'activity.previous.log') -Force
    }
    Add-Content -LiteralPath $logFile -Encoding UTF8 -Value "$(Get-Date -Format s) $Message"
}

# Detailed record of where each file was looked for and why it went where it did.
# Seconds the upload script has spent waiting for a free copy slot (0 when uploads are not used).
function Get-UploadSlotWait {
    if (Get-Variable -Name uploadTimes -Scope Script -ErrorAction SilentlyContinue) { return [double]$script:uploadTimes.SlotWait }
    return 0.0
}

function Write-ProgressLine([string]$Stage, [int]$Current, [int]$Total, [int]$Percent, [string]$Name) {
    if ($ProgressLines) { Write-Host "##P|$Stage|$Current|$Total|$Percent|$Name" }
}

function Write-Diagnostic([string]$Message) {
    # While a file is processed its lines are collected and written together (see the main loop).
    if ($null -ne $script:diagnosticBuffer) { $script:diagnosticBuffer.Add($Message); return }
    try {
        if ((Test-Path -LiteralPath $diagnosticFile) -and (Get-Item -LiteralPath $diagnosticFile).Length -ge 2MB) {
            Move-Item -LiteralPath $diagnosticFile -Destination (Join-Path $StateDirectory 'sort-diagnostic.previous.log') -Force
        }
        Add-Content -LiteralPath $diagnosticFile -Encoding UTF8 -Value "$(Get-Date -Format s) $Message"
    } catch {}
}

function Use-Library($Library) {
    $script:Shows = $Library.Shows
    $script:ServerShows = $Library.ServerShows
    $script:serverShowsRoot = $Library.ServerShows.Replace('\', '/').TrimEnd('/')
    $script:libraryLabel = $Library.Label
}

# Name keys from strict to loose: the whole name, without [tags]/{tags}, then also without a trailing year.
function Get-NameKeys([string]$Name) {
    $full = ($Name -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
    $bare = ($Name -replace '\s*(?:\[[^\[\]]*\]|\{[^{}]*\})', '').Trim()
    $bareKey = ($bare -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
    $plain = $bare -replace '\s*[\(\[]?(?:19|20)\d{2}[\)\]]?\s*$', ''
    $plainKey = ($plain -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
    return @($full, $bareKey, $plainKey)
}

$tvdbLookupNames = @{}

function Get-TvdbId([string]$SeriesName) {
    if ($tvdbLookups.ContainsKey($SeriesName)) { return $tvdbLookups[$SeriesName] }
    $id = 0
    $name = ($SeriesName -replace '\s*(?:\[[^\[\]]*\]|\{[^{}]*\})', '' -replace '\s*\(\d{4}\)\s*$', '').Trim()
    if ($name.Length -ge 3) {
        try {
            $top = @(Invoke-RestMethod "https://api.tvmaze.com/search/shows?q=$([uri]::EscapeDataString($name))" -TimeoutSec 8) |
                Select-Object -First 1
            if ($top -and $top.show.externals.thetvdb) {
                $id = [int]$top.show.externals.thetvdb
                $script:tvdbLookupNames[$SeriesName] = "'$($top.show.name)'"
            }
        } catch {
            Write-Diagnostic "  TVmaze name lookup failed for '$name': $($_.Exception.Message)"
        }
    }
    $script:tvdbLookups[$SeriesName] = $id
    return $id
}

function Find-Series([string]$SeriesName) {
    $wanted = Get-NameKeys $SeriesName
    # A name that itself ends in a year-like number ("Blade Runner 2049") keeps it: only the folder's year is dropped,
    # so it can match "Blade Runner 2049 (2017)" but never "Blade Runner (1982)".
    if ($wanted[2] -ne $wanted[1]) { $wanted[2] = $wanted[1] }
    if ($null -eq $script:folderCache) { $script:folderCache = @(foreach ($library in $showLibraries) {
        if (-not (Test-Path -LiteralPath $library.Shows -PathType Container)) {
            Write-Diagnostic "  Library $($library.Label) is unavailable: $($library.Shows)"
            continue
        }
        foreach ($folder in Get-ChildItem -LiteralPath $library.Shows -Directory -Force) {
            if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            [pscustomobject]@{ Library = $library; Folder = $folder; Keys = (Get-NameKeys $folder.Name) }
        }
    }) }
    $folders = $script:folderCache
    $script:lastSearchNote = "searched " + (($showLibraries | ForEach-Object { "$($_.Label) ($($_.Shows))" }) -join ', ') + "; $($folders.Count) show folders"
    for ($tier = 0; $tier -lt 3; $tier++) {
        if (-not $wanted[$tier]) { continue }
        $found = @($folders | Where-Object { $_.Keys[$tier] -and $_.Keys[$tier] -eq $wanted[$tier] })
        if ($found.Count) { return $found }
    }
    # Another name for the same show (a Japanese title for an English folder): TVmaze's best match for the
    # name gives its TVDB id, which the folder carries as [tvdbid-N]. Only the top result is trusted.
    $tvdb = Get-TvdbId $SeriesName
    if ($tvdb) {
        $found = @($folders | Where-Object { $_.Folder.Name -match "\[tvdbid[-=]$tvdb\]" })
        if ($found.Count) {
            $script:lastSearchNote += "; matched by TVDB id $tvdb ($($script:tvdbLookupNames[$SeriesName]) on TVmaze)"
            return $found
        }
    }
    $loose = $wanted[2]
    if ($loose.Length -ge 3) {
        $near = @($folders | Where-Object { $_.Keys[2].Length -ge 3 -and ($_.Keys[2].Contains($loose) -or $loose.Contains($_.Keys[2])) } |
            Select-Object -First 5 | ForEach-Object { "$($_.Library.Label)\$($_.Folder.Name)" })
        if ($near.Count) { $script:lastSearchNote += "; similar folders: " + ($near -join '; ') }
        else { $script:lastSearchNote += '; no similar folder names' }
    }
    return @()
}

# Folder listings over the network, read once per pass: many subtitles for one show reuse them.
# Cleared at the start of each pass and once new episodes are in the library.
function Get-ListedItems([string]$Path, [switch]$Directories) {
    $key = "$(if ($Directories) { 'd' } else { 'f' })|$Path"
    if (-not $script:listingCache.ContainsKey($key)) {
        $script:listingCache[$key] = @(if ($Directories) { Get-ChildItem -LiteralPath $Path -Directory -Force }
            else { Get-ChildItem -LiteralPath $Path -File -Force })
    }
    $script:listingCache[$key]
}

function Format-SeriesMatches($Found) {
    return (@($Found) | ForEach-Object { "$($_.Library.Label)\$($_.Folder.Name)" }) -join '; '
}

function Get-SeriesName([string]$Name) {
    $Name = $Name -replace '^(?:\s*\[[^\]]+\]\s*)+', ''
    $Name = $Name -replace '[._]+', ' '
    $Name = $Name -replace '\s+', ' '
    return $Name.Trim(' ', '-')
}

function Get-EpisodeIdentity([System.IO.FileInfo]$File, [string]$Name = $File.BaseName) {
    $stem = $Name.Trim() -replace '^(?:\[[^\]]+\]\s*)+', '' -replace '\s+\(\d{1,2}\)$', ''
    $patterns = $episodePatterns
    if ($File.Extension -in $subtitleExtensions) {
        $patterns += '^(?<title>.+?)\s+(?<episode>\d{1,3})(?<tail>(?:\s+(?:v\d+|end|final))*(?:\s*\[[^\[\]]+\])*(?:\s*\[[^\[\]]+)?\s*)$'
    }
    foreach ($pattern in $patterns) {
        if ($stem -notmatch $pattern) { continue }
        $parsed = $Matches
        # A range, decimal number, or multi-episode marker needs explicit handling.
        $sonarrNumber = $parsed.ContainsKey('season') -and $parsed.tail -match '^\s+-\s+\d{3,4}\s+-\s+'
        if (-not $sonarrNumber -and $parsed.tail -match '^(?:\d|\.\d{1,2}(?=$|[ ._\[])|\s*[-\u2013\u2014&+~]\s*(?:S\d{1,2}E|E)?\d|\s*E\d)') { return }
        $title = Get-SeriesName $parsed.title
        $season = 1
        $hasSeason = $parsed.ContainsKey('season')
        if ($parsed.ContainsKey('season')) { $season = [int]$parsed.season }
        if ($title -match '^(?<title>.+?)\s+(?:Season\s*|S)(?<season>\d{1,2})$') {
            if ($parsed.ContainsKey('season') -and $season -ne [int]$Matches.season) { return }
            $season = [int]$Matches.season
            $title = $Matches.title
            $hasSeason = $true
        }
        $folder = $File.Directory
        if ($folder.FullName -notin @($Inbox,$unfound,$replaceFolder) -and $folder.Name -match '^(?:Season\s*|S)(\d{1,2})$') {
            if ($hasSeason -and $season -ne [int]$Matches[1]) { return }
            if (-not $parsed.ContainsKey('season') -and $season -ne 1 -and $season -ne [int]$Matches[1]) { return }
            $season = [int]$Matches[1]
            $folder = $folder.Parent
            $hasSeason = $true
        }
        if (-not $title -and $folder.FullName -notin @($Inbox,$unfound,$replaceFolder)) { $title = Get-SeriesName $folder.Name }
        if (-not $title -or $title -match '^[\d\W]+$' -or [int]$parsed.episode -eq 0) { return }
        return [pscustomobject]@{ Series = $title; Season = $season; Episode = [int]$parsed.episode; AbsoluteNumber = -not $hasSeason }
    }
}

function Get-SafeInboxFiles([string]$Path) {
    foreach ($entry in Get-ChildItem -LiteralPath $Path -Force) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        # ALREADY THERE holds files that are already on the server; they are not sorted again.
        if ($entry.PSIsContainer -and $entry.FullName -eq (Join-Path $Inbox 'ALREADY THERE')) { continue }
        if ($entry.PSIsContainer) { Get-SafeInboxFiles $entry.FullName }
        elseif ($entry.Extension -in $videoExtensions -or $entry.Extension -in $subtitleExtensions) { $entry }
    }
}

function Test-Ready([System.IO.FileInfo]$File) {
    $stamp = "$($File.Length):$($File.LastWriteTimeUtc.Ticks)"
    $unchanged = $seen[$File.FullName] -eq $stamp
    $seen[$File.FullName] = $stamp
    if ($File.Length -eq 0) { return $false }
    # Files the app copied in are complete. Any other file must look the same on two passes and be a few
    # seconds old, so a writer that pauses between bursts does not hand over a partial file.
    if (-not $Once -and -not $readyFiles.Contains($File.FullName) -and
        (-not $unchanged -or ([DateTime]::UtcNow - $File.LastWriteTimeUtc).TotalSeconds -lt $IntervalSeconds)) {
        return $false
    }
    # A file the app put in the Inbox is complete. It may be a link to a video that is open in a player,
    # so the exclusive-open check (for files still being written) does not apply to it.
    if ($readyFiles.Contains($File.FullName)) { return $true }
    try {
        $probe = [IO.File]::Open($File.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        $probe.Dispose()
        return $true
    } catch [IO.IOException] {
        return $false
    }
}

function Get-LibraryDirectory([string]$Parent, [string]$Name) {
    $path = Join-Path $Parent $Name
    if (-not (Test-Path -LiteralPath $path)) { [void][IO.Directory]::CreateDirectory($path) }
    $item = Get-Item -LiteralPath $path -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe library directory: $path"
    }
    return $item.FullName
}

# What to do once a file is in its library: the result is recorded only then.
function New-ImportEntry([string]$Kind, [string]$Source, [string]$SeriesPath, [string]$VideoPath, [string]$Message) {
    return [pscustomobject]@{
        Kind = $Kind; Source = $Source; Name = [IO.Path]::GetFileName($Source); SeriesPath = $SeriesPath; VideoPath = $VideoPath
        Message = $Message; Label = $libraryLabel; Shows = $Shows; Item = $null
        Assets = New-Object 'System.Collections.Generic.List[object]'
    }
}

function Complete-ImportEntry($Entry) {
    [void]$seen.Remove($Entry.Source)
    # A new video may be what a subtitle in UNFOUND was waiting for: the next sort tries them again.
    if ($Entry.Kind -eq 'Episode') { Remove-Item -LiteralPath $unfoundRetryFile -ErrorAction SilentlyContinue }
    Write-IntegrationEvent $Entry.Kind $Entry.SeriesPath $Entry.VideoPath
    Write-Activity $Entry.Message
    if ($Report) { Write-Host $Entry.Message }
}

# Uploads are queued while the pass goes on and all waited for together here, so Debian publishes one
# file while the next is still being copied. An episode's .nfo and thumbnail follow once the video is in.
function Complete-QueuedUploads {
    $problems = New-Object 'System.Collections.Generic.List[string]'
    while ($uploadQueue.Count) {
        $batch = $uploadQueue.ToArray()
        $uploadQueue.Clear()
        Wait-ProtectedUploads @($batch | ForEach-Object Item)
        foreach ($entry in $batch) {
            $failed = $entry.Item.Error
            if ($entry.Kind -eq 'Asset') {
                Remove-Item -LiteralPath $entry.Source -ErrorAction SilentlyContinue
                if ($failed) { $problems.Add("$($entry.Message) - $failed") }
                continue
            }
            if ($failed) {
                Write-Diagnostic "$($entry.Name): the upload failed. $failed"
                $problems.Add("$($entry.Name) - $failed")
                foreach ($asset in $entry.Assets) { Remove-Item -LiteralPath $asset.File -ErrorAction SilentlyContinue }
                continue
            }
            # Quarantine the exact file before validating it. Never remove a later arrival at the same path.
            $held = Join-Path ([IO.Path]::GetDirectoryName($entry.Source)) ('.verify-'+[guid]::NewGuid().ToString('N')+'.incoming')
            $verifyClock = [Diagnostics.Stopwatch]::StartNew()
            try {
                # Noted first: a check that is stopped half way puts the file back on the next run.
                Add-PartialFile 'held' $held $entry.Source
                [IO.File]::Move($entry.Source,$held)
                $info = Get-Item -Force -LiteralPath $held
                if ($info.Attributes -band [IO.FileAttributes]::ReparsePoint -or
                    "$($info.Length)|$($info.LastWriteTimeUtc.Ticks)|$($info.CreationTimeUtc.Ticks)" -ne $entry.Snapshot) { throw 'Source changed during upload.' }
                Write-ProgressLine 'Verifying upload' 0 0 -1 $entry.Name
                $guard=[IO.File]::Open($held,'Open','Read','Read')
                try {
                    if ((Get-ContentHash $held) -ne (Get-ContentHash $entry.Item.Target)) { throw 'Published content differs.' }
                } finally { $guard.Dispose() }
                [IO.File]::Delete($held)
                Remove-PartialFile $held
            } catch {
                $why=$_.Exception.Message
                if([IO.File]::Exists($held)) {
                    try { [IO.File]::Move($held,$entry.Source) } catch { $why+=" Preserved at $held" }
                }
                if (-not [IO.File]::Exists($held)) { Remove-PartialFile $held }
                foreach ($asset in $entry.Assets) { Remove-Item -LiteralPath $asset.File -ErrorAction SilentlyContinue }
                $problems.Add("$($entry.Name) - Review needed. $why")
                continue
            } finally { $script:verifySeconds += $verifyClock.Elapsed.TotalSeconds }
            Complete-ImportEntry $entry
            foreach ($asset in $entry.Assets) {
                try {
                    $item = Start-ProtectedUpload $UploadShare $entry.Label $entry.Shows $asset.File $asset.Destination
                    $uploadQueue.Add([pscustomobject]@{ Kind = 'Asset'; Source = $asset.File; Message = $entry.Name; Item = $item; Assets = @() })
                } catch {
                    Remove-Item -LiteralPath $asset.File -ErrorAction SilentlyContinue
                    $problems.Add("$($entry.Name) - $($_.Exception.Message)")
                }
            }
        }
        $script:folderCache = $null
        $script:listingCache = @{}
    }
    return $problems
}

function Move-MediaFile([string]$Source, [string]$Destination, $Entry) {
    if ($UploadShare -and $Destination.StartsWith("$Shows\", 'OrdinalIgnoreCase')) {
        $replace = if ($Entry -and $Entry.PSObject.Properties['Replace']) { $Entry.Replace } else { '' }
        $inputInfo=Get-Item -LiteralPath $Source
        $Entry | Add-Member -NotePropertyName Snapshot -NotePropertyValue "$($inputInfo.Length)|$($inputInfo.LastWriteTimeUtc.Ticks)|$($inputInfo.CreationTimeUtc.Ticks)"
        $Entry.Item = Start-ProtectedUpload $UploadShare $libraryLabel $Shows $Source $Destination $replace
        $uploadQueue.Add($Entry)
        return
    }
    if ([IO.Path]::GetPathRoot($Source) -eq [IO.Path]::GetPathRoot($Destination)) {
        [IO.File]::Move($Source, $Destination)
        if ($Entry) { Complete-ImportEntry $Entry }
        return
    }

    $temp = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ('.jellyfin-' + [guid]::NewGuid().ToString('N') + '.incoming')
    Add-PartialFile 'temp' $temp
    try {
        $inputFile = [IO.File]::Open($Source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $modified = [IO.File]::GetLastWriteTimeUtc($Source)
            $length = $inputFile.Length
            if ($length -eq 0) { throw 'The source file is empty.' }
            $outputFile = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                $inputFile.CopyTo($outputFile, 1MB)
                $outputFile.Flush($true)
                if ($outputFile.Length -ne $length) { throw 'The transfer did not write the full file.' }
            } finally {
                $outputFile.Dispose()
            }
            [IO.File]::Move($temp, $Destination)
        } finally {
            $inputFile.Dispose()
        }

        try {
            $sourceFile = Get-Item -LiteralPath $Source -Force
            if ($sourceFile.Length -ne $length -or $sourceFile.LastWriteTimeUtc -ne $modified) {
                throw 'The source file was replaced during the transfer.'
            }
            [IO.File]::Delete($Source)
        } catch {
            Write-Host "Source kept after transfer: $([IO.Path]::GetFileName($Source))"
        }
        if ($Entry) { Complete-ImportEntry $Entry }
    } finally {
        if (Test-Path -LiteralPath $temp -PathType Leaf -ErrorAction SilentlyContinue) {
            Remove-Item -LiteralPath $temp -ErrorAction SilentlyContinue
        }
        Remove-PartialFile $temp
    }
}

# With an import entry, uploaded assets wait in StateDirectory and are sent after the video (see Complete-QueuedUploads).
function Add-EpisodeAssets([string]$VideoPath, [string]$Destination, $Identity, $Created, $Entry = $null) {
    $stem = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ([IO.Path]::GetFileNameWithoutExtension($Destination))
    $nfoPath = "$stem.nfo"
    $thumbnail = "$stem-thumb.jpg"
    $temporary = if ($UploadShare) { Join-Path $StateDirectory "$([guid]::NewGuid().ToString('N')).tmp" } else { "$stem.$([guid]::NewGuid().ToString('N')).tmp" }
    # A temporary file beside the episode in the library is noted; those in StateDirectory are swept at the start.
    $libraryTemporary = if (-not $UploadShare) { $temporary }
    if ($libraryTemporary) { Add-PartialFile 'temp' $libraryTemporary }
    try {
        if (-not (Test-Path -LiteralPath $nfoPath)) {
            $numbering = if ($Identity.OriginalAbsolute) { "<!-- Episode Inbox: original absolute episode $($Identity.OriginalAbsolute) -->" } else { '' }
            # The video's own title, read here from the local file, saves reading it over the network later.
            $titleTag = ''
            if (Test-Path -LiteralPath $ffprobe -PathType Leaf) {
                $ErrorActionPreference = 'Continue'
                $embedded = & $ffprobe -v error -show_entries 'format_tags=title' -of 'default=noprint_wrappers=1:nokey=1' $VideoPath 2>$null
                $ErrorActionPreference = 'Stop'
                $candidate = ([string]($embedded -join ' ')).Trim()
                if ($LASTEXITCODE -eq 0 -and (Test-EpisodeTitle $candidate ([IO.FileInfo]$VideoPath) $Identity.Series)) {
                    $titleTag = '<title>' + [Security.SecurityElement]::Escape($candidate) + '</title>'
                }
            } elseif (-not $script:ffprobeMissingNoted) {
                # Said once per run: without ffprobe here, titles are looked up later from the server's copy.
                $script:ffprobeMissingNoted = $true
                Write-Activity 'ffprobe was not found on this PC (no Jellyfin for Windows or ffprobe on PATH): episode titles are read from the server later, which is slower.'
                Write-Diagnostic '  Note: ffprobe was not found on this PC, so the episode title is read from the server later (slower). Installing ffmpeg (with ffprobe on PATH) makes this faster.'
            }
            [IO.File]::WriteAllText($temporary, "<episodedetails>$numbering$titleTag<season>$($Identity.Season)</season><episode>$($Identity.Episode)</episode></episodedetails>")
            if ($UploadShare -and $Entry) {
                $Entry.Assets.Add([pscustomobject]@{ File = $temporary; Destination = $nfoPath })
                $temporary = Join-Path $StateDirectory "$([guid]::NewGuid().ToString('N')).tmp"
            }
            elseif ($UploadShare) { Send-ProtectedMedia $UploadShare $libraryLabel $Shows $temporary $nfoPath }
            else { [IO.File]::Move($temporary, $nfoPath); $Created.Add($nfoPath) }
        }
        foreach ($suffix in '.jpg','.jpeg','.png','.webp','-thumb.jpg','-thumb.jpeg','-thumb.png','-thumb.webp') {
            if (Test-Path -LiteralPath "$stem$suffix" -PathType Leaf) { return }
        }
        if (-not (Test-Path -LiteralPath $ffmpeg -PathType Leaf)) { return 'Jellyfin FFmpeg was unavailable for the thumbnail.' }
        foreach ($seek in '60','0') {
            $ErrorActionPreference = 'Continue'
            & $ffmpeg -hide_banner -loglevel error -nostdin -y -ss $seek -threads 2 -i $VideoPath -map 0:v:0 -frames:v 1 -an -sn -vf 'scale=640:-2' -threads 2 -q:v 4 -f image2 -update 1 $temporary 2>$null
            $exitCode = $LASTEXITCODE
            $ErrorActionPreference = 'Stop'
            $frame = Get-Item -LiteralPath $temporary -ErrorAction SilentlyContinue
            if ($exitCode -eq 0 -and $frame -and $frame.Length -gt 0) {
                if ($UploadShare -and $Entry) {
                    $Entry.Assets.Add([pscustomobject]@{ File = $temporary; Destination = $thumbnail })
                    $temporary = Join-Path $StateDirectory "$([guid]::NewGuid().ToString('N')).tmp"
                }
                elseif ($UploadShare) { Send-ProtectedMedia $UploadShare $libraryLabel $Shows $temporary $thumbnail }
                else { [IO.File]::Move($temporary, $thumbnail); $Created.Add($thumbnail) }
                return
            }
        }
        return 'FFmpeg could not extract a thumbnail from the video.'
    } finally {
        if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary }
        if ($libraryTemporary) { Remove-PartialFile $libraryTemporary }
    }
}

# -Titles marks a show that got new episodes: only those need the (slow) episode-title pass.
# A show that only got subtitles just needs Jellyfin to rescan it.
function Add-PendingRefresh([string]$SeriesPath, [switch]$Titles) {
    if (-not $Refresh) { return }
    $current = @(Get-Content -LiteralPath $pendingRefreshFile -ErrorAction SilentlyContinue)
    if ($SeriesPath -notin $current) {
        Add-Content -LiteralPath $pendingRefreshFile -Encoding UTF8 -Value $SeriesPath
    }
    if ($Titles) {
        $marked = @(Get-Content -LiteralPath $pendingTitlesFile -ErrorAction SilentlyContinue)
        if ($SeriesPath -notin $marked) { Add-Content -LiteralPath $pendingTitlesFile -Encoding UTF8 -Value $SeriesPath }
    }
}

function Request-MetadataRefresh([string]$ItemId, [string]$Mode) {
    $id = [guid]::Parse($ItemId).ToString('N')
    $url = "$server/Items/$id/Refresh?metadataRefreshMode=$Mode&imageRefreshMode=$Mode&replaceAllMetadata=false&replaceAllImages=false&regenerateTrickplay=false"
    [void](Invoke-RestMethod -Uri $url -Method Post -Headers $headers -MaximumRedirection 0 -TimeoutSec 10)
}

function Test-EpisodeTitle([string]$Title, [System.IO.FileInfo]$File, [string]$SeriesName) {
    if ([string]::IsNullOrWhiteSpace($Title)) { return $false }
    $key = $Title.Trim() -replace '[^\p{L}\p{N}]', ''
    $fileKey = $File.BaseName -replace '[^\p{L}\p{N}]', ''
    $showKey = $SeriesName -replace '[^\p{L}\p{N}]', ''
    return $key -and $key -ne $fileKey -and $key -ne $showKey -and
        $key -notmatch '^(?:S\d+E\d+|E\d+|(?:Episode|Ep)?\d+|\u0627\u0644\u062d\u0644\u0642\u0629\d+)$'
}

function Get-CatalogEpisodes([string]$SeriesName) {
    if ($episodeCatalogs.ContainsKey($SeriesName)) {
        $episodeCatalogs[$SeriesName]
        return
    }
    $name = ($SeriesName -replace '\s*\[(?:imdbid|tmdbid|tvdbid)=[^\]]+\]', '').Trim()
    $year = $null
    if ($name -match '^(?<name>.+?)\s+\((?<year>\d{4})\)$') {
        $name = $Matches.name
        $year = $Matches.year
    }
    $key = $name -replace '[^\p{L}\p{N}]', ''
    if (-not $key) { return }
    $query = [uri]::EscapeDataString($name)
    $search = Invoke-RestMethod "https://api.tvmaze.com/search/shows?q=$query" -TimeoutSec 8
    $matchesByName = @($search | ForEach-Object { $_.show } | Where-Object {
        $_.id -and ($_.name -replace '[^\p{L}\p{N}]', '') -eq $key -and
            (-not $year -or $_.premiered -like "$year-*")
    })
    if ($matchesByName.Count -ne 1) {
        $episodeCatalogs[$SeriesName] = @()
        return
    }
    $catalogId = [int]$matchesByName[0].id
    $episodes = Invoke-RestMethod "https://api.tvmaze.com/shows/$catalogId/episodes" -TimeoutSec 8
    $episodeCatalogs[$SeriesName] = @($episodes)
    if ($episodes) {
        Write-Activity "Episode title source: https://www.tvmaze.com/shows/$catalogId ($SeriesName)"
        $episodes
    }
}

function Get-AbsoluteCatalog($Episodes) {
    $ordered = @($Episodes | Where-Object { $_.season -ge 1 -and $_.number -ge 1 } | Sort-Object season,number)
    $season = 0
    foreach ($group in ($ordered | Group-Object season | Sort-Object { [int]$_.Name })) {
        $season++
        if ([int]$group.Name -ne $season) { return }
        $episode = 0
        foreach ($row in $group.Group) {
            $episode++
            if ($row.number -ne $episode) { return }
        }
    }
    $ordered
}

function Resolve-EpisodeSeason($Identity) {
    if (-not $Identity.AbsoluteNumber) { return $Identity }
    $catalog = @(Get-CatalogEpisodes $Identity.Series)
    $ordered = @(Get-AbsoluteCatalog $catalog)
    if ($Identity.Episode -gt $ordered.Count) { return }
    $entry = $ordered[$Identity.Episode - 1]
    return [pscustomobject]@{
        Series = $Identity.Series
        Season = [int]$entry.season
        Episode = [int]$entry.number
        OriginalAbsolute = $Identity.Episode
    }
}

# TVmaze's episode list for a show folder: by the folder's TVDB id when its name has one ("[tvdbid-366263]"),
# else by the show's name (Get-CatalogEpisodes). Nothing when TVmaze cannot be reached.
function Get-FolderCatalog($Folder, [string]$SeriesName) {
    if ($Folder.Name -match '\[tvdbid[-=](?<id>\d+)\]') {
        $tvdb = [int]$Matches.id
        $key = "tvdb:$tvdb"
        if (-not $episodeCatalogs.ContainsKey($key)) {
            $episodeCatalogs[$key] = @()
            try {
                $show = Invoke-RestMethod "https://api.tvmaze.com/lookup/shows?thetvdb=$tvdb" -TimeoutSec 8
                if ($show.id) {
                    # Assigned first: @() around Invoke-RestMethod keeps a JSON array as one item in Windows PowerShell.
                    $list = Invoke-RestMethod "https://api.tvmaze.com/shows/$([int]$show.id)/episodes" -TimeoutSec 8
                    $episodeCatalogs[$key] = @($list)
                    Write-Activity "Episode title source: https://www.tvmaze.com/shows/$([int]$show.id) ($($Folder.Name))"
                }
            } catch { Write-Diagnostic "  TVmaze lookup failed: $($_.Exception.Message)" }
        }
        $episodeCatalogs[$key]
        return
    }
    # A failure is remembered for the rest of the run under its own key, so each subtitle of the show does not
    # wait for it again, while Resolve-EpisodeSeason still sees the error (its file stays in the Inbox).
    if ($episodeCatalogs.ContainsKey("failed:$SeriesName")) { return }
    try { Get-CatalogEpisodes $SeriesName } catch {
        Write-Diagnostic "  TVmaze lookup failed: $($_.Exception.Message)"
        $episodeCatalogs["failed:$SeriesName"] = $true
    }
}

# A show kept as one long season (TVDB's order: "Season 01" holds every episode) gets subtitles named by
# the broadcast seasons ("S4 - 13"). TVmaze's season lengths turn S4E13 into episode 49, and the video is
# taken only when its name carries that number and TVmaze's title for S4E13, so a library numbered
# another way never gets a subtitle on the wrong episode. Returns the matching videos (one when sure).
function Find-VideoBySeasonOrder($Identity, $SeriesFolder, $AllSeasons) {
    $ordered = @(Get-AbsoluteCatalog @(Get-FolderCatalog $SeriesFolder $Identity.Series))
    if (-not $ordered.Count) { Write-Diagnostic '  TVmaze has no complete season list for this show.'; return }
    $index = -1
    for ($i = 0; $i -lt $ordered.Count; $i++) {
        if ([int]$ordered[$i].season -eq $Identity.Season -and [int]$ordered[$i].number -eq $Identity.Episode) { $index = $i; break }
    }
    if ($index -lt 0) { Write-Diagnostic "  TVmaze has no S$($Identity.Season)E$($Identity.Episode)."; return }
    $absolute = $index + 1
    $title = [string]$ordered[$index].name
    $found = @(foreach ($season in $AllSeasons) {
        $firstSeason = $season.Name -match '^(?:Season\s*|S)0*1$'
        Get-ListedItems $season.FullName | Where-Object {
            -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $_.Extension -in $videoExtensions -and
                ($_.BaseName -match ('(?:^|\s-\s)0*{0}(?=\s-\s|$)' -f $absolute) -or
                ($firstSeason -and $_.BaseName -match ('(?:^|[^\p{{L}}\d])S0*1[ ._-]*E0*{0}(?!\d)' -f $absolute)))
        }
    })
    Write-Diagnostic "  TVmaze order: S$($Identity.Season)E$($Identity.Episode) is episode $absolute ('$title'); $($found.Count) video(s) carry that number"
    if ($found.Count -ne 1) { return $found }
    $titleKey = ($title -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
    $videoKey = ($found[0].BaseName -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
    # Placeholder titles ("TBA") prove nothing: any video named "… - TBA" would carry them.
    if ($titleKey.Length -lt 3 -or $titleKey -match '^(?:(?:episode|ep)?\d+|tba|tbd|tbc|untitled|unknown)$' -or
        -not $videoKey.Contains($titleKey)) {
        Write-Diagnostic "  Not used: the video's name does not carry TVmaze's title: $($found[0].Name)"
        return
    }
    $found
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

function Update-SeriesEpisodeTitles($Series) {
    $seriesPath = Convert-ToLocalLibraryPath $Series.Path
    if (-not $seriesPath) { return }
    if ((Split-Path -Parent $seriesPath) -ne $Shows -or -not (Test-Path -LiteralPath $seriesPath -PathType Container)) { return }
    $seriesDirectory = Get-Item -LiteralPath $seriesPath -Force
    if ($seriesDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $seriesName = $seriesDirectory.Name
    $id = [guid]::Parse($Series.Id).ToString('N')
    $items = (Invoke-RestMethod "$server/Items?parentId=$id&recursive=true&includeItemTypes=Episode&fields=Path&enableUserData=false" -Headers $headers -MaximumRedirection 0 -TimeoutSec 8).Items
    $indexed = @{}
    foreach ($item in $items) {
        $localPath = Convert-ToLocalLibraryPath $item.Path
        if ($localPath) { $indexed[$localPath] = $item }
    }
    $catalog = @()
    $absoluteCatalog = @()
    $previousAbsoluteImports = @{}
    foreach ($log in @($logFile,(Join-Path $StateDirectory 'activity.previous.log'))) {
        if (-not (Test-Path -LiteralPath $log -PathType Leaf)) { continue }
        foreach ($entry in Get-Content -LiteralPath $log) {
            if ($entry -match ' (?:Imported|Replaced) (?<source>.+?) -> (?<destination>.+)$') {
                $oldName = [IO.Path]::GetFileNameWithoutExtension($Matches.source)
                $destination = $Matches.destination
                if ($oldName -match '\s+-\s+\d{1,3}(?:v\d+)?(?:\s*\[[^\]]+\])*\s*$') {
                    $previousAbsoluteImports[$destination] = $true
                }
            }
        }
    }
    $lookedUp = $false
    $changed = 0
    $seasons = Get-ChildItem -LiteralPath $seriesPath -Directory -Force | Where-Object {
        $_.Name -match '^Season\s+\d+$' -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
    }
    foreach ($season in $seasons) {
        $videos = Get-ChildItem -LiteralPath $season.FullName -File -Force | Where-Object {
            $_.Extension -in $videoExtensions -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
        }
        foreach ($video in $videos) {
            $identity = Get-EpisodeIdentity $video
            if (-not $identity) { continue }
            $item = $indexed[$video.FullName]
            if ($item -and (Test-EpisodeTitle $item.Name $video $seriesName)) { continue }
            $nfo = [IO.Path]::ChangeExtension($video.FullName, '.nfo')
            $document = New-Object Xml.XmlDocument
            $document.XmlResolver = $null
            if (Test-Path -LiteralPath $nfo) {
                $nfoInfo = Get-Item -LiteralPath $nfo -Force
                if ($nfoInfo.PSIsContainer -or ($nfoInfo.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
                try { $document.Load($nfo) } catch [Xml.XmlException] { continue }
                if ($document.DocumentElement.Name -ne 'episodedetails') { continue }
            } else {
                $document.LoadXml("<episodedetails><season>$($identity.Season)</season><episode>$($identity.Episode)</episode></episodedetails>")
            }
            $titleNode = $document.DocumentElement.SelectSingleNode('title')
            $title = if ($titleNode) { $titleNode.InnerText }
            if (-not (Test-EpisodeTitle $title $video $seriesName)) {
                $title = $null
                if (Test-Path -LiteralPath $ffprobe -PathType Leaf) {
                    $ErrorActionPreference = 'Continue'
                    $embedded = & $ffprobe -v error -show_entries 'format_tags=title' -of 'default=noprint_wrappers=1:nokey=1' $video.FullName 2>$null
                    $ErrorActionPreference = 'Stop'
                    if ($LASTEXITCODE -eq 0) {
                        $candidate = ([string]($embedded -join ' ')).Trim()
                        if (Test-EpisodeTitle $candidate $video $seriesName) { $title = $candidate }
                    }
                }
                if (-not $title) {
                    if (-not $lookedUp) {
                        $lookedUp = $true
                        $catalog = @(Get-CatalogEpisodes $seriesName)
                        $absoluteCatalog = @(Get-AbsoluteCatalog $catalog)
                    }
                    $episodeMatches = @($catalog | Where-Object { $_.season -eq $identity.Season -and $_.number -eq $identity.Episode -and $_.name })
                    if ($episodeMatches.Count -eq 1) { $title = $episodeMatches[0].name }
                    $relative = "$seriesName\$($season.Name)\$($video.Name)"
                    $absoluteMarker = $document.DocumentElement.SelectSingleNode("comment()[normalize-space(.) = 'Episode Inbox: absolute numbering']")
                    if (-not $title -and $identity.Season -eq 1 -and $identity.Episode -le $absoluteCatalog.Count -and
                        ($absoluteMarker -or $previousAbsoluteImports.ContainsKey($relative))) {
                        $title = $absoluteCatalog[$identity.Episode - 1].name
                    }
                }
                if (-not $title) { continue }
                if (-not $titleNode) {
                    $titleNode = $document.CreateElement('title')
                    [void]$document.DocumentElement.AppendChild($titleNode)
                }
                $titleNode.InnerText = $title
                if (-not $UploadShare) { $document.Save($nfo) }
                elseif (-not (Test-Path -LiteralPath $nfo)) {
                    $temporary = Join-Path $StateDirectory "$([guid]::NewGuid().ToString('N')).tmp"
                    try { $document.Save($temporary); Send-ProtectedMedia $UploadShare $libraryLabel $Shows $temporary $nfo }
                    finally { Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue }
                }
            }
            if ($item -and $item.Id) {
                $episodeId = [guid]::Parse($item.Id).ToString('N')
                $record = Invoke-RestMethod "$server/Items/$episodeId" -Headers $headers -MaximumRedirection 0 -TimeoutSec 8
                if ((Convert-ToLocalLibraryPath $record.Path) -eq $video.FullName -and -not (Test-EpisodeTitle $record.Name $video $seriesName)) {
                    $record.Name = $title
                    [void](Invoke-RestMethod "$server/Items/$episodeId" -Method Post -Headers $headers -MaximumRedirection 0 -ContentType 'application/json; charset=utf-8' -Body ($record | ConvertTo-Json -Depth 50 -Compress) -TimeoutSec 8)
                }
            }
            $changed++
        }
    }
    if ($changed) {
        $message = "Episode titles updated for $($Series.Name): $changed"
        Write-Activity $message
        Write-Host $message
    }
}

# A movie subtitle has no show to refresh: Jellyfin is asked to scan its libraries, as when a movie is added.
# Uses the saved sign-in only; never asks for one.
function Request-LibraryScan {
    if (-not (Test-Path -LiteralPath $tokenFile -PathType Leaf)) { Write-Host 'Select Connect to enable Jellyfin library updates.'; return }
    try {
        Add-Type -AssemblyName System.Security
        $tokenBytes = [Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String([IO.File]::ReadAllText($tokenFile).Trim()),
            $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        try { $scanHeaders = @{ Authorization = "$clientHeader, Token=`"$([Text.Encoding]::UTF8.GetString($tokenBytes))`"" } }
        finally { [Array]::Clear($tokenBytes, 0, $tokenBytes.Length) }
        [void](Invoke-RestMethod "$server/Library/Refresh" -Method Post -Headers $scanHeaders -MaximumRedirection 0 -TimeoutSec 10)
        Write-Host 'Jellyfin library scan requested for the movie subtitles.'
    } catch {
        $message = "Jellyfin scan was unavailable: $($_.Exception.Message)"
        Write-Activity $message
        Write-Host $message
    } finally { $scanHeaders = $null }
}

function Update-PendingMetadata([switch]$PendingOnly) {
    $allPending = @(Get-Content -LiteralPath $pendingRefreshFile -ErrorAction SilentlyContinue | Where-Object { $_ } | Sort-Object -Unique)
    # Each library refreshes its own series; entries of the other configured libraries are kept for their turn.
    $pending = @($allPending | Where-Object { (Split-Path -Parent $_) -eq $Shows })
    $otherRoots = @($showLibraries | Where-Object { $_.Shows -ne $Shows } | ForEach-Object { $_.Shows })
    $others = @($allPending | Where-Object { (Split-Path -Parent $_) -in $otherRoots })
    $titleSeries = @(Get-Content -LiteralPath $pendingTitlesFile -ErrorAction SilentlyContinue | Where-Object { $_ })
    # Nothing changed in this library: no Jellyfin work, unless a full title scan was asked for.
    if (-not $pending.Count -and ($PendingOnly -or -not $FullTitleScan)) { return }
    Write-ProgressLine 'Updating Jellyfin' 0 0 -1 $libraryLabel
    $headers = @{ Authorization = $clientHeader }
    Add-Type -AssemblyName System.Security
    $protectionScope = [Security.Cryptography.DataProtectionScope]::CurrentUser
    if (Test-Path -LiteralPath $tokenFile -PathType Leaf) {
        $encrypted = [Convert]::FromBase64String([IO.File]::ReadAllText($tokenFile).Trim())
        $tokenBytes = [Security.Cryptography.ProtectedData]::Unprotect($encrypted, $null, $protectionScope)
        try {
            $token = [Text.Encoding]::UTF8.GetString($tokenBytes)
            $headers.Authorization = "$clientHeader, Token=`"$token`""
            $token = $null
        }
        finally { [Array]::Clear($tokenBytes, 0, $tokenBytes.Length) }
        try {
            $user = Invoke-RestMethod "$server/Users/Me" -Headers $headers -MaximumRedirection 0 -TimeoutSec 8
            if (-not $user.Policy.IsAdministrator) { $headers.Authorization = $clientHeader }
        } catch {
            if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -notin 401,403) { throw }
            $headers.Authorization = $clientHeader
        }
    }
    if ($headers.Authorization -eq $clientHeader) {
        if ($NoPrompt) { Write-Host 'Jellyfin sign-in is needed once. Open the Inbox shortcut to continue.'; return }
        Write-Host 'Sign in once with your Jellyfin administrator account to enable metadata refresh.'
        $username = Read-Host 'Jellyfin username'
        if (-not $username.Trim()) { return }
        $password = Read-Host 'Jellyfin password' -AsSecureString
        try {
            $credential = New-Object Management.Automation.PSCredential($username.Trim(), $password)
            $body = @{ Username = $credential.UserName; Pw = $credential.GetNetworkCredential().Password } | ConvertTo-Json -Compress
            $session = Invoke-RestMethod "$server/Users/AuthenticateByName" -Method Post -Headers $headers -MaximumRedirection 0 -ContentType 'application/json' -Body $body -TimeoutSec 10
            if (-not $session.User.Policy.IsAdministrator -or -not $session.AccessToken) { throw 'A Jellyfin administrator account is required.' }
            $headers.Authorization = "$clientHeader, Token=`"$($session.AccessToken)`""
            $tokenBytes = [Text.Encoding]::UTF8.GetBytes($session.AccessToken)
            try {
                $encrypted = [Security.Cryptography.ProtectedData]::Protect($tokenBytes, $null, $protectionScope)
                [IO.File]::WriteAllText($tokenFile, [Convert]::ToBase64String($encrypted))
            } finally {
                [Array]::Clear($tokenBytes, 0, $tokenBytes.Length)
            }
        } finally {
            $password.Dispose()
            $credential = $null
            $body = $null
            $session = $null
        }
    }

    $libraries = Invoke-RestMethod "$server/Library/VirtualFolders" -Headers $headers -MaximumRedirection 0 -TimeoutSec 8
    $library = $libraries | Where-Object {
        $kind = [string]$_.CollectionType
        $paths = @($_.Locations | Where-Object { $_ } | ForEach-Object { $_.Replace('\','/').TrimEnd('/') })
        ($kind -in 'tvshows','mixed','') -and $(if ($ServerShows.StartsWith('/')) { $paths -ccontains $serverShowsRoot } else { $paths -contains $serverShowsRoot })
    } | Sort-Object { $_.CollectionType -ne 'tvshows' } | Select-Object -First 1
    if (-not $library.ItemId) { throw 'No TV Shows or Mixed library matches this folder. Use Find Library in the destination settings.' }
    $libraryId = [guid]::Parse($library.ItemId).ToString('N')
    $query = "$server/Items?parentId=$libraryId&recursive=true&includeItemTypes=Series&fields=Path&enableUserData=false"
    if (-not $pending.Count) {
        $allSeries = @((Invoke-RestMethod $query -Headers $headers -MaximumRedirection 0 -TimeoutSec 8).Items)
        $number = 0
        foreach ($series in $allSeries) {
            Write-ProgressLine 'Checking episode titles' (++$number) $allSeries.Count -1 $series.Name
            try { Update-SeriesEpisodeTitles $series }
            catch { Write-Host "Could not look up episode titles for $($series.Name): $($_.Exception.Message)" }
        }
        Request-MetadataRefresh $libraryId FullRefresh
        $message = "Jellyfin Search for missing metadata queued: $($library.Name) (library)"
        Write-Activity $message
        Write-Host $message
        return
    }
    $sentScan = $false
    while ($pending.Count) {
        $items = @( (Invoke-RestMethod $query -Headers $headers -MaximumRedirection 0 -TimeoutSec 8).Items )
        $remaining = @(foreach ($path in $pending) {
            if ((Split-Path -Parent $path) -ne $Shows -or -not (Test-Path -LiteralPath $path -PathType Container)) { continue }
            $series = $items | Where-Object { (Convert-ToLocalLibraryPath $_.Path) -eq $path } | Select-Object -First 1
            if (-not $series.Id) { $path; continue }
            try {
                # New episodes: their titles are looked up first (slow). Shows with only new subtitles skip that.
                $needsTitles = $path -in $titleSeries
                if ($needsTitles) {
                    try { Update-SeriesEpisodeTitles $series }
                    catch { Write-Host "Could not look up episode titles for $($series.Name): $($_.Exception.Message)" }
                }
                # A full refresh also when only subtitles were added: a lighter one may not see the new subtitle files.
                Request-MetadataRefresh $series.Id FullRefresh
                $message = "Jellyfin Search for missing metadata queued: $($series.Name)"
                Write-Activity $message
                Write-Host $message
            } catch {
                Write-Host "Metadata refresh failed for $($series.Name): $($_.Exception.Message)"
                $path
            }
        })
        $pending = $remaining
        [IO.File]::WriteAllLines($pendingRefreshFile, [string[]](@($pending) + @($others)))
        # A show leaves the title list once its refresh went out.
        [IO.File]::WriteAllLines($pendingTitlesFile, [string[]]@($titleSeries | Where-Object { $_ -in (@($pending) + @($others)) }))
        if (-not $pending.Count) { break }
        # New shows Jellyfin has not indexed yet: ask it to scan and finish now instead of waiting here.
        # The app runs a short follow-up a little later that refreshes them once they are indexed.
        if (-not $sentScan) {
            Request-MetadataRefresh $libraryId Default
            $sentScan = $true
        }
        break
    }
    if ($pending.Count) { Write-Host 'Some series are still waiting for Jellyfin. The next run retries them.' }
}

function Write-IntegrationEvent([string]$Kind, [string]$SeriesPath, [string]$VideoPath) {
    if (-not $IntegrationEventsFile) { return }
    try {
        $entry = @{ Kind=$Kind; SeriesPath=$SeriesPath; VideoPath=$VideoPath } | ConvertTo-Json -Compress
        [IO.File]::AppendAllText($IntegrationEventsFile, $entry + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    } catch {
        Write-Host "Could not queue service updates: $($_.Exception.Message)"
    }
}

# True when a Sonarr name carries this absolute number: "… - 106 - …", or a two-part file "… - 083-084 - …".
function Test-AbsoluteNumber([string]$BaseName, [int]$Absolute) {
    foreach ($match in [regex]::Matches($BaseName, '(?:^|\s-\s)0*(\d{1,4})(?:-0*(\d{1,4}))?(?=\s-\s|$)')) {
        $first = [int]$match.Groups[1].Value
        $last = if ($match.Groups[2].Success) { [int]$match.Groups[2].Value } else { $first }
        if ($last - $first -le 3 -and $Absolute -ge $first -and $Absolute -le $last) { return $true }
    }
    return $false
}

# Sonarr's season and episode for an absolute number, read from the show's "SxxEyy - N - " file names:
# the file itself, or the files on both sides of the gap in the same season with the same offset.
function Resolve-SonarrAbsolute([IO.DirectoryInfo]$Folder, [int]$Absolute) {
    $known = @(foreach ($season in Get-ListedItems $Folder.FullName -Directories) {
        if ($season.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        foreach ($video in Get-ListedItems $season.FullName) {
            if ($video.Extension -notin $videoExtensions) { continue }
            # Two-part files read "S04E01-E02 - 083-084 - ": Absolute..Last is the range they hold.
            if ($video.BaseName -match '(?:^|[^\p{L}\d])S0*(\d{1,2})E0*(\d{1,4})(?:-?E0*\d{1,4})*\s-\s0*(\d{1,4})(?:-0*(\d{1,4}))?\s-\s') {
                $first = [int]$Matches[3]
                $last = if ($Matches[4]) { [int]$Matches[4] } else { $first }
                if ($last - $first -gt 3) { $last = $first }
                [pscustomobject]@{ Season = [int]$Matches[1]; Episode = [int]$Matches[2]; Absolute = $first; Last = $last }
            }
        }
    })
    # Already in the library (alone or inside a two-part file): its own numbering, so the import sees it exists.
    $inside = $known | Where-Object { $_.Absolute -le $Absolute -and $_.Last -ge $Absolute } | Select-Object -First 1
    if ($inside) { return $inside }
    $below = $known | Where-Object Last -lt $Absolute | Sort-Object Last -Descending | Select-Object -First 1
    $above = $known | Where-Object Absolute -gt $Absolute | Sort-Object Absolute | Select-Object -First 1
    if ($below -and $above -and $below.Season -eq $above.Season -and
        ($below.Absolute - $below.Episode) -eq ($above.Absolute - $above.Episode)) {
        return [pscustomobject]@{ Season = $below.Season; Episode = $Absolute - ($below.Absolute - $below.Episode); Absolute = $Absolute }
    }
}

# A video's height (480, 720, 1080 ...) and overall bit rate, from ffprobe when this PC has it, else from
# quality words in its name (1080p, Bluray-720p, SDTV, DVD ...). Missing values are 0.
function Get-VideoQuality([string]$Path) {
    $height = 0; $bitRate = 0
    if (Test-Path -LiteralPath $ffprobe -PathType Leaf) {
        # ffprobe's warnings on stderr must not stop the sort (the script runs with 'Stop').
        $ErrorActionPreference = 'Continue'
        $info = & $ffprobe -v error -select_streams v:0 -show_entries 'stream=height:format=bit_rate' -of 'default=noprint_wrappers=1' $Path 2>$null
        $ErrorActionPreference = 'Stop'
        foreach ($line in @($info)) {
            if ($line -match '^height=(\d+)') { $height = [int]$Matches[1] }
            elseif ($line -match '^bit_rate=(\d+)') { $bitRate = [long]$Matches[1] }
        }
    }
    if (-not $height) {
        $name = [IO.Path]::GetFileNameWithoutExtension($Path)
        if ($name -match '(?i)(?:^|[^\d])(2160|1440|1080|720|576|480|360)[pi](?![a-z])') { $height = [int]$Matches[1] }
        elseif ($name -match '(?i)\b(?:4k|uhd)\b') { $height = 2160 }
        elseif ($name -match '(?i)\b(?:sdtv|dvd(?:rip)?|xvid|divx)\b') { $height = 480 }
    }
    return [pscustomobject]@{ Height = $height; BitRate = $bitRate }
}

# Returns a short reason when the new file is clearly better than the old one: a higher resolution, or the
# same resolution with at least a quarter more bit rate. Anything unknown counts as not better, so a copy
# is never replaced on a guess. $script:lastQualityNote tells why when it is not.
function Compare-VideoQuality([string]$New, [string]$Old) {
    $a = Get-VideoQuality $New; $b = Get-VideoQuality $Old
    $script:lastQualityNote = ''
    if (-not $a.Height -or -not $b.Height) { $script:lastQualityNote = 'the quality of one copy could not be read'; return $null }
    if ($a.Height -gt $b.Height) { return "$($a.Height)p over $($b.Height)p" }
    if ($a.Height -eq $b.Height -and $a.BitRate -and $b.BitRate -and $a.BitRate -ge 1.25 * $b.BitRate) {
        return "$($a.Height)p, $([int]($a.BitRate / 1000)) kb/s over $([int]($b.BitRate / 1000)) kb/s"
    }
    $script:lastQualityNote = "not better: $($a.Height)p against $($b.Height)p on the server"
    return $null
}

function Import-Episode([System.IO.FileInfo]$File, $Identity) {
    $numbering = ''
    if ($Identity.AbsoluteNumber) {
        $known = @(Find-Series $Identity.Series)
        $sonarr = if ($known.Count -eq 1) { Resolve-SonarrAbsolute $known[0].Folder $Identity.Episode }
        if ($sonarr) {
            $Identity = [pscustomobject]@{ Series = $Identity.Series; Season = $sonarr.Season; Episode = $sonarr.Episode; OriginalAbsolute = $Identity.Episode }
            $numbering = ', Sonarr numbering'
        } else { $numbering = ', TVmaze numbering' }
    }
    $Identity = Resolve-EpisodeSeason $Identity
    if (-not $Identity) { return "$($File.Name) - Could not verify the season for the absolute episode number." }
    $title = $Identity.Series
    if ($title.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
        $title.EndsWith('.') -or $title -match '^(CON|PRN|AUX|NUL|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3])(?:\.|$)') {
        return 'Show name is not a valid Windows folder name.'
    }
    Write-Diagnostic "Episode $($File.Name): read as '$($Identity.Series)' S$($Identity.Season)E$($Identity.Episode)$(if ($Identity.OriginalAbsolute) { " (absolute $($Identity.OriginalAbsolute)$numbering)" })"
    $existingSeries = @(Find-Series $title)
    Write-Diagnostic "  $lastSearchNote"
    if ($existingSeries.Count -gt 1) {
        Write-Diagnostic "  Result: more than one show folder matches: $(Format-SeriesMatches $existingSeries)"
        return "More than one series folder matches: $(Format-SeriesMatches $existingSeries)"
    }
    if ($existingSeries.Count -eq 1) {
        Use-Library $existingSeries[0].Library
        $title = $existingSeries[0].Folder.Name
        Write-Diagnostic "  Found show folder: $libraryLabel\$title"
    } else {
        Use-Library $showLibraries[0]
        Write-Diagnostic "  No show folder found. A new folder '$title' is created in $libraryLabel."
    }
    $seasonName = 'Season {0:D2}' -f $Identity.Season
    $episodeName = 'S{0:D2}E{1:D2}' -f $Identity.Season, $Identity.Episode
    $seriesPath = if ($UploadShare) { Join-Path $Shows $title } else { Get-LibraryDirectory $Shows $title }
    $seasonPath = if ($UploadShare) { Join-Path $seriesPath $seasonName } else { Get-LibraryDirectory $seriesPath $seasonName }
    $episodeToken = 'S0*{0}E0*{1}' -f $Identity.Season, $Identity.Episode
    $duplicatePattern = '(?:^|[^\p{L}\d])' + $episodeToken + '(?!\d)'
    $episodeCopies = @(if (Test-Path -LiteralPath $seasonPath -PathType Container) { Get-ListedItems $seasonPath | Where-Object {
        $_.Extension -in $videoExtensions -and $_.BaseName -match $duplicatePattern
    } })
    # Size only identifies candidates. Verify bytes before removing an Inbox copy.
    $sameCopy = $episodeCopies | Where-Object { $_.Length -eq $File.Length } | Select-Object -First 1
    if ($sameCopy -and -not $File.FullName.StartsWith("$(Join-Path $Inbox 'REPLACE')\", 'OrdinalIgnoreCase')) {
        Write-ProgressLine 'Verifying duplicate' 0 0 -1 $File.Name
        $verifyClock = [Diagnostics.Stopwatch]::StartNew()
        $different = ($sameCopy.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-ContentHash $File.FullName) -ne (Get-ContentHash $sameCopy.FullName)
        $script:verifySeconds += $verifyClock.Elapsed.TotalSeconds
        if ($different) {
            return Move-AlreadyThere $File 'Same size but unverified or different content. Compare both versions.'
        }
        Write-Diagnostic "  Found show folder; the same file is already on the server: $($sameCopy.Name)"
        return Remove-AlreadyThere $File "Episode already exists: $($sameCopy.Name) (the same file)."
    }
    # More than one copy of the episode: compare with the best one, not whichever is listed first.
    $existingEpisode = $episodeCopies | Sort-Object Length -Descending | Select-Object -First 1
    # A file in REPLACE takes the place of the episode on the server, whatever the two files' quality.
    # Any other file does so only when it is clearly better (see Compare-VideoQuality).
    $replacing = $File.FullName.StartsWith("$replaceFolder\", 'OrdinalIgnoreCase')
    # Two-part files read S01E09-E10 (or S01E09E10); "S01E05 - 005" is one episode and its absolute number.
    $twoPart = $existingEpisode -and $existingEpisode.BaseName -match ($episodeToken + '(?:-E?\d|E\d)')
    if ($existingEpisode -and $replacing) {
        if (-not $UploadShare) { return 'REPLACE works only when files are uploaded to the server.' }
        if ($twoPart) { return "The episode on the server is a two-part file ($($existingEpisode.Name)). Replace it in Sonarr instead." }
    } elseif ($existingEpisode) {
        $better = if ($UploadShare -and -not $twoPart) { Compare-VideoQuality $File.FullName $existingEpisode.FullName }
        if (-not $better) {
            $why = "Episode already exists: $title $episodeName$(if ($script:lastQualityNote) { " ($script:lastQualityNote)" })."
            return Move-AlreadyThere $File $why
        }
        Write-Diagnostic "  Better quality than the server's copy ($better): it replaces $($existingEpisode.Name)."
    }
    # Uploads finish only at the end of the pass, so a second copy of this episode in the same pass is caught here.
    if (-not $queuedInPass.Add("episode|$seasonPath|$episodeName")) { return Move-AlreadyThere $File "Episode already exists: $title $episodeName (another file in this batch)." }
    $destination = Join-Path $seasonPath "$title $episodeName$($File.Extension.ToLowerInvariant())"
    $created = New-Object 'System.Collections.Generic.List[string]'
    $message = "$(if ($existingEpisode) { 'Replaced' } else { 'Imported' }) $($File.Name) -> $title\$seasonName\$([IO.Path]::GetFileName($destination))"
    $entry = New-ImportEntry 'Episode' $File.FullName $seriesPath $destination $message
    # The server sets the old video aside and renames its subtitles to the new name (see publish-media.py).
    if ($existingEpisode) { $entry | Add-Member -NotePropertyName Replace -NotePropertyValue $existingEpisode.Name }
    if ($existingEpisode) { $replacedInPass[$existingEpisode.FullName] = $destination }
    try {
        # The .nfo and thumbnail are made from the local file; with uploads they are sent after the video.
        try { $assetWarning = Add-EpisodeAssets $File.FullName $destination $Identity $created $entry }
        catch { if (-not $UploadShare) { throw }; $assetWarning = $_.Exception.Message }
        Add-PendingRefresh $seriesPath -Titles
        Move-MediaFile $File.FullName $destination $entry
    } catch {
        foreach ($path in $created) { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
        foreach ($asset in $entry.Assets) { Remove-Item -LiteralPath $asset.File -ErrorAction SilentlyContinue }
        throw
    }
    $script:folderCache = $null
    $script:listingCache = @{}
    Write-Diagnostic "  Result: $(if ($UploadShare) { 'sent to the server as' } else { 'placed as' }) $libraryLabel\$title\$seasonName\$([IO.Path]::GetFileName($destination))"
    if ($assetWarning) { return "$($File.Name) - $assetWarning" }
}

# The language of a subtitle whose name has none, from the letters of its text: Arabic, Japanese, Korean,
# Chinese, Russian, Hebrew, Thai, Greek. Latin text is English when common English words make up a good part
# of it; otherwise (and when nothing can be read) Arabic, the language most subtitles here are in.
function Get-SubtitleLanguage([string]$Path, [string]$Fallback='ar') {
    try {
        $bytes = [IO.File]::ReadAllBytes($Path)
        $text = [Text.Encoding]::UTF8.GetString($bytes)
        # Not UTF-8: the Arabic Windows code page is the usual other encoding for these subtitles.
        if ($text.Contains([char]0xFFFD)) { $text = [Text.Encoding]::GetEncoding(1256).GetString($bytes) }
    } catch { return $Fallback }
    # Spoken lines only: ASS "Dialogue:" text after the 9th comma, without {\tags}; SRT lines that are not numbers or times.
    $all = $text -split "`r?`n"
    $dialogue = @($all | Where-Object { $_ -match '^Dialogue:' })
    $lines = if ($dialogue.Count) {
        foreach ($line in $dialogue) { ($line -split ',', 10)[9] -replace '\{[^}]*\}', '' -replace '\\[Nnh]', ' ' }
    } else {
        $all | Where-Object { $_ -notmatch '^\s*(?:\d+|\d\d:\d\d:\d\d[,.]\d+\s*-->.*)?\s*$' } | ForEach-Object { $_ -replace '<[^>]*>', '' }
    }
    $sample = ($lines | Select-Object -First 400) -join ' '
    $counts = [ordered]@{
        ar = ([regex]::Matches($sample, '\p{IsArabic}')).Count
        ja = ([regex]::Matches($sample, '[\p{IsHiragana}\p{IsKatakana}]')).Count
        ko = ([regex]::Matches($sample, '\p{IsHangulSyllables}')).Count
        zh = ([regex]::Matches($sample, '\p{IsCJKUnifiedIdeographs}')).Count
        ru = ([regex]::Matches($sample, '\p{IsCyrillic}')).Count
        he = ([regex]::Matches($sample, '\p{IsHebrew}')).Count
        th = ([regex]::Matches($sample, '\p{IsThai}')).Count
        el = ([regex]::Matches($sample, '\p{IsGreekandCoptic}')).Count
    }
    # Japanese text also uses Chinese characters: any kana makes it Japanese.
    if ($counts.ja -ge 20) { return 'ja' }
    $best = $counts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1
    if ($best.Value -ge 20) { return $best.Key }
    $words = @([regex]::Matches($sample.ToLowerInvariant(), '\b[a-z]+\b') | ForEach-Object Value)
    if ($words.Count -ge 50) {
        $common = @($words | Where-Object { $_ -in 'the','you','and','is','to','it','that','what','of','this','are','i','me','we','not','your' }).Count
        if ($common / $words.Count -ge 0.12) { return 'en' }
    }
    return $Fallback
}

function Import-Subtitle([System.IO.FileInfo]$File) {
    # " (2)" added to a second copy of a file is not part of its name.
    $stem = $File.BaseName.Trim() -replace '\s+\(\d{1,2}\)$', ''
    $suffix = New-Object 'System.Collections.Generic.List[string]'
    while ($stem -match '(?:\.(?<tag>[a-z]{2,15}(?:-[a-z0-9]{2,8})?)|\s*\[(?<tag>[^\[\]]+)\]|\s+(?<word>arabic|english|japanese|french|spanish|korean|chinese|german|turkish|\u0639\u0631\u0628\u064a|\u0627\u0644\u0639\u0631\u0628\u064a\u0629))$') {
        $matchText = $Matches[0]
        if ($Matches.word) { $tag = $Matches.word.ToLowerInvariant() }
        else { $tag = $Matches.tag.ToLowerInvariant() }
        if ($subtitleLanguageNames.ContainsKey($tag)) { $tag = $subtitleLanguageNames[$tag] }
        if ($tag -match '^(?:\u0639\u0631\u0628\u064a|\u0627\u0644\u0639\u0631\u0628\u064a\u0629)$') { $tag = 'ar' }
        if ($tag -notin $subtitleFlags -and -not $subtitleLanguages.ContainsKey(($tag -split '-', 2)[0])) { break }
        $suffix.Insert(0, $tag)
        $stem = $stem.Substring(0, $stem.Length - $matchText.Length).Trim()
    }
    $identity = Get-EpisodeIdentity $File $stem
    if (-not $identity) {
        Write-Diagnostic "Subtitle $($File.Name): no show name and episode number could be read from '$stem'."
        # Not an episode: a movie subtitle goes beside its movie in the Movies library.
        $movie = Find-MovieVideo $stem
        if ($movie -is [string]) {
            Write-Diagnostic "  Result: UNFOUND. $movie"
            return Move-UnmatchedSubtitle $File $movie
        }
        if ($movie) {
            Write-Diagnostic "  Matched video: $($movie.Directory.Name)\$($movie.Name)"
            $previous = [pscustomobject]@{ Label = $libraryLabel; Shows = $Shows; ServerShows = $ServerShows }
            Use-Library ([pscustomobject]@{ Label = $MoviesLabel; Shows = $Movies; ServerShows = $Movies })
            try { return Save-MatchedSubtitle $File $movie $suffix $null }
            finally { Use-Library $previous }
        }
        return Move-UnmatchedSubtitle $File 'Subtitle needs a show name and episode number, or a movie name and year.'
    }
    $absolute = if ($identity.AbsoluteNumber) { $identity.Episode }
    Write-Diagnostic "Subtitle $($File.Name): read as '$($identity.Series)' $(if ($absolute) { "absolute episode $absolute" } else { "S$($identity.Season)E$($identity.Episode)" })"
    $series = @(Find-Series $identity.Series)
    Write-Diagnostic "  $lastSearchNote"
    if ($series.Count -eq 0) {
        Write-Diagnostic '  Result: UNFOUND. No show folder matches this name.'
        return Move-UnmatchedSubtitle $File 'No show folder with this name was found in the Jellyfin libraries. See the diagnostic log.'
    }
    if ($series.Count -gt 1) {
        Write-Diagnostic "  Result: UNFOUND. More than one show folder matches: $(Format-SeriesMatches $series)"
        return Move-UnmatchedSubtitle $File "More than one show folder matches: $(Format-SeriesMatches $series)"
    }
    Use-Library $series[0].Library
    $seriesFolder = $series[0].Folder
    Write-Diagnostic "  Found show folder: $libraryLabel\$($seriesFolder.Name)"
    $allSeasons = @(Get-ListedItems $seriesFolder.FullName -Directories | Where-Object {
        -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
    })
    $videos = @()
    if ($absolute) {
        # A range or title number is not evidence for a single episode.
        # Sonarr anime names carry the absolute number as "… - 106 - …". It is checked first because
        # TVmaze's seasons can differ from Sonarr's, and its SxxEyy could name another episode in the library.
        $videos = @(foreach ($season in $allSeasons) {
            Get-ListedItems $season.FullName | Where-Object {
                -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                    $_.Extension -in $videoExtensions -and
                $_.BaseName -match ('(?:^|\s-\s)0*{0}(?=\s-\s|$)' -f $absolute) -and
                $_.BaseName -notmatch '\s-\s\d{1,4}-\d{1,4}(?:\s-\s|$)'
            }
        })
        Write-Diagnostic "  Looked for absolute number $absolute in all season folders: $($videos.Count) matching video(s)"
        if ($videos.Count -gt 1) {
            Write-Diagnostic "  Result: UNFOUND. Several videos carry absolute number ${absolute}: $(($videos.Name) -join '; ')"
            return Move-UnmatchedSubtitle $File 'A unique matching episode video was not found. See the diagnostic log.'
        }
        if ($videos.Count -eq 0) {
            $multi = @(foreach ($season in $allSeasons) {
                Get-ListedItems $season.FullName | Where-Object {
                    $_.Extension -in $videoExtensions -and (Test-AbsoluteNumber $_.BaseName $absolute)
                }
            })
            if ($multi.Count) { return Move-UnmatchedSubtitle $File 'Multi-episode video. A single subtitle cannot be assigned safely.' }
            $resolved = Resolve-EpisodeSeason $identity
            if (-not $resolved) {
                Write-Diagnostic "  Result: UNFOUND. No video carries absolute number $absolute, and TVmaze could not turn it into a season and episode."
                return Move-UnmatchedSubtitle $File "Could not verify the season for the subtitle's absolute episode number."
            }
            $identity = $resolved
            Write-Diagnostic "  TVmaze numbering: S$($identity.Season)E$($identity.Episode)"
        }
    }
    if ($videos.Count -eq 0) {
        $seasonPattern = '^(?:Season\s*|S)0*{0}$' -f $identity.Season
        $seasons = @($allSeasons | Where-Object { $_.Name -match $seasonPattern })
        # A range is "E05-06", "E05-E06" or "E05 & 06"; Sonarr's " - 005 - " after the episode is its absolute number.
        $episodeToken = '(?:S0*{0}[ ._-]*E|0*{0}x)0*{1}(?!\d|E\d|-\s*E?\d|\s*[&+]\s*E?\d)' -f $identity.Season, $identity.Episode
        $episodePattern = '(?:^|[^\p{L}\d])' + $episodeToken
        $videos = @(foreach ($season in $seasons) {
            Get-ListedItems $season.FullName | Where-Object {
                -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                    $_.Extension -in $videoExtensions -and $_.BaseName -match $episodePattern
            }
        })
        if ($videos.Count -gt 1) { $videos = @($videos | Where-Object BaseName -EQ $stem) }
        Write-Diagnostic "  Looked for S$($identity.Season)E$($identity.Episode) in: $(if ($seasons.Count) { ($seasons.Name) -join ', ' } else { "no 'Season $($identity.Season)' folder (folders: $(($allSeasons.Name) -join ', '))" }); $($videos.Count) matching video(s)"
        # No folder for that season: the library may number the show as one season (see Find-VideoBySeasonOrder).
        if (-not $videos.Count -and -not $seasons.Count -and -not $absolute -and $allSeasons.Count) {
            $videos = @(Find-VideoBySeasonOrder $identity $seriesFolder $allSeasons)
        }
    }
    if ($videos.Count -ne 1) {
        Write-Diagnostic "  Result: UNFOUND. $(if ($videos.Count) { "Several videos match: $(($videos.Name) -join '; ')" } else { 'No episode video matches.' })"
        if ($videos.Count -eq 0) {
            # Shows what the season holds, so a missing episode or an unusual file name is easy to spot.
            $near = @($allSeasons | Where-Object { $_.Name -match ('^Season\s+0*{0}$' -f $identity.Season) })
            if (-not $near.Count) { $near = @($allSeasons | Select-Object -First 1) }
            foreach ($season in $near) {
                $names = @(Get-ListedItems $season.FullName | Where-Object { $_.Extension -in $videoExtensions } |
                    Sort-Object Name | ForEach-Object Name)
                Write-Diagnostic "  $($season.Name) has $($names.Count) video(s): $(($names | Select-Object -First 8) -join '; ')$(if ($names.Count -gt 8) { '; …' })"
            }
        }
        return Move-UnmatchedSubtitle $File 'A unique matching episode video was not found. See the diagnostic log.'
    }
    $video = $videos[0]
    if ($stem -match '(?i)S\d{1,2}E\d{1,4}\s+-\s+(\d{3,4})\s+-\s+') {
        $requestedAbsolute = [int]$Matches[1]
        if ($video.BaseName -match '(?i)S\d{1,2}E\d{1,4}\s+-\s+(\d{3,4})\s+-\s+' -and [int]$Matches[1] -ne $requestedAbsolute) {
            return Move-UnmatchedSubtitle $File 'Season and absolute episode numbers disagree.'
        }
    }
    # Its video is being replaced in this sort: the subtitle follows the new video's name.
    if ($replacedInPass.ContainsKey($video.FullName)) { $video = [IO.FileInfo]$replacedInPass[$video.FullName] }
    Write-Diagnostic "  Matched video: $($video.Directory.Name)\$($video.Name)"
    return Save-MatchedSubtitle $File $video $suffix $seriesFolder
}

# The subtitle's name in the library (the video's name + its language) and the save. $SeriesFolder is
# $null for a movie: it has no episode numbers, and no show to refresh.
function Save-MatchedSubtitle([System.IO.FileInfo]$File, $Video, $Suffix, $SeriesFolder) {
    $name = $Video.BaseName
    # Jellyfin and Bazarr read the language from the name (Name.ar.ass); without one it shows as Unknown.
    $language = $null
    if (-not @($Suffix | Where-Object { $_ -notin $subtitleFlags }).Count) {
        $language = Get-SubtitleLanguage $File.FullName
        $Suffix.Insert(0, $language)
        Write-Diagnostic "  No language in the name; read from the text: $language"
    }
    if ($Suffix.Count) { $name += '.' + ($Suffix -join '.') }
    $destination = Join-Path $Video.DirectoryName ($name + $File.Extension.ToLowerInvariant())
    # Subtitles saved before languages were added to names (Video.ass) count as this one already being there.
    $untagged = Join-Path $Video.DirectoryName ($Video.BaseName + $File.Extension.ToLowerInvariant())
    if ($language -and (Test-Path -LiteralPath $untagged) -and -not (Test-Path -LiteralPath $destination) -and
        -not ((Get-Item -LiteralPath $untagged -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        (Get-SubtitleLanguage $untagged 'und') -eq $language) { $destination = $untagged }
    if (-not $queuedInPass.Add("subtitle|$destination")) {
        return Move-AlreadyThere $File "Another subtitle for this $(if ($SeriesFolder) { 'episode' } else { 'movie' }) and language is in the same batch."
    }
    if ($SeriesFolder -and $Video.BaseName -match '\s-\s0*\d{1,4}-0*\d{1,4}(?:\s-\s|$)|S\d+E\d+(?:E\d+|\s*[&+]\s*E?\d+|-\s*E?\d+|\s+-\s+E\d+)') {
        return Move-UnmatchedSubtitle $File 'Multi-episode file. Match manually.'
    }
    if (Test-Path -LiteralPath $destination) {
        if ((Get-Item -LiteralPath $destination -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unsafe subtitle destination.' }
        return Add-TimedSubtitle $Video $File $destination $SeriesFolder $true
    }
    return Add-TimedSubtitle $Video $File $destination $SeriesFolder $false
}

# A movie subtitle ("Clayface.2026.1080p….ar.srt", "Clayface (2026).ar.srt"): the title and year are read
# from its name, and it goes beside the only video in the one Movies folder with that title and year
# ("Clayface (2026)", or a folder named like the release). Returns the video, or the reason there is none.
function Find-MovieVideo([string]$Stem) {
    # A release name can carry more than one year ("Movie.1999.REMASTERED.2009"): each reading is tried, the
    # last year first, and the first one that finds a movie folder is used.
    $readings = @(Get-MovieTitles $Stem)
    if (-not $readings.Count) { return }
    if (-not $Movies) {
        Write-Diagnostic "  Read as the movie '$($readings[0].Title)' ($($readings[0].Year))"
        return 'No Movies library is set for this server. Add it in Settings, then sort again.'
    }
    $listed = @(Get-ListedItems $Movies -Directories | Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) })
    foreach ($wanted in $readings) {
        Write-Diagnostic "  Read as the movie '$($wanted.Title)' ($($wanted.Year))"
        # The folder is read every way too: Import options names it after the raw release ("Movie.1999.REMASTERED.2009").
        $folders = @($listed | Where-Object { @(Get-MovieTitles $_.Name | Where-Object { $_.Key -eq $wanted.Key -and $_.Year -eq $wanted.Year }).Count })
        if ($folders.Count) { break }
    }
    Write-Diagnostic "  Searched $MoviesLabel ($Movies): $($folders.Count) folder(s) for this title and year$(if ($folders.Count) { ': ' + ($folders.Name -join '; ') })"
    if ($folders.Count -eq 0) { return 'The movie is not in the Movies library yet. It is tried again on the next sort after the movie is added with Import options, or within 6 hours.' }
    if ($folders.Count -gt 1) { return "More than one movie folder matches: $($folders.Name -join '; ')" }
    $videos = @(Get-ListedItems $folders[0].FullName | Where-Object {
        -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $_.Extension -in $videoExtensions -and
            $_.BaseName -notmatch '(?i)(?:^|[-._ ])(?:sample|trailer)$'
    })
    if ($videos.Count -ne 1) { return "The movie folder has $($videos.Count) videos; match the subtitle by hand." }
    $videos[0]
}

# "Title (2026)", "Title.2026.1080p.WEB-DL…", "Title 2026": the title (and a key to compare it) and the year.
function Get-MovieTitle([string]$Name) { @(Get-MovieTitles $Name) | Select-Object -First 1 }

# Every reading of a name: a year in brackets is the only one; otherwise each year-like number, the last first
# ("Blade.Runner.2049.2017.1080p" is 2017, then 2049; "Movie.1999.REMASTERED.2009" is 2009, then 1999).
function Get-MovieTitles([string]$Name) {
    $bare = ($Name -replace '\s*(?:\[[^\[\]]*\]|\{[^{}]*\})', '').Trim()
    $titles = New-Object 'System.Collections.Generic.List[string]'
    $years = New-Object 'System.Collections.Generic.List[string]'
    if ($bare -match '^(?<title>.+?)\s*\((?<year>(?:19|20)\d{2})\)') { $titles.Add($Matches.title); $years.Add($Matches.year) }
    else {
        $tokens = @([regex]::Matches($bare, '[\s._-]+(?<year>(?:19|20)\d{2})(?=$|[\s._-])'))
        for ($i = $tokens.Count - 1; $i -ge 0; $i--) { $titles.Add($bare.Substring(0, $tokens[$i].Index)); $years.Add($tokens[$i].Groups['year'].Value) }
    }
    for ($i = 0; $i -lt $titles.Count; $i++) {
        $title = ($titles[$i] -replace '[._]', ' ' -replace '\s+', ' ').Trim(' -')
        $key = ($title -replace '[^\p{L}\p{N}]', '').ToLowerInvariant()
        if ($key) { [pscustomobject]@{ Title = $title; Key = $key; Year = [int]$years[$i] } }
    }
}

# Analyze a copy. Backups are associated with the destination and the exact bytes written.
function Get-TrackFiles($Video) {
    $files = @(Get-ListedItems $Video.DirectoryName)
    $others = @($files | Where-Object { $_.Extension -in $videoExtensions -and $_.FullName -ne $Video.FullName })
    foreach ($sub in $files) {
        if ($sub.Extension -notin $subtitleExtensions -or $sub.Attributes -band [IO.FileAttributes]::ReparsePoint -or
            -not $sub.Name.StartsWith($Video.BaseName + '.', 'OrdinalIgnoreCase')) { continue }
        $tail = $sub.BaseName.Substring($Video.BaseName.Length)
        if ($tail -and $tail -notmatch '^(?:\.[a-z]{2,3}(?:-[a-z0-9]{2,8})?|\.(?:default|forced|foreign|sdh|cc|hi))+$') { continue }
        if ($Track -eq 'Arabic' -and $tail -notmatch '\.ara?(?:[-.]|$)' -and ($tail -match '\.(?!sdh\b|cc\b|hi\b)[a-z]{2,3}(?:[-.]|$)' -or (Get-SubtitleLanguage $sub.FullName 'und') -ne 'ar')) { continue }
        if ($Track -eq 'English' -and $tail -notmatch '\.eng?(?:[-.]|$)' -and ($tail -match '\.(?!sdh\b|cc\b|hi\b)[a-z]{2,3}(?:[-.]|$)' -or (Get-SubtitleLanguage $sub.FullName 'und') -ne 'en')) { continue }
        if (@($others | Where-Object { $_.BaseName.Length -ge $Video.BaseName.Length -and $sub.Name.StartsWith($_.BaseName + '.', 'OrdinalIgnoreCase') }).Count) { continue }
        $sub
    }
}

function Get-BackupFolder([string]$Target) {
    Join-Path (Join-Path $StateDirectory 'SubtitleBackups') (Get-TextHash $Target.ToLowerInvariant())
}

function Get-ContentHash([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash
}

function Save-TimedFile([string]$InputPath, [string]$Target, [string]$Expected, [string]$Original) {
    $folder = Get-BackupFolder $Target
    $newHash = Get-ContentHash $InputPath
    if ($Expected -and $newHash -eq $Expected) { return }
    if ($Expected -or $Original) {
        [void][IO.Directory]::CreateDirectory($folder)
        $before = if ($Expected) { $Target } else { $Original }
        $copy = Join-Path $folder (([guid]::NewGuid().ToString('N')) + '.tmp')
        Add-PartialFile 'temp' $copy
        try {
            [IO.File]::Copy($before,$copy)
            if ($Expected -and (Get-ContentHash $copy) -ne $Expected) { throw 'Subtitle changed during analysis. Please rescan.' }
            if ((Get-ContentHash $copy) -ne $newHash) {
                $backup = Join-Path $folder ($newHash + [IO.Path]::GetExtension($Target))
                if ([IO.File]::Exists($backup)) { [IO.File]::Copy($copy,$backup,$true) }
                else { [IO.File]::Move($copy,$backup) }
                [IO.File]::WriteAllText((Join-Path $folder 'target.txt'),$Target)
            }
        } finally { [IO.File]::Delete($copy); Remove-PartialFile $copy }
    }
    if ($Expected -and (Get-ContentHash $Target) -ne $Expected) { throw 'Subtitle changed before saving.' }
    if ($UploadShare) {
        $item = Start-ProtectedUpload $UploadShare $libraryLabel $Shows $InputPath $Target -Resync:([bool]$Expected)
        Wait-ProtectedUploads @($item)
        if ($item.Error) { throw $item.Error }
    } else {
        $stage = Join-Path ([IO.Path]::GetDirectoryName($Target)) ('.jellyfin-'+[guid]::NewGuid().ToString('N')+'.incoming')
        # "$stage.old" is not noted: after a failed replace it can hold the only copy of the subtitle.
        Add-PartialFile 'temp' $stage
        try {
            [IO.File]::Copy($InputPath,$stage)
            if ($Expected) { [IO.File]::Replace($stage,$Target,"$stage.old"); [IO.File]::Delete("$stage.old") }
            else { [IO.File]::Move($stage,$Target) }
        } finally { [IO.File]::Delete($stage); Remove-PartialFile $stage }
    }
    if ((Get-ContentHash $Target) -ne $newHash) { throw 'Saved subtitle could not be verified. Check the folder before retrying.' }
}

function Add-TimedSubtitle($Video,$File,[string]$Target,$SeriesFolder,[bool]$ReplaceOld) {
    $temp = Join-Path $StateDirectory ([guid]::NewGuid().ToString('N') + $File.Extension)
    $adjusted = Join-Path $StateDirectory ([guid]::NewGuid().ToString('N') + $File.Extension)
    try {
        $expected = if ($ReplaceOld) { Get-ContentHash $Target }
        $sourceHash = Get-ContentHash $File.FullName
        [IO.File]::Copy($File.FullName,$temp)
        if ($File.Extension -eq '.ass') { Repair-AssHeader $temp }
        $note = 'automatic sync off'
        if ($TimingPath) {
            Write-ProgressLine 'Checking subtitle timing' 0 0 -1 $File.Name
            try {
                $note = [SubtitleTiming]::Analyze($Video.FullName,$temp,$adjusted,$ffmpeg,$ffprobe,0)
                if ([IO.File]::Exists($adjusted)) { $tempToSave = $adjusted } else { $tempToSave = $temp }
            } catch {
                $reason = $_.Exception.GetBaseException().Message
                Write-Diagnostic "  Result: error. Timing not verified: $reason"
                return "Review needed. Kept in Inbox, library unchanged. $reason"
            }
        } else { $tempToSave = $temp }
        if ((Get-ContentHash $File.FullName) -ne $sourceHash) { throw 'Inbox subtitle changed during analysis.' }
        Save-TimedFile $tempToSave $Target $expected $File.FullName
        if ((Get-ContentHash $File.FullName) -eq $sourceHash) { [IO.File]::Delete($File.FullName) }
        [void]$seen.Remove($File.FullName)
        if ($SeriesFolder) {
            Add-PendingRefresh $SeriesFolder.FullName
            Write-IntegrationEvent 'Subtitle' $SeriesFolder.FullName $Video.FullName
        } else { $script:movieSubtitlesAdded = $true }   # Jellyfin scans for it at the end (Request-LibraryScan)
        $msg = "Imported subtitle $($File.Name) -> $(if (-not $SeriesFolder) { "$libraryLabel\$($Video.Directory.Name)\" })$([IO.Path]::GetFileName($Target)) | $note"
        Write-Activity $msg
        if ($Report) { Write-Host $msg }
    } finally { [IO.File]::Delete($temp); [IO.File]::Delete($adjusted) }
}

function Sync-ExistingSubtitles([string]$ListPath) {
    $videos = @(Get-Content -LiteralPath $ListPath -Encoding UTF8 | Where-Object { $_ } | Select-Object -Unique)
    $number = 0
    foreach ($videoPath in $videos) {
        $number++
        $video = Get-Item -LiteralPath $videoPath -ErrorAction SilentlyContinue
        if (-not $video -or $video.Extension -notin $videoExtensions -or ($video.Attributes -band [IO.FileAttributes]::ReparsePoint)) { "$videoPath - Missing or invalid video."; continue }
        $library = $showLibraries | Where-Object { $video.FullName.StartsWith($_.Shows.TrimEnd('\') + '\', 'OrdinalIgnoreCase') } | Select-Object -First 1
        if (-not $library) { "$videoPath - Outside the configured libraries."; continue }
        Use-Library $library
        $parent = $video.Directory
        while ($parent -and $parent.FullName.TrimEnd('\') -ne $Shows.TrimEnd('\') -and -not ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $parent=$parent.Parent }
        if (-not $parent -or $parent.FullName.TrimEnd('\') -ne $Shows.TrimEnd('\')) { "$videoPath - Unsafe folder."; continue }
        $subtitles = @(Get-TrackFiles $video)
        if (-not $subtitles.Count) { "$($video.Name) - No unique matching SRT or ASS file for this filter."; continue }
        foreach ($sub in $subtitles) {
            Write-ProgressLine 'Checking subtitle timing' $number $videos.Count -1 $sub.Name
            $temp = Join-Path $StateDirectory ([guid]::NewGuid().ToString('N') + $sub.Extension)
            try {
                $old = Get-ContentHash $sub.FullName
                if ($UndoTiming) {
                    $backup = Join-Path (Get-BackupFolder $sub.FullName) ($old + $sub.Extension)
                    if (-not [IO.File]::Exists($backup)) { throw 'No backup matches the current file.' }
                    [IO.File]::Copy($backup,$temp)
                    $note = 'restored previous subtitle'
                } else {
                    $note = [SubtitleTiming]::Analyze($video.FullName,$sub.FullName,$temp,$ffmpeg,$ffprobe,$DelayMs)
                    if (-not [IO.File]::Exists($temp)) { "$($sub.Name) - $note"; continue }
                }
                if ($PreviewOnly) { "$($sub.Name) - Preview | $note"; continue }
                Save-TimedFile $temp $sub.FullName $old ''
                Write-Activity "Subtitle saved $($sub.Name) | $note"
                "$($sub.Name) - Saved | $note"
            } catch { "$($sub.Name) - Review needed. $($_.Exception.GetBaseException().Message)" }
            finally { [IO.File]::Delete($temp) }
        }
    }
}


function Repair-AssHeader([string]$Path) {
    if ($UploadShare -and $Path.StartsWith("$Shows\", 'OrdinalIgnoreCase')) { return }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $head = [Text.Encoding]::UTF8.GetString($bytes,0,[Math]::Min($bytes.Length,128))
    if ($head -notmatch '^(?<prefix>[. \t\uFEFF\u200E\u200F\u202A-\u202E\u2066-\u2069]+)(?=\[Script Info\](?:\r?\n|$))') { return }
    $prefix = $Matches.prefix
    if ([string]::Equals($prefix,[string][char]0xFEFF,[StringComparison]::Ordinal)) { return }
    $offset = [Text.Encoding]::UTF8.GetByteCount($prefix)
    $bom = [byte[]](0xEF,0xBB,0xBF)
    $clean = New-Object byte[] ($bytes.Length - $offset + $bom.Length)
    [Buffer]::BlockCopy($bom,0,$clean,0,$bom.Length)
    [Buffer]::BlockCopy($bytes,$offset,$clean,$bom.Length,$bytes.Length-$offset)
    [IO.File]::WriteAllBytes($Path,$clean)
    Write-Activity "Repaired ASS header: $([IO.Path]::GetFileName($Path))"
}

function Move-UnmatchedSubtitle([System.IO.FileInfo]$File, [string]$Reason) {
    if ($File.FullName.StartsWith("$unfound\",'OrdinalIgnoreCase')) {
        # "Name (2).ass" made when the same subtitle was dropped twice: removed if it is the very same file.
        if ($File.BaseName -match '^(?<name>.+?)\s+\(\d{1,3}\)$') {
            $original = Join-Path $File.DirectoryName ($Matches.name + $File.Extension)
            if (Test-SameFile $File.FullName $original) {
                Remove-Item -LiteralPath $File.FullName
                $seen.Remove($File.FullName)
                Write-Activity "Removed a second copy in UNFOUND: $($File.Name) (same as $([IO.Path]::GetFileName($original)))."
                return "Removed. The same subtitle is already in UNFOUND as $([IO.Path]::GetFileName($original))."
            }
        }
        return "In UNFOUND. $Reason"
    }
    return Move-SetAside $File 'UNFOUND' $Reason
}

# True when both files exist and have the same bytes. Only small files (subtitles, .nfo) are compared:
# a video is never reported the same, so a second copy of a video is never removed.
function Test-SameFile([string]$First, [string]$Second) {
    if (-not (Test-Path -LiteralPath $First -PathType Leaf) -or -not (Test-Path -LiteralPath $Second -PathType Leaf)) { return $false }
    $a = [IO.FileInfo]$First; $b = [IO.FileInfo]$Second
    if ($a.Length -ne $b.Length -or $a.Length -gt 16MB -or $a.Extension -in $videoExtensions) { return $false }
    return [Linq.Enumerable]::SequenceEqual([byte[]][IO.File]::ReadAllBytes($First), [byte[]][IO.File]::ReadAllBytes($Second))
}

# A file that is already on the server leaves the Inbox, so later sorts do not go over it again.
# Nothing is deleted: it waits in ALREADY THERE (not sorted) for the user to check and remove.
# (User, 2026-12-05) A file the server already has is deleted for good instead of being kept, so it is never
# sorted again. Used only when the server's copy is known to be there and at least as good.
function Remove-AlreadyThere([System.IO.FileInfo]$File, [string]$Reason) {
    Remove-Item -LiteralPath $File.FullName -Force
    $seen.Remove($File.FullName)
    Write-Activity "Deleted $($File.Name): $Reason"
    return "Deleted. $Reason"
}

function Move-AlreadyThere([System.IO.FileInfo]$File, [string]$Reason) {
    return Move-SetAside $File 'ALREADY THERE' $Reason
}

function Move-SetAside([System.IO.FileInfo]$File, [string]$FolderName, [string]$Reason) {
    $targetFolder = Get-LibraryDirectory $Inbox $FolderName
    $relative = if ($File.DirectoryName -ne $Inbox) { $File.DirectoryName.Substring($Inbox.Length + 1) } else { '' }
    # A file set aside earlier (UNFOUND) keeps only its own subfolders, not the UNFOUND name.
    $relative = $relative -replace '^UNFOUND(?:\\|$)', ''
    foreach ($part in ($relative -split '\\' | Where-Object { $_ })) {
        $targetFolder = Get-LibraryDirectory $targetFolder $part
    }
    $destination = Join-Path $targetFolder $File.Name
    # The same file dropped again: the copy already set aside is enough (no data is lost).
    if (Test-SameFile $File.FullName $destination) {
        Remove-Item -LiteralPath $File.FullName
        $seen.Remove($File.FullName)
        Write-Activity "Removed a second copy: $($File.Name) (the same file is already in $FolderName)."
        return "Removed. The same file is already in $FolderName. $Reason"
    }
    $number = 1
    while (Test-Path -LiteralPath $destination) {
        $destination = Join-Path $targetFolder ('{0} ({1}){2}' -f $File.BaseName, (++$number), $File.Extension)
    }
    [IO.File]::Move($File.FullName,$destination)
    $seen[$destination] = $seen[$File.FullName]
    $seen.Remove($File.FullName)
    Write-Activity "Moved to ${FolderName}: $($File.Name). $Reason"
    return "Moved to $FolderName. $Reason"
}

$Inbox = (Get-Item -LiteralPath $Inbox -Force).FullName
$Shows = (Get-Item -LiteralPath $Shows -Force).FullName
if ($Inbox.StartsWith('\\')) { $Inbox = $Inbox.TrimEnd('\') }
if ($Shows.StartsWith('\\')) { $Shows = $Shows.TrimEnd('\') }
if (-not $ServerShows) { $ServerShows = $Shows }
$serverShowsRoot = $ServerShows.Replace('\', '/').TrimEnd('/')
foreach ($root in @($Inbox, $Shows)) {
    $item = Get-Item -LiteralPath $root -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe folder: $root" }
}
if ($Inbox -eq $Shows -or $Inbox.StartsWith("$Shows\", 'OrdinalIgnoreCase') -or $Shows.StartsWith("$Inbox\", 'OrdinalIgnoreCase')) {
    throw 'Inbox and Shows must be separate folders.'
}
# The first library is where new shows go; the others are searched for existing show folders.
$showLibraries = New-Object 'System.Collections.Generic.List[object]'
$showLibraries.Add([pscustomobject]@{ Label = $ShowsLabel; Shows = $Shows; ServerShows = $ServerShows })
if ($OtherLibraries) {
    foreach ($entry in (ConvertFrom-Json $OtherLibraries)) {
        if (-not $entry.Shows -or -not $entry.Label -or $entry.Label -notmatch '^[A-Za-z0-9]+$') { continue }
        try { $item = Get-Item -LiteralPath $entry.Shows -Force }
        catch { Write-Diagnostic "Library $($entry.Label) is unavailable and was skipped: $($entry.Shows)"; continue }
        $path = $item.FullName
        if ($path.StartsWith('\\')) { $path = $path.TrimEnd('\') }
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unsafe folder: $path" }
        if (@($showLibraries | Where-Object { $_.Shows -eq $path -or $_.Shows.StartsWith("$path\", 'OrdinalIgnoreCase') -or $path.StartsWith("$($_.Shows)\", 'OrdinalIgnoreCase') }).Count -or
            $Inbox -eq $path -or $Inbox.StartsWith("$path\", 'OrdinalIgnoreCase') -or $path.StartsWith("$Inbox\", 'OrdinalIgnoreCase')) {
            throw "Library folders and the Inbox must be separate: $path"
        }
        $serverPath = if ($entry.ServerShows) { [string]$entry.ServerShows } else { $path }
        $showLibraries.Add([pscustomobject]@{ Label = [string]$entry.Label; Shows = $path; ServerShows = $serverPath })
    }
}
Use-Library $showLibraries[0]
# A Movies folder that cannot be used leaves movie subtitles in UNFOUND (with the reason); it stops nothing else.
if ($Movies) {
    try {
        $item = Get-Item -LiteralPath $Movies -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe folder.' }
        $Movies = $item.FullName.TrimEnd('\')
        # Kept apart from the Inbox and the show libraries, like those are from each other.
        foreach ($other in @($Inbox) + @($showLibraries | ForEach-Object { $_.Shows })) {
            if ($other -eq $Movies -or $other.StartsWith("$Movies\", 'OrdinalIgnoreCase') -or $Movies.StartsWith("$other\", 'OrdinalIgnoreCase')) {
                throw "It overlaps $other."
            }
        }
    } catch {
        Write-Diagnostic "Movies library $MoviesLabel cannot be used, so movie subtitles wait: $Movies ($($_.Exception.Message))"
        $Movies = $null
    }
}

# Another sort (or the service update after it) holding the lock: this one waits for it, up to 30 minutes,
# and then goes on by itself.
$runLock = $null
$lockClock = [Diagnostics.Stopwatch]::StartNew()
while (-not $runLock) {
    try {
        $runLock = [IO.File]::Open((Join-Path $StateDirectory 'sort.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        if (($_.Exception.HResult -band 0xffff) -notin 32,33) { throw }
        if ($lockClock.Elapsed.TotalMinutes -ge 30) {
            Write-Host 'The sorter is already running. It did not finish within 30 minutes; sort again later.'
            return
        }
        Write-ProgressLine 'Waiting for the previous sort to finish' 0 0 -1 ''
        Start-Sleep -Seconds 2
    }
}
# With the lock held no other sort runs: what a stopped one left half made goes now (a held Inbox file comes back).
try { Clear-PartialFiles } catch { Write-Activity "Leftover cleanup failed: $($_.Exception.Message)" }
foreach ($leftover in Get-ChildItem -LiteralPath $StateDirectory -File -Force -ErrorAction SilentlyContinue) {
    if ($leftover.Name -match '^[0-9a-f]{32}\.(?:tmp|srt|ass)$') { Remove-Item -LiteralPath $leftover.FullName -Force -ErrorAction SilentlyContinue }
}
$unfound = Get-LibraryDirectory $Inbox 'UNFOUND'
# Episodes put here replace the copy already on the server, whatever its quality (the old video is set
# aside on the server, not deleted, and its subtitles are renamed to stay with the new one).
$replaceFolder = Get-LibraryDirectory $Inbox 'REPLACE'

if (-not $RunForSeconds -or -not (Test-Path -LiteralPath $logFile)) {
    Write-Activity "Started. Inbox: $Inbox; library: $Shows"
}
$stopwatch = [Diagnostics.Stopwatch]::StartNew()
foreach ($path in $RepairEpisodePaths) {
    $file = Get-Item -LiteralPath $path
    if (-not $file.FullName.StartsWith("$Shows\", 'OrdinalIgnoreCase') -or
        $file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Invalid episode repair path: $path" }
    $identity = Get-EpisodeIdentity $file
    if (-not $identity) { throw "Could not identify repair episode: $path" }
    $created = New-Object 'System.Collections.Generic.List[string]'
    $assetWarning = Add-EpisodeAssets $file.FullName $file.FullName $identity $created
    Add-PendingRefresh $file.Directory.Parent.FullName -Titles
    if ($Report) { Write-Host "Prepared local episode metadata: $($file.Name)"; if ($assetWarning) { Write-Host $assetWarning } }
}
foreach ($path in $RepairSubtitlePaths) {
    $subtitle = Get-Item -LiteralPath $path
    if (-not $subtitle.FullName.StartsWith("$Shows\",'OrdinalIgnoreCase') -or $subtitle.Extension -ne '.ass' -or
        ($subtitle.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Invalid subtitle repair path: $path" }
    Repair-AssHeader $subtitle.FullName
    Add-PendingRefresh $subtitle.Directory.Parent.FullName
}
# Seconds spent per stage, reported to the app at the end ("##T|stage|seconds") for its Desktop log.
$timings = [ordered]@{ 'Sorting' = 0.0; 'Uploads' = 0.0; 'Verifying copies' = 0.0; 'Updating Jellyfin' = 0.0 }
# Subtitles in UNFOUND wait for their episode to reach the server. They are tried again only when that can
# have happened: a video was added since the last try (see Complete-ImportEntry), 6 hours have passed, or a
# full title scan was asked for. Other sorts handle only the new files.
$unfoundRetryFile = Join-Path $StateDirectory 'unfound-retried.txt'
$lastUnfoundRetry = [DateTime]::MinValue
if (Test-Path -LiteralPath $unfoundRetryFile -PathType Leaf) {
    [void][DateTime]::TryParse((Get-Content -LiteralPath $unfoundRetryFile -TotalCount 1), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$lastUnfoundRetry)
}
if ($SyncList) {
    # Only the subtitle sync asked for in the Subtitles tab; the Inbox is not sorted in this run.
    try { Sync-ExistingSubtitles $SyncList } finally { $runLock.Dispose() }
    return
}
$retryUnfound = $FullTitleScan -or $RetryUnfound -or ([DateTime]::UtcNow - $lastUnfoundRetry).TotalHours -ge 6
if ($retryUnfound -and -not $OnlyList) { Set-Content -LiteralPath $unfoundRetryFile -Value ([DateTime]::UtcNow.ToString('o')) -Encoding UTF8 }
do {
    $waiting = $true
    $passClock = [Diagnostics.Stopwatch]::StartNew()
    $slotWaitBefore = Get-UploadSlotWait
    $verifyBefore = $verifySeconds
    try {
        $inboxFiles = @(Get-SafeInboxFiles $Inbox | Sort-Object { $_.Extension -in $subtitleExtensions })
        $files = if ($retryUnfound) { $inboxFiles } else {
            @($inboxFiles | Where-Object { -not $_.FullName.StartsWith("$unfound\", 'OrdinalIgnoreCase') })
        }
        if ($OnlyList) {
            $files=@($files | Where-Object { $allowed[$_.FullName] -eq "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" })
        }
        if ($ManualReplace -and -not $OnlyList) {
            $files=@($files | Where-Object { -not $_.FullName.StartsWith("$replaceFolder\",'OrdinalIgnoreCase') })
        }
        if ($skipFiles.Count) { $files = @($files | Where-Object { -not $skipFiles.Contains($_.FullName) }) }
        $script:folderCache = $null
        $script:listingCache = @{}
        $queuedInPass = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        # Videos replaced in this pass: old path -> new path, so their new subtitles take the new name.
        $replacedInPass = @{}
        $waiting = $false
        $number = 0
        $pending = @(foreach ($file in $files) {
            # Debian has stopped publishing (see Get-ServiceStallMessage): nothing more can reach the server,
            # so the rest of the Inbox is left for the next sort instead of waiting on each file.
            if ($UploadShare -and $script:uploadServiceStalled) {
                "Sorting stopped: $($files.Count - $number) file(s) not sorted. $script:uploadServiceStalled"
                break
            }
            Write-ProgressLine 'Sorting' (++$number) $files.Count -1 $file.Name
            if (-not (Test-Ready $file)) {
                $waiting = $true
                if ($Report) { "$($file.Name) - File is empty, open, or still being copied. Run again once copying finishes." }
                continue
            }
            # A file's entry is written again on a retry pass only when something in it changed.
            $diagnosticKey = "$($file.Name)|$($file.Length)"
            $script:diagnosticBuffer = New-Object 'System.Collections.Generic.List[string]'
            try {
                if ($file.Extension -in $subtitleExtensions) {
                    # Resolve against the final video, including uploads in this same batch.
                    if ($uploadQueue.Count) { Complete-QueuedUploads }
                    $result = Import-Subtitle $file
                    if ($result) { "$($file.Name) - $result" }
                    continue
                }
                $identity = Get-EpisodeIdentity $file
                if (-not $identity) { "$($file.Name) - Episode or series name could not be identified."; continue }
                $result = Import-Episode $file $identity
                if ($result) { "$($file.Name) - $result" }
            } catch {
                Write-Diagnostic "  Result: error. $($_.Exception.Message)"
                "$($file.Name) - $($_.Exception.Message)"
            } finally {
                $lines = $script:diagnosticBuffer
                $script:diagnosticBuffer = $null
                # Only problems are logged: a file placed, or set aside because it is already on the server, is not.
                $problem = @($lines | Where-Object { $_ -match '^\s*Result: (?:UNFOUND|error)' }).Count -gt 0
                if ($problem) {
                    $hash = Get-TextHash ($lines -join "`n")
                    if ($diagnosed[$diagnosticKey] -ne $hash) {
                        foreach ($line in $lines) { Write-Diagnostic $line }
                        $diagnosed[$diagnosticKey] = $hash
                    }
                } else { $diagnosed.Remove($diagnosticKey) }
            }
        })
        $script:diagnosticBuffer = $null
        # Waiting for a free upload slot happens inside the pass but is upload time.
        $slotWaited = (Get-UploadSlotWait) - $slotWaitBefore
        $passVerified = $verifySeconds - $verifyBefore
        $timings['Sorting'] += $passClock.Elapsed.TotalSeconds - $slotWaited - $passVerified
        $timings['Uploads'] += $slotWaited
        $timings['Verifying copies'] += $passVerified
        # This pass's uploads are finished together; any that failed are reported like the other files.
        $verifyBefore = $verifySeconds
        $uploadClock = [Diagnostics.Stopwatch]::StartNew()
        # An unexpected upload error is reported with the other results instead of ending the pass silently.
        try { $pending = @($pending) + @(Complete-QueuedUploads) }
        catch {
            Write-Diagnostic "Uploads failed: $($_.Exception.Message)"
            $pending = @($pending) + @("Uploads failed: $($_.Exception.Message) The files stay in the Inbox for the next sort.")
            $uploadQueue.Clear()
        }
        $uploadVerified = $verifySeconds - $verifyBefore
        $timings['Uploads'] += $uploadClock.Elapsed.TotalSeconds - $uploadVerified
        $timings['Verifying copies'] += $uploadVerified
        foreach ($path in @($seen.Keys)) {
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $seen.Remove($path) }
        }
        $statusLines = @('Jellyfin Episode Inbox', "Last check: $(Get-Date -Format s)")
        if ($pending.Count) { $statusLines += $pending }
        else { $statusLines += 'No files need review.' }
        Set-Content -LiteralPath $statusFile -Value $statusLines -Encoding UTF8
        # Keep the record of logged problems for files still in the Inbox only.
        $present = @{}
        foreach ($file in $inboxFiles) { $present["$($file.Name)|$($file.Length)"] = $true }
        foreach ($key in @($diagnosed.Keys)) { if (-not $present.ContainsKey($key)) { $diagnosed.Remove($key) } }
        try { Set-Content -LiteralPath $diagnosedFile -Value @($diagnosed.Keys | ForEach-Object { "$_`t$($diagnosed[$_])" }) -Encoding UTF8 } catch {}
    } catch {
        Write-Activity "Inbox scan failed: $($_.Exception.Message)"
        throw
    }
    # Every file was handled in this pass (none still copying): stop now instead of waiting out the time.
    if ($RunForSeconds -and -not $waiting) { break }
    if ($RunForSeconds -and ($stopwatch.Elapsed.TotalSeconds + $IntervalSeconds) -ge $RunForSeconds) { break }
    if (-not $Once) { Start-Sleep -Seconds $IntervalSeconds }
} while (-not $Once)
if ($Report -and (Test-Path -LiteralPath $statusFile)) {
    Get-Content -LiteralPath $statusFile | Select-Object -Skip 2
}
$refreshClock = [Diagnostics.Stopwatch]::StartNew()
if ($Refresh) {
    foreach ($library in $showLibraries) {
        Use-Library $library
        try {
            # Only the main library gets the full title pass; the others refresh the shows that changed.
            if ($library -eq $showLibraries[0]) { Update-PendingMetadata } else { Update-PendingMetadata -PendingOnly }
        } catch {
            $message = "Jellyfin metadata refresh is pending ($($library.Label)): $($_.Exception.Message)"
            Write-Activity $message
            Write-Host $message
        }
    }
    Use-Library $showLibraries[0]
    if ($movieSubtitlesAdded) { Request-LibraryScan }
}
$timings['Updating Jellyfin'] = $refreshClock.Elapsed.TotalSeconds
if ($ProgressLines) {
    # Upload time split into the copy to the share and the wait for Debian after the last copy (see Wait-ProtectedUploads).
    if (Get-Variable -Name uploadTimes -Scope Script -ErrorAction SilentlyContinue) {
        $timings['Upload copy (end)'] = $uploadTimes.Copy
        $timings['Server saving'] = $uploadTimes.Server
    }
    foreach ($stage in $timings.Keys) { Write-Host ('##T|{0}|{1:0.0}' -f $stage, $timings[$stage]) }
}
$runLock.Dispose()
