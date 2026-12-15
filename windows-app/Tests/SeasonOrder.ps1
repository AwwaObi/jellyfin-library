$ErrorActionPreference='Stop'
# A show kept as one season (TVDB order) gets subtitles named by broadcast season ("S4 - 13"): TVmaze's season
# lengths give episode 49, used only when the video's name carries TVmaze's title. Needs TVmaze (internet).
try { $list = Invoke-RestMethod 'https://api.tvmaze.com/shows/43540/episodes' -TimeoutSec 10; $episodes = @($list) }
# Exit code 2, not 0: an offline run must not count as a pass.
catch { 'Season order SKIPPED (TVmaze unreachable)'; exit 2 }
$s4e13 = $episodes | Where-Object { $_.season -eq 4 -and $_.number -eq 13 }
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N').Substring(0,8))
$season="$test\Shows\Bookworm [tvdbid-366263]\Season 01"
New-Item -ItemType Directory -Path $season,"$test\State","$test\Inbox" | Out-Null
$title = $s4e13.name -replace '[\\/:*?"<>|]', ''
$right = "Bookworm - S01E49 - 049 - $title"
Copy-Item movie.mkv "$season\$right.mkv"
# Episode 50 carries another title: S4E14 must not be put on it.
Copy-Item movie.mkv "$season\Bookworm - S01E50 - 050 - Not The Right Title.mkv"
$ass="[Script Info]`r`n[Events]`r`nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text`r`nDialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,مرحبا بكم في الحلقة`r`n"
$sources=foreach($n in 13,14){
    $path="$test\Inbox\[Celestial Dragons] Honzuki no Gekokujou S4 - $n.ass"
    [IO.File]::WriteAllText($path,$ass,[Text.UTF8Encoding]::new($false))
    $path
}
$sources | Set-Content "$test\ready.txt" -Encoding UTF8
$parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";Once=$true;Report=$true;ReadyList="$test\ready.txt"}
$out = & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters 6>&1 | Out-String
if (!(Test-Path -LiteralPath "$season\$right.ar.ass")) { throw "S4E13 not placed on episode 49: $out" }
if (!(Test-Path -LiteralPath "$test\Inbox\UNFOUND\[Celestial Dragons] Honzuki no Gekokujou S4 - 14.ass")) { throw "S4E14 was not kept back: $out" }
if (@(Get-ChildItem -LiteralPath $season -Filter *.ass).Count -ne 1) { throw 'A subtitle went on the episode with another title' }
'Season order PASS'
