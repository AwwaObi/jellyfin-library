$ErrorActionPreference='Stop'
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$season="$test\Shows\Bookworm\Season 01"
$state="$test\State"
$inbox="$test\Inbox"
New-Item -ItemType Directory -Path $season,$state,$inbox | Out-Null
$scriptPath="$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1"
$video="$season\Bookworm - S01E01"
Copy-Item movie.mkv "$video.mkv"
Copy-Item delay.srt "$video.ar.srt"
Copy-Item late.srt "$video.en.srt"
Copy-Item wrong.srt "$video.cut.ar.srt"
Copy-Item movie.mkv "$video.cut.mkv"
Set-Content -LiteralPath "$test\videos.txt" -Value "$video.mkv" -Encoding UTF8
$args1=@{Inbox=$inbox;Shows="$test\Shows";StateDirectory=$state;TimingPath="$PSScriptRoot\..\Source\out\SubtitleTiming.dll";Once=$true;Report=$true}
function Assert-ByteMatch($expected,$actual){
    if((Get-FileHash -LiteralPath $expected).Hash -ne (Get-FileHash -LiteralPath $actual).Hash){throw "Expected $expected at $actual"}
}
& $scriptPath @args1 -SyncList "$test\videos.txt" -PreviewOnly -Track Arabic
Assert-ByteMatch delay.srt "$video.ar.srt"
& $scriptPath @args1 -SyncList "$test\videos.txt" -Track Arabic
Assert-ByteMatch ref.srt "$video.ar.srt"
Assert-ByteMatch late.srt "$video.en.srt"
& $scriptPath @args1 -SyncList "$test\videos.txt" -Track Arabic -UndoTiming
Assert-ByteMatch delay.srt "$video.ar.srt"
& $scriptPath @args1 -SyncList "$test\videos.txt" -Track English -DelayMs -1550
Assert-ByteMatch ref.srt "$video.en.srt"
& $scriptPath @args1 -SyncList "$test\videos.txt" -DelayMs 500
Assert-ByteMatch wrong.srt "$video.cut.ar.srt"
Copy-Item movie.mkv "$season\Bookworm - S01E02.mkv"
Copy-Item movie.mkv "$season\Bookworm - S01E20.mkv"
Copy-Item movie.mkv "$season\Bookworm - S01E13 - 013 - Finale.mkv"
Copy-Item delay.srt "$inbox\Bookworm - S01E13 - 013 - Finale.ar.srt"
Copy-Item delay.srt "$inbox\Bookworm - S01E13 - 014 - Finale.en.srt"
Copy-Item jump.srt "$inbox\Bookworm_S01E02.ar.srt"
Copy-Item wrong.srt "$inbox\Bookworm - S01E01.ar.srt"
Copy-Item delay.srt "$inbox\Bookworm S01E20.ar.srt"
Copy-Item delay.srt "$inbox\Bookworm S01E01-E02.ar.srt"
$original=(Get-FileHash "$video.ar.srt").Hash
Get-ChildItem $inbox -File | ForEach-Object FullName | Set-Content "$test\ready.txt" -Encoding UTF8
& $scriptPath @args1 -ReadyList "$test\ready.txt"
Assert-ByteMatch ref.srt "$season\Bookworm - S01E02.ar.srt"
Assert-ByteMatch ref.srt "$season\Bookworm - S01E20.ar.srt"
Assert-ByteMatch wrong.srt "$inbox\Bookworm - S01E01.ar.srt"
Assert-ByteMatch delay.srt "$inbox\UNFOUND\Bookworm S01E01-E02.ar.srt"
if((Get-FileHash "$video.ar.srt").Hash -ne $original){throw 'Existing subtitle changed on failed sync'}
Assert-ByteMatch ref.srt "$season\Bookworm - S01E13 - 013 - Finale.ar.srt"
Assert-ByteMatch delay.srt "$inbox\UNFOUND\Bookworm - S01E13 - 014 - Finale.en.srt"
'Integration checks passed' 

