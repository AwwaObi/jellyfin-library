$ErrorActionPreference='Stop'
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$season="$test\Shows\Bookworm\Season 01"
$queue="$test\Queue"
New-Item -ItemType Directory -Path $season,$queue,"$test\State","$test\Inbox" | Out-Null
Copy-Item movie.mkv "$season\S01E01.mkv"
Copy-Item delay.srt "$season\S01E01.ar.srt"
Set-Content "$test\videos.txt" -Value "$season\S01E01.mkv" -Encoding UTF8
$job=Start-Job -ArgumentList $queue,$season -ScriptBlock {
    param($queue,$season)
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    while([DateTime]::UtcNow -lt $deadline) {
        $ready=Get-ChildItem $queue -Filter *.ready | Select-Object -First 1
        if($ready) {
            $meta=Get-Content $ready.FullName -Raw | ConvertFrom-Json
            $stem=Join-Path $queue $ready.BaseName
            $ok=$meta.Resync -and -not $meta.Sync -and $meta.Library -eq 'Anime' -and ($meta.Parts -join '/') -eq 'Bookworm/Season 01/S01E01.ar.srt'
            if($ok){Copy-Item "$stem.upload" "$season\S01E01.ar.srt" -Force}
            [IO.File]::WriteAllText("$stem.tmp",$(if($ok){'OK'}else{'ERROR: unexpected request'}))
            [IO.File]::Move("$stem.tmp","$stem.result")
            return
        }
        Start-Sleep -Milliseconds 50
    }
    throw 'No client request received'
}
try {
    $parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";TimingPath="$PSScriptRoot\..\Source\out\SubtitleTiming.dll";Once=$true;Report=$true;SyncList="$test\videos.txt";UploadShare=$queue;TransferScript="$PSScriptRoot\..\Source\send-protected-media.ps1"}
    & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters
    if((Get-FileHash "$season\S01E01.ar.srt").Hash -ne (Get-FileHash ref.srt).Hash){throw 'Queue test failed'}
    'Mock transfer passed'
} finally { Stop-Job $job; Remove-Job $job }
