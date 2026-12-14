$ErrorActionPreference='Stop'
# Files a stopped sort left half made: removed on the next run, and a held Inbox file put back.
$t="$pwd\leftovers-"+[guid]::NewGuid()
New-Item -ItemType Directory "$t\Inbox","$t\State","$t\Shows\Bookworm\Season 01","$t\Queue" | Out-Null
$held="$t\Inbox\.verify-"+[guid]::NewGuid().ToString('N')+'.incoming'
[IO.File]::WriteAllText($held,'episode')
$temp="$t\Shows\Bookworm\Season 01\.jellyfin-"+[guid]::NewGuid().ToString('N')+'.incoming'
[IO.File]::WriteAllText($temp,'partial')
$lost="$t\Queue\"+[guid]::NewGuid().ToString('N')+'.upload'
[IO.File]::WriteAllText($lost,'partial')
$queued="$t\Queue\"+[guid]::NewGuid().ToString('N')
[IO.File]::WriteAllText("$queued.upload",'complete'); [IO.File]::WriteAllText("$queued.ready",'{}')
$stale="$t\State\"+[guid]::NewGuid().ToString('N')+'.srt'
[IO.File]::WriteAllText($stale,'1')
Set-Content "$t\State\partial-files.txt" -Encoding UTF8 -Value @("held|$held|$t\Inbox\held file.mkv","temp|$temp|","upload|$lost|","upload|$queued.upload|")
& "$PSScriptRoot\..\Source\jellyfin-episode-inbox.ps1" -Inbox "$t\Inbox" -Shows "$t\Shows" -StateDirectory "$t\State" -Once -Report -NoPrompt | Out-Null
if (!(Test-Path -LiteralPath "$t\Inbox\held file.mkv") -or (Test-Path -LiteralPath $held)) { throw 'Held file not put back' }
if ((Test-Path -LiteralPath $temp) -or (Test-Path -LiteralPath $lost) -or (Test-Path -LiteralPath $stale)) { throw 'Leftover kept' }
if (!(Test-Path -LiteralPath "$queued.upload")) { throw 'Queued upload removed' }
if (Test-Path -LiteralPath "$t\State\partial-files.txt") { throw 'Notes kept' }
'PASS leftovers'
# Curly quotes in a path survive the app's PowerShell quoting.
$a=[Reflection.Assembly]::LoadFile("$PSScriptRoot\..\Source\out\Jellyfin-Library.exe")
$literal=$a.GetType('LibraryWindow').GetMethod('Literal',[Reflection.BindingFlags]'NonPublic,Static')
foreach ($q in [char]0x27,[char]0x2018,[char]0x2019,[char]0x201A,[char]0x201B) {
    $path="C:\Shows\Frieren$($q)s Journey $q$q end"
    if ((Invoke-Expression $literal.Invoke($null,@($path))) -cne $path) { throw "Quote $([int]$q) broke the path" }
}
'PASS quotes'
