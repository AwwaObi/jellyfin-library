param(
    [string]$Upload,
    [string]$Library,
    [string]$Root,
    [string]$Source,
    [string]$Destination,
    # A JSON list of { Library, Root, Source, Destination }: all are sent first, then waited for together.
    [string]$Batch,
    [switch]$ProgressLines,
    # The list of half-made files for this run (see Add-PartialFile).
    [string]$Journal
)

# Files that are only half written while a step runs: a copy, an upload, an Inbox file held while it is checked.
# Each is noted here before it is made and forgotten once the step ends. A run that was stopped (the app closed)
# leaves its notes, and the next run removes those files, or puts a held Inbox file back under its own name.
$partialJournal = if ($Journal) { $Journal } else { $null }

function Add-PartialFile([string]$Kind, [string]$Path, [string]$Original = '') {
    if (-not $script:partialJournal) { return }
    [IO.File]::AppendAllText($script:partialJournal, "$Kind|$Path|$Original`r`n", [Text.UTF8Encoding]::new($false))
}

function Remove-PartialFile([string]$Path) {
    if (-not $script:partialJournal -or -not [IO.File]::Exists($script:partialJournal)) { return }
    $lines = @([IO.File]::ReadAllLines($script:partialJournal) | Where-Object { $_ -and $_.Split('|')[1] -ne $Path })
    if ($lines.Count) { [IO.File]::WriteAllLines($script:partialJournal, [string[]]$lines, [Text.UTF8Encoding]::new($false)) }
    else { [IO.File]::Delete($script:partialJournal) }
}

# Only for a run that nothing else can be running beside (the sorter holds its lock).
function Clear-PartialFiles {
    if (-not $script:partialJournal -or -not [IO.File]::Exists($script:partialJournal)) { return }
    $kept = New-Object 'System.Collections.Generic.List[string]'
    foreach ($line in [IO.File]::ReadAllLines($script:partialJournal)) {
        $fields = $line.Split('|')
        if ($fields.Count -ne 3) { continue }
        $path = $fields[1]
        try {
            switch ($fields[0]) {
                'temp' { if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) } }
                # Once its request is queued (.ready) the server owns the upload: it is left alone then.
                'upload' {
                    $stem = $path.Substring(0, $path.Length - '.upload'.Length)
                    if (-not [IO.File]::Exists("$stem.ready")) {
                        foreach ($leftover in $path, "$stem.json") { if ([IO.File]::Exists($leftover)) { [IO.File]::Delete($leftover) } }
                    }
                }
                'held' {
                    if ([IO.File]::Exists($path)) {
                        if ([IO.File]::Exists($fields[2])) { throw "held file kept at $path" }
                        [IO.File]::Move($path, $fields[2])
                        Write-Host "Put back in the Inbox after an interrupted check: $([IO.Path]::GetFileName($fields[2]))"
                    }
                }
            }
        } catch { $kept.Add($line) }
    }
    if ($kept.Count) { [IO.File]::WriteAllLines($script:partialJournal, [string[]]$kept, [Text.UTF8Encoding]::new($false)) }
    else { [IO.File]::Delete($script:partialJournal) }
}

# Up to this many files are copied to the share at once; small files (subtitles, .nfo) no longer wait in line.
$MaxParallelUploads = 3
# 4 MB blocks: fewer round trips over SMB than 1 MB, which helps most on fast wired networks.
$CopyBlockSize = 4MB
$activeCopies = New-Object 'System.Collections.Generic.List[object]'
$shownUploadPercent = -1
# Seconds spent in Wait-ProtectedUploads: still copying, then waiting for Debian after the last copy.
$uploadTimes = @{ Copy = 0.0; Server = 0.0; SlotWait = 0.0 }

# Debian publishes the queue one file at a time, so a long queue (many episodes at once) can take a while.
# It is alive while queued requests keep disappearing; uploads only time out once it has stopped moving.
$serverProgressAt = [DateTime]::UtcNow
$readySample = $null
$readySampledAt = [DateTime]::MinValue
$uploadServiceVerified = $false
$uploadServiceStalled = $null
$queuedRequests = $null
$lastServerNudge = [DateTime]::MinValue
$uploadBytesDone = 0L
$uploadReportedAt = [DateTime]::MinValue

function Get-ReadyNames([string]$Upload) {
    $names = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    try { foreach ($path in [IO.Directory]::EnumerateFiles($Upload, '*.ready')) { [void]$names.Add([IO.Path]::GetFileName($path)) } }
    catch [IO.IOException] {}
    return ,$names
}

