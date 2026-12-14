$ErrorActionPreference='Stop'
# A server set up before 2.1.4 refuses "%" in names: the app says how to update it, and the file stays.
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$queue="$test\Queue"
New-Item -ItemType Directory -Path "$test\Shows\100% Pascal-sensei\Season 01",$queue,"$test\State","$test\Inbox" | Out-Null
$source="$test\Inbox\100% Pascal-sensei S01E01.mkv"
Copy-Item -LiteralPath movie.mkv -Destination $source
$source | Set-Content "$test\ready.txt" -Encoding UTF8
$job=Start-Job -ArgumentList $queue -ScriptBlock {
    param($queue)
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    while([DateTime]::UtcNow -lt $deadline) {
        foreach($ready in Get-ChildItem $queue -Filter *.ready) {
            $stem=Join-Path $queue $ready.BaseName
            [IO.File]::WriteAllText("$stem.tmp",'ERROR: Invalid file name or size.')
            [IO.File]::Move("$stem.tmp","$stem.result")
            Remove-Item -LiteralPath $ready.FullName,"$stem.upload"
        }
        Start-Sleep -Milliseconds 50
    }
}
try {
    $parameters=@{Inbox="$test\Inbox";Shows="$test\Shows";StateDirectory="$test\State";Once=$true;Report=$true;ReadyList="$test\ready.txt";UploadShare=$queue;TransferScript="$PSScriptRoot\..\Source\send-protected-media.ps1"}
    $out = & "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" @parameters 6>&1 | Out-String
    if ($out -notmatch 'Run setup-jellyfin-share\.sh on the server again') { throw "No update hint: $out" }
    if (!(Test-Path -LiteralPath $source)) { throw 'File left the Inbox' }
    'Percent hint PASS'
} finally { Stop-Job $job; Remove-Job $job }
