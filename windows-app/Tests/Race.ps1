$ErrorActionPreference='Stop'
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$season="$test\Shows\Bookworm\Season 01"
$queue="$test\Queue"
New-Item -ItemType Directory -Path $season,$queue,"$test\State","$test\Inbox" | Out-Null
$source="$test\Inbox\Bookworm S01E04.mkv"
Copy-Item movie.mkv $source
$source | Set-Content "$test\ready.txt" -Encoding UTF8
$job=Start-Job -ArgumentList $queue,$season,$source -ScriptBlock {
    param($queue,$season,$source)
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    while([DateTime]::UtcNow -lt $deadline) {
        foreach($ready in Get-ChildItem $queue -Filter *.ready) {
            $meta=Get-Content $ready.FullName -Raw | ConvertFrom-Json
            $stem=Join-Path $queue $ready.BaseName
            Copy-Item "$stem.upload" (Join-Path $season $meta.Parts[-1])
            if ($meta.Parts[-1] -like '*.mkv'){[IO.File]::WriteAllText($source,'replacement')}
            [IO.File]::WriteAllText("$stem.tmp",'OK')
            [IO.File]::Move("$stem.tmp","$stem.result")
            Remove-Item -LiteralPath $ready.FullName
        }
        Start-Sleep -Milliseconds 50
    }
}
try {
    $parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";Once=$true;Report=$true;ReadyList="$test\ready.txt";UploadShare=$queue;TransferScript="$PSScriptRoot\..\Source\send-protected-media.ps1"}
    & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters
    if([IO.File]::ReadAllText($source) -ne 'replacement'){throw 'New source lost'}
    if((Get-FileHash "$season\Bookworm S01E04.mkv").Hash -ne (Get-FileHash movie.mkv).Hash){throw 'Wrong video'}
    'Source replacement PASS'
} finally { Stop-Job $job; Remove-Job $job }
