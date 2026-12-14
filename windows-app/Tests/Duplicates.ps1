$ErrorActionPreference='Stop'
$root=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$folder="$root\Shows\Bookworm\Season 01"
New-Item -ItemType Directory "$root\Inbox","$root\State",$folder | Out-Null
foreach($n in 1,2){
    $name="Bookworm S01E0$n.mkv"
    [IO.File]::WriteAllText("$folder\$name","abc")
    [IO.File]::WriteAllText("$root\Inbox\$name",$(if($n -eq 1){"xyz"}else{"abc"}))
}
Get-ChildItem "$root\Inbox" -File | ForEach-Object FullName | Set-Content "$root\ready.txt" -Encoding UTF8
& "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" -Inbox "$root\Inbox" -Shows "$root\Shows" -StateDirectory "$root\State" -Once -Report -ReadyList "$root\ready.txt"
if([IO.File]::ReadAllText("$root\Inbox\ALREADY THERE\Bookworm S01E01.mkv") -ne 'xyz'){throw 'Missing different copy'}
if([IO.File]::ReadAllText("$folder\Bookworm S01E01.mkv") -ne 'abc'){throw 'Original changed'}
if(Test-Path "$root\Inbox\Bookworm S01E02.mkv"){throw 'Duplicate still present'}
'Duplicate checks passed'
