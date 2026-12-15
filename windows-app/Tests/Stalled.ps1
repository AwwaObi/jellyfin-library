$ErrorActionPreference='Stop'
# Debian stopped publishing: the first upload gives up after 3 minutes, the rest of the Inbox is left
# alone at once (not 3 more minutes per file), and every file stays in the Inbox. Takes about 3 minutes.
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$season="$test\Shows\Bookworm\Season 01"
$queue="$test\Queue"
New-Item -ItemType Directory -Path $season,$queue,"$test\State","$test\Inbox" | Out-Null
$subtitle="1`r`n00:00:01,000 --> 00:00:02,000`r`nمرحبا`r`n"
$sources=foreach($n in 4,5,6){
    Copy-Item movie.mkv "$season\Bookworm S01E0$n.mkv"
    $path="$test\Inbox\Bookworm S01E0$n.ar.srt"
    [IO.File]::WriteAllText($path,$subtitle,[Text.UTF8Encoding]::new($false))
    $path
}
$sources | Set-Content "$test\ready.txt" -Encoding UTF8
# The last time the service ran, as Debian writes it.
'{"Sync": false, "Workers": 2, "Problem": null, "Started": "2026-12-14T20:17:36Z"}' | Set-Content "$queue\server-sync.json" -Encoding ASCII
$parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";Once=$true;Report=$true;ReadyList="$test\ready.txt";UploadShare=$queue;TransferScript="$PSScriptRoot\..\Source\send-protected-media.ps1"}
$clock=[Diagnostics.Stopwatch]::StartNew()
$out = & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters 6>&1 | Out-String
$seconds=$clock.Elapsed.TotalSeconds
if ($out -notmatch 'Sorting stopped: 2 file\(s\) not sorted\. The Debian upload service is not publishing uploads') { throw "No stop line: $out" }
$lastRun=([DateTime]::Parse('2026-12-14T20:17:36Z',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)).ToLocalTime().ToString('yyyy-MM-dd HH:mm')
if ($out -notmatch [regex]::Escape("last server run: $lastRun")) { throw "No last run time: $out" }
if ($seconds -ge 240) { throw "Took $([int]$seconds) s: the files after the first one waited too" }
foreach($path in $sources){ if (!(Test-Path -LiteralPath $path)) { throw "File left the Inbox: $path" } }
"Stalled server PASS ($([int]$seconds) s)"
