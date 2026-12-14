param([switch]$Read)
$ErrorActionPreference='Stop'
Add-Type -Path "$PSScriptRoot\..\Source\out\SubtitleTiming.dll"
[SubtitleTiming]::CacheDirectory="$pwd\Cache"
$ffmpeg=if($Read){"$pwd\absent.exe"}else{(Get-Command ffmpeg.exe).Source}
foreach($video in 'movie.mkv','audio.mkv'){
    $message=[SubtitleTiming]::Analyze("$pwd\$video","$pwd\delay.srt","$pwd\cache-result.srt",$ffmpeg,(Get-Command ffprobe.exe).Source,0)
    if($message -notlike '+3.250 s*' -or (Get-FileHash cache-result.srt).Hash -ne (Get-FileHash ref.srt).Hash){throw "Cache mismatch $message"}
}
"Cache passed. Reused = $Read"
