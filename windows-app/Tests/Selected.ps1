$ErrorActionPreference='Stop'
$t="$pwd\scope-"+[guid]::NewGuid()
New-Item -ItemType Directory "$t\Inbox\Nested","$t\State","$t\Shows\Bookworm\Season 01" | Out-Null
foreach($n in 1,2,3){Copy-Item .\movie.mkv "$t\Shows\Bookworm\Season 01\Bookworm S01E0$n.mkv"}
Copy-Item .\delay.srt "$t\Inbox\Bookworm S01E01.ar.srt"
Copy-Item .\delay.srt "$t\Inbox\Bookworm S01E02.ar.srt"
Copy-Item .\delay.srt "$t\Inbox\Nested\Bookworm S01E03.ar.srt"
Set-Content "$t\skip.txt" "$t\Inbox\Bookworm S01E02.ar.srt"
$f=Get-Item "$t\Inbox\Bookworm S01E01.ar.srt"; Set-Content "$t\only.txt" "$($f.FullName)|$($f.Length)|$($f.LastWriteTimeUtc.Ticks)" -Encoding UTF8
& "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" -Inbox "$t\Inbox" -StateDirectory "$t\State" -Shows "$t\Shows" -OnlyList "$t\only.txt" -IntervalSeconds 2 -RunForSeconds 8 -Report -NoPrompt
Get-ChildItem "$t\Shows" -Recurse -Filter *.srt | Select-Object Name


if(@(Get-ChildItem "$t\Shows" -Recurse -Filter *.srt).Count -ne 1 -or !(Test-Path "$t\Inbox\Nested\Bookworm S01E03.ar.srt") -or !(Test-Path "$t\Inbox\Bookworm S01E02.ar.srt")){throw "Selection escaped"}
'Selection PASS'
