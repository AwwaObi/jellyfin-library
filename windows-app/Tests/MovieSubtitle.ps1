$ErrorActionPreference='Stop'
# Movie subtitles in the Inbox go beside their movie in Movies, through the upload queue (library "Movies").
# The mock server answers OK before the file is in place, as a slow listing would show it: the upload
# check opens the file itself and waits for it.
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$movies="$test\Movies"
$queue="$test\Queue"
New-Item -ItemType Directory -Path "$test\Shows","$movies\Clayface (2026)","$movies\Blade Runner 2049 (2017)","$movies\Other (2025)","$movies\Matrix (1999)","$movies\Old.Film.1999.REMASTERED.2009.1080p",$queue,"$test\State","$test\Inbox" | Out-Null
Copy-Item movie.mkv "$movies\Clayface (2026)\Clayface (2026).mkv"
Copy-Item movie.mkv "$movies\Blade Runner 2049 (2017)\Blade Runner 2049 (2017) [Bluray-1080p].mkv"
Copy-Item movie.mkv "$movies\Other (2025)\Other (2025).mkv"
Copy-Item movie.mkv "$movies\Matrix (1999)\Matrix (1999).mkv"
# A folder named by Import options after the raw release, with two years in it.
Copy-Item movie.mkv "$movies\Old.Film.1999.REMASTERED.2009.1080p\Old.Film.1999.REMASTERED.2009.1080p.mkv"
$srt="1`r`n00:00:01,000 --> 00:00:02,000`r`nمرحبا بكم`r`n"
$sources=foreach($name in 'Clayface.2026.1080p.REPACK.WEB-DL.AAC5.1.H.264-DUDU.ar.srt','Blade.Runner.2049.2017.1080p.BluRay.srt','Nope.2022.1080p.ar.srt','Matrix.1999.REMASTERED.2009.1080p.ar.srt','Old.Film.1999.1080p.ar.srt'){
    $path="$test\Inbox\$name"
    [IO.File]::WriteAllText($path,$srt,[Text.UTF8Encoding]::new($false))
    $path
}
$sources | Set-Content "$test\ready.txt" -Encoding UTF8
$job=Start-Job -ArgumentList $queue,$movies -ScriptBlock {
    param($queue,$movies)
    $deadline=[DateTime]::UtcNow.AddSeconds(40)
    while([DateTime]::UtcNow -lt $deadline) {
        foreach($ready in Get-ChildItem $queue -Filter *.ready) {
            $meta=Get-Content $ready.FullName -Raw | ConvertFrom-Json
            $stem=Join-Path $queue $ready.BaseName
            if ($meta.Library -ne 'Movies') { $answer="ERROR: wrong library $($meta.Library)" } else { $answer='OK' }
            [IO.File]::WriteAllText("$stem.tmp",$answer)
            [IO.File]::Move("$stem.tmp","$stem.result")
            Remove-Item -LiteralPath $ready.FullName
            if ($answer -eq 'OK') {
                Start-Sleep -Milliseconds 800
                Copy-Item "$stem.upload" (Join-Path $movies ($meta.Parts -join '\'))
            }
        }
        Start-Sleep -Milliseconds 50
    }
}
try {
    $parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";Once=$true;Report=$true;ReadyList="$test\ready.txt";UploadShare=$queue;TransferScript="$PSScriptRoot\..\Source\send-protected-media.ps1";Movies=$movies}
    $out = & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters 6>&1 | Out-String
    if (!(Test-Path -LiteralPath "$movies\Clayface (2026)\Clayface (2026).ar.srt")) { throw "Clayface subtitle not placed: $out" }
    if (!(Test-Path -LiteralPath "$movies\Blade Runner 2049 (2017)\Blade Runner 2049 (2017) [Bluray-1080p].ar.srt")) { throw "Blade Runner subtitle not placed (year read wrong?): $out" }
    if (Test-Path -LiteralPath $sources[0]) { throw 'Placed subtitle left in the Inbox' }
    if (!(Test-Path -LiteralPath "$test\Inbox\UNFOUND\Nope.2022.1080p.ar.srt")) { throw "Unknown movie not in UNFOUND: $out" }
    if ($out -notmatch 'not in the Movies library yet') { throw "No reason for the unknown movie: $out" }
    if (!(Test-Path -LiteralPath "$movies\Matrix (1999)\Matrix (1999).ar.srt")) { throw "Two-year release name not placed by its first year: $out" }
    if (!(Test-Path -LiteralPath "$movies\Old.Film.1999.REMASTERED.2009.1080p\Old.Film.1999.REMASTERED.2009.1080p.ar.srt")) { throw "Folder with two years not matched: $out" }
    if (@(Get-ChildItem "$movies\Other (2025)").Count -ne 1) { throw 'Another movie folder was touched' }
    'Movie subtitles PASS'
} finally { Stop-Job $job; Remove-Job $job }