# Notes when Debian has taken a request off the queue since the last look (at most every 5 seconds).
function Update-ServerProgress([string]$Upload) {
    if (([DateTime]::UtcNow - $script:readySampledAt).TotalSeconds -lt 5) { return }
    $script:readySampledAt = [DateTime]::UtcNow
    $now = Get-ReadyNames $Upload
    if ($null -ne $script:readySample) {
        foreach ($name in $script:readySample) { if (-not $now.Contains($name)) { $script:serverProgressAt = [DateTime]::UtcNow; break } }
    }
    $script:readySample = $now
    # Debian starts on a change in the folder; a request that lands just as a run ends can wait for its slow
    # timer. When requests wait and nothing has moved for 40 seconds, a small file written and removed here
    # is such a change and starts it again (Debian only reads *.ready files).
    if ($now.Count -and ([DateTime]::UtcNow - $script:serverProgressAt).TotalSeconds -ge 40 -and
        ([DateTime]::UtcNow - $script:lastServerNudge).TotalSeconds -ge 40) {
        $script:lastServerNudge = [DateTime]::UtcNow
        $nudge = Join-Path $Upload ('nudge-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try { [IO.File]::WriteAllText($nudge, ''); [IO.File]::Delete($nudge) } catch {}
    }
}

# Before the first copy of a run: requests waiting 10 minutes or more mean either a long queue (fine) or a
# stopped service. Up to 90 seconds are spent finding out; when stopped, nothing more is sent.
function Assert-UploadServiceRunning([string]$Upload) {
    if ($script:uploadServiceStalled) { throw $script:uploadServiceStalled }
    if ($script:uploadServiceVerified) { return }
    $script:uploadServiceVerified = $true
    $oldest = $null
    try {
        $oldest = [IO.Directory]::EnumerateFiles($Upload, '*.ready') | ForEach-Object { [IO.File]::GetLastWriteTimeUtc($_) } |
            Sort-Object | Select-Object -First 1
    } catch [IO.IOException] {}
    if (-not $oldest -or ([DateTime]::UtcNow - $oldest).TotalMinutes -lt 10) { return }
    $start = [DateTime]::UtcNow
    $script:readySample = Get-ReadyNames $Upload
    $script:readySampledAt = $start
    while (([DateTime]::UtcNow - $start).TotalSeconds -lt 90) {
        Start-Sleep -Seconds 5
        Update-ServerProgress $Upload
        if ($script:serverProgressAt -gt $start) { return }
    }
    $script:uploadServiceStalled = Get-ServiceStallMessage $Upload $oldest
    throw $script:uploadServiceStalled
}

# Once the service is known to be stopped every later upload of the run fails at once with this (see
# Assert-UploadServiceRunning), and the sorter leaves the rest of the Inbox alone. The sorter and the app
# look for its first words. server-sync.json (written by Debian at the start and end of each run) gives the
# last time the service ran, when the server has it.
function Get-ServiceStallMessage([string]$Upload, [DateTime]$Since) {
    $lastRun = 'unknown'
    try {
        $status = [IO.File]::ReadAllText((Join-Path $Upload 'server-sync.json')) | ConvertFrom-Json
        $stamp = if ($status.Finished) { $status.Finished } else { $status.Started }
        if ($stamp) { $lastRun = ([DateTime]::Parse($stamp, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind)).ToLocalTime().ToString('yyyy-MM-dd HH:mm') }
    } catch {}
    ("The Debian upload service is not publishing uploads (queued since {0:yyyy-MM-dd HH:mm}; last server run: {1}). " +
        "The files stay in the Inbox. On the server run: sudo systemctl restart --no-block jellyfin-library-upload.service " +
        "jellyfin-library-upload.path jellyfin-library-upload.timer") -f $Since.ToLocalTime(), $lastRun
}

# A request for this exact file that an earlier sort left in the queue: it is waited for instead of sending
# the file again (a second copy would only be refused by Debian once the first is published).
function Find-QueuedUpload([string]$Upload, $Request) {
    if ($null -eq $script:queuedRequests) {
        $script:queuedRequests = @{}
        foreach ($name in (Get-ReadyNames $Upload)) {
            try {
                $queued = [IO.File]::ReadAllText((Join-Path $Upload $name)) | ConvertFrom-Json
                $id = "$($queued.Library)|$(@($queued.Parts) -join '/')|$($queued.Length)|$($queued.Replace)"
                if (-not $script:queuedRequests.ContainsKey($id)) { $script:queuedRequests[$id] = $name.Substring(0, $name.Length - 6) }
            } catch {}
        }
    }
    $id = "$($Request.Library)|$(@($Request.Parts) -join '/')|$($Request.Length)|$($Request.Replace)"
    $key = $script:queuedRequests[$id]
    if (-not $key -or -not (Test-Path -LiteralPath (Join-Path $Upload "$key.ready"))) { return $null }
    $script:queuedRequests.Remove($id)
    return $key
}

# Starts copying one file to the upload share and returns at once. When its copy ends it is queued for
# Debian (Step-ProtectedCopies); Wait-ProtectedUploads waits for Debian to publish it.
function Start-ProtectedUpload([string]$Upload, [string]$Library, [string]$Root, [string]$Source, [string]$Destination, [string]$Replace = '', [switch]$Resync) {
    $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $target = [IO.Path]::GetFullPath($Destination)
    if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid library path.' }
    Assert-UploadServiceRunning $Upload
    $length = ([IO.FileInfo]::new($Source)).Length
    $wanted = @{ Library = $Library; Parts = $target.Substring($prefix.Length).Split('\'); Length = $length; Replace = $Replace }
    $queuedKey = if ($Resync) { $null } else { Find-QueuedUpload $Upload $wanted }
    if ($queuedKey) {
        return [pscustomobject]@{
            Name = [IO.Path]::GetFileName($target); Target = $target; Length = $length; Request = $null
            Data = (Join-Path $Upload "$queuedKey.upload"); Draft = $null; Ready = (Join-Path $Upload "$queuedKey.ready")
            Receipt = (Join-Path $Upload "$queuedKey.result"); Input = $null; Output = $null; Task = $null
            Copied = $true; Deadline = [DateTime]::UtcNow.AddSeconds(180); VerifyUntil = $null; Done = $false; Error = $null
        }
    }
    # Copies that ended meanwhile go to Debian now, so the server starts on them at once.
    Step-ProtectedCopies
    # Wait for a free copy slot (counted as upload time, not sorting time).
    $slotClock = [Diagnostics.Stopwatch]::StartNew()
    while ($script:activeCopies.Count -ge $MaxParallelUploads) { Step-ProtectedCopies; Start-Sleep -Milliseconds 100 }
    $script:uploadTimes.SlotWait += $slotClock.Elapsed.TotalSeconds
    $key = [guid]::NewGuid().ToString('N')
    $data = Join-Path $Upload "$key.upload"
    $inputFile = [IO.File]::Open($Source, 'Open', 'Read', 'Read')
    $outputFile = $null
    try {
        $length = $inputFile.Length
        if ($length -eq 0) { throw 'The source file is empty.' }
        Add-PartialFile 'upload' $data
        $outputFile = [IO.File]::Open($data, 'CreateNew', 'Write', 'None')
        $request = @{ Library = $Library; Parts = $target.Substring($prefix.Length).Split('\'); Length = $length }
        # Replace: the name of the video this upload takes the place of, in the same folder (see publish-media.py).
        if ($Replace) { $request.Replace = $Replace }
        # Resync: a synced subtitle takes the place of the same subtitle already in the library (see publish-media.py).
        if ($Resync) { $request.Resync = $true }
        $request = $request | ConvertTo-Json -Compress
        $item = [pscustomobject]@{
            Name = [IO.Path]::GetFileName($target); Target = $target; Length = $length; Request = $request
            Data = $data; Draft = (Join-Path $Upload "$key.json"); Ready = (Join-Path $Upload "$key.ready"); Receipt = (Join-Path $Upload "$key.result")
            Input = $inputFile; Output = $outputFile; Task = $inputFile.CopyToAsync($outputFile, $CopyBlockSize)
            Copied = $false; Deadline = $null; VerifyUntil = $null; Done = $false; Error = $null
        }
    } catch {
        if ($outputFile) { $outputFile.Dispose() }
        $inputFile.Dispose()
        Remove-Item -LiteralPath $data -ErrorAction SilentlyContinue
        Remove-PartialFile $data
        throw
    }
    $script:activeCopies.Add($item)
    return $item
}

# Finishes the copies that are done (each is then queued for Debian) and reports the overall percentage.
function Step-ProtectedCopies {
    $total = 0; $written = 0
    foreach ($item in $script:activeCopies.ToArray()) {
        $total += $item.Length
        if (-not $item.Task.IsCompleted) {
            try { $written += $item.Output.Position } catch { }
            continue
        }
        $written += $item.Length
        $script:uploadBytesDone += $item.Length
        Complete-ProtectedCopy $item
    }
    # "##U|sent|left|files" for the app's upload row: bytes sent this run, bytes still to send now (twice a second).
    if ($ProgressLines -and ([DateTime]::UtcNow - $script:uploadReportedAt).TotalMilliseconds -ge 500) {
        $script:uploadReportedAt = [DateTime]::UtcNow
        $activeSent = 0; $activeLeft = 0
        foreach ($item in $script:activeCopies.ToArray()) {
            $position = 0
            try { $position = $item.Output.Position } catch { }
            $activeSent += $position; $activeLeft += $item.Length - $position
        }
        if ($script:uploadBytesDone -gt 0 -or $activeLeft -gt 0) {
            Write-Host "##U|$($script:uploadBytesDone + $activeSent)|$activeLeft|$($script:activeCopies.Count)"
        }
    }
    if ($ProgressLines -and $total -gt 0) {
        $percent = [int][Math]::Floor(100 * $written / $total)
        if ($percent -ne $script:shownUploadPercent) {
            $open = $script:activeCopies.ToArray()  # @() on this list fails in Windows PowerShell 5.1
            $label = if ($open.Count -eq 1) { $open[0].Name } elseif ($open.Count) { "$($open.Count) files" } else { 'last file' }
            Write-Host "##P|Uploading|0|0|$percent|$label"
            $script:shownUploadPercent = $percent
        }
    }
}

function Complete-ProtectedCopy($Item) {
    [void]$script:activeCopies.Remove($Item)
    $Item.Copied = $true
    $script:shownUploadPercent = -1
    try {
        if ($Item.Task.IsFaulted) { throw $Item.Task.Exception.InnerException }
        $Item.Output.Flush($true)
        if ($Item.Output.Length -ne $Item.Length) { throw 'The upload did not write the full file.' }
    } catch {
        $Item.Error = $_.Exception.Message
        $Item.Done = $true
    } finally {
        $Item.Output.Dispose()
        $Item.Input.Dispose()
    }
    if ($Item.Done) { Remove-Item -LiteralPath $Item.Data -ErrorAction SilentlyContinue; Remove-PartialFile $Item.Data; return }
    try {
        [IO.File]::WriteAllText($Item.Draft, $Item.Request, [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($Item.Draft, $Item.Ready)
        $Item.Deadline = [DateTime]::UtcNow.AddSeconds([Math]::Max(180, [Math]::Ceiling($Item.Length / 4MB)))
    } catch {
        $Item.Error = $_.Exception.Message
        $Item.Done = $true
        Remove-Item -LiteralPath $Item.Data, $Item.Draft -ErrorAction SilentlyContinue
    }
    # Queued for the server, or removed: no longer half made.
    Remove-PartialFile $Item.Data
}

# True when the published file opens by its own path with the expected length. Opened, not looked up in its
# folder: Windows keeps an SMB folder listing up to 10 seconds, so a file Debian has just placed stays out of
# a listing made moments before (each subtitle waited that long). A "not found" kept by Windows for up to
# 5 seconds only makes this return false until it expires; the caller tries again until VerifyUntil.
function Test-PublishedFile([string]$Path, [long]$Length) {
    try { $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete') }
    catch [IO.IOException] { return $false }
    catch [UnauthorizedAccessException] { return $false }
    try { return $stream.Length -eq $Length } finally { $stream.Dispose() }
}

# Waits for Debian to publish every queued upload. Each item ends with Done set and Error empty on success.
function Wait-ProtectedUploads($Uploads) {
    $open = @($Uploads | Where-Object { -not $_.Done })
    $shown = -1
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $copyEnded = $null
    while ($open.Count) {
        # Copies still running finish first; each is queued for Debian as soon as it ends.
        Step-ProtectedCopies
        if ($null -eq $copyEnded -and -not $script:activeCopies.Count) { $copyEnded = $clock.Elapsed.TotalSeconds }
        $queued = @($open | Where-Object { $_.Copied -and -not $_.Done })
        if ($ProgressLines -and $queued.Count -and $queued.Count -ne $shown -and -not $script:activeCopies.Count) {
            Write-Host "##P|Saving on the server|0|0|-1|$($queued.Count) file(s)"; $shown = $queued.Count
        }
        # Listing a folder asks the server each time; File.Exists can answer from Windows' "not found" cache for seconds.
        $receipts = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($folder in @($open | ForEach-Object { [IO.Path]::GetDirectoryName($_.Receipt) } | Sort-Object -Unique)) {
            try { foreach ($path in [IO.Directory]::EnumerateFiles($folder, '*.result')) { [void]$receipts.Add($path) } } catch [IO.IOException] {}
            Update-ServerProgress $folder
        }
        foreach ($item in $open) {
            if (-not $item.Copied -or $item.Done) { continue }
            if (-not $item.VerifyUntil) {
                if ($receipts.Contains($item.Receipt)) {
                    $result = [IO.File]::ReadAllText($item.Receipt)
                    Remove-Item -LiteralPath $item.Receipt -ErrorAction SilentlyContinue
                    if ($result -ne 'OK') {
                        # Servers set up before 2.1.4 refuse "%" in names ("100% ..."): say what to do.
                        if ($result -like 'ERROR: Invalid file name*' -and $item.Target.Contains('%')) {
                            $result = 'The server refuses "%" in names. Run setup-jellyfin-share.sh on the server again to update it, then sort again.'
                        }
                        $item.Error = $result; $item.Done = $true; continue
                    }
                    # Windows can cache negative SMB file lookups for several seconds.
                    $item.VerifyUntil = [DateTime]::UtcNow.AddSeconds(15)
                } elseif ([DateTime]::UtcNow -ge $item.Deadline -and ([DateTime]::UtcNow - $script:serverProgressAt).TotalMinutes -ge 3) {
                    # Past its own time, and Debian has published nothing for 3 minutes: the service has stopped.
                    # The rest of this run's uploads fail at once instead of waiting 3 minutes each.
                    if (-not $script:uploadServiceStalled) {
                        $since = $script:serverProgressAt
                        try {
                            $oldest = [IO.Directory]::EnumerateFiles([IO.Path]::GetDirectoryName($item.Ready), '*.ready') |
                                ForEach-Object { [IO.File]::GetLastWriteTimeUtc($_) } | Sort-Object | Select-Object -First 1
                            if ($oldest) { $since = $oldest }
                        } catch [IO.IOException] {}
                        $script:uploadServiceStalled = Get-ServiceStallMessage ([IO.Path]::GetDirectoryName($item.Ready)) $since
                    }
                    $item.Error = $script:uploadServiceStalled; $item.Done = $true; continue
                } else { continue }
            }
            if (Test-PublishedFile $item.Target $item.Length) { $item.Done = $true }
            elseif ([DateTime]::UtcNow -ge $item.VerifyUntil) {
                $item.Error = 'Debian finished the upload, but the destination could not be verified.'; $item.Done = $true
            }
        }
        $open = @($open | Where-Object { -not $_.Done })
        if ($open.Count) { Start-Sleep -Milliseconds 200 }
    }
    if ($null -eq $copyEnded) { $copyEnded = $clock.Elapsed.TotalSeconds }
    $script:uploadTimes.Copy += $copyEnded
    $script:uploadTimes.Server += $clock.Elapsed.TotalSeconds - $copyEnded
}

# One file, start to finish (used where a step needs the file in place before it goes on).
function Send-ProtectedMedia([string]$Upload, [string]$Library, [string]$Root, [string]$Source, [string]$Destination) {
    $item = Start-ProtectedUpload $Upload $Library $Root $Source $Destination
    Wait-ProtectedUploads @($item)
    if ($item.Error) { throw $item.Error }
}

if ($Upload) {
    $ErrorActionPreference = 'Stop'
    # The app runs one movie batch at a time, so what an earlier one left half made is removed first.
    Clear-PartialFiles
    if ($Batch) {
        # Prints "OK|source" or "ERROR|source|message" per file, after all of them are done.
        $entries = ConvertFrom-Json (Get-Content -LiteralPath $Batch -Raw -Encoding UTF8)
        $entries = @($entries)  # a JSON array arrives as one object until it is stored
        $number = 0
        $results = foreach ($entry in $entries) {
            if ($ProgressLines) { Write-Host "##P|Uploading|$((++$number))|$($entries.Count)|0|$([IO.Path]::GetFileName($entry.Destination))" }
            try { [pscustomobject]@{ Source = $entry.Source; Item = (Start-ProtectedUpload $Upload $entry.Library $entry.Root $entry.Source $entry.Destination); Error = $null } }
            catch { [pscustomobject]@{ Source = $entry.Source; Item = $null; Error = $_.Exception.Message } }
        }
        Wait-ProtectedUploads @($results | Where-Object Item | ForEach-Object Item)
        foreach ($result in @($results)) {
            $message = if ($result.Error) { $result.Error } elseif ($result.Item.Error) { $result.Item.Error }
            if ($message) { Write-Output "ERROR|$($result.Source)|$($message -replace '\r?\n', ' ')" } else { Write-Output "OK|$($result.Source)" }
        }
    } else {
        Send-ProtectedMedia $Upload $Library $Root $Source $Destination
    }
}
