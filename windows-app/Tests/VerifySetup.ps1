$ErrorActionPreference='Stop'
$w=[Reflection.Assembly]::LoadFile("$PSScriptRoot\..\Source\out\Jellyfin-Setup.exe").GetType("Wizard")
$test="$pwd\test-"+[guid]::NewGuid()
$params=[object[]]@("$test\App","$test\Inbox",$null)
$params[2]=[string[]]@("$test\Desktop","$test\Start")
$w.GetMethod('Install').Invoke($null,$params)
$w.GetMethod('Install').Invoke($null,$params)
if((Get-FileHash "$test\App\Jellyfin-Library.exe").Hash -ne (Get-FileHash "$PSScriptRoot\..\Source\out\Jellyfin-Library.exe").Hash){throw 'hash'}
if((Get-Content "$test\App\FirstInbox.txt") -ne "$test\Inbox"){throw 'preset'}
foreach($path in $params[2]){
if(@(Get-ChildItem $path -Filter *.lnk).Count -ne 1){throw 'links'}
$link=(New-Object -ComObject WScript.Shell).CreateShortcut("$path\Jellyfin Library.lnk")
if($link.TargetPath -ne "$test\App\Jellyfin-Library.exe"){throw 'target'}
}
Get-ChildItem $test -Recurse | Select-Object Name
'PASS'
