$ErrorActionPreference='Stop'
Add-Type -Path "$PSScriptRoot\..\Source\out\SubtitleTiming.dll"
$tests=@{'multiple.srt'='-6.000 s at .*then -12.000';'delay.srt'='\+3.250';'late.srt'='-1.550';'jump.srt'='\+2.000 s then \+92.000';'ref.srt'='Unchanged';'drift.srt'='rate 1.041667';'wrong.srt'='No reliable';'arabic.ass'='\+1.500';'bad.srt'='Invalid';'short.srt'='Too few';'bounds.srt'='bounds|reverse';'audio'='\+3.250'}
foreach($k in $tests.Keys){
    $video='movie.mkv';$file=$k
    if($k -eq 'audio'){$video='audio.mkv';$file='delay.srt'}
    try { $note=[SubtitleTiming]::Analyze("$pwd\$video","$pwd\$file","$pwd\result-$k",(Get-Command ffmpeg.exe).Source,(Get-Command ffprobe.exe).Source,0) }
    catch {$note=$_.Exception.GetBaseException().Message}
    Write-Host "$k $note"
    if($note -notmatch $tests[$k]){ $failed=$true }
}
if($failed){throw 'Timing tests failed'}
if((Get-FileHash ref.srt).Hash -ne (Get-FileHash result-delay.srt).Hash){throw 'Incorrect timing'}
if((Get-FileHash ref.srt).Hash -ne (Get-FileHash result-jump.srt).Hash){throw 'Incorrect split'}
if((Get-Content -Raw -Encoding UTF8 result-arabic.ass) -notmatch '\\i1'){throw 'ASS tags lost'}


if((Get-FileHash ref.srt).Hash -ne (Get-FileHash result-multiple.srt).Hash){throw 'Incorrect multi-cut result'}
