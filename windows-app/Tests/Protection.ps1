$ErrorActionPreference='Stop'
$root="$pwd\reg-"+[guid]::NewGuid()
[void][IO.Directory]::CreateDirectory($root)
$asm=[Reflection.Assembly]::LoadFile("$PSScriptRoot\..\Source\out\Jellyfin-Setup.exe")
$w=$asm.GetType('Wizard')
$wsh=New-Object -ComObject WScript.Shell
$exe=[IO.Path]::GetFullPath("$PSScriptRoot\..\Source\out\Jellyfin-Library.exe")
$good=$wsh.CreateShortcut("$root\Jellyfin good.lnk")
$good.TargetPath=$exe;$good.Save()
$bad=$wsh.CreateShortcut("$root\Jellyfin broken.lnk")
$bad.TargetPath="$root\missing\Jellyfin-Library.exe";$bad.Save()
$w.GetMethod('RepairLinks').Invoke($null,@($root,$root))
if($wsh.CreateShortcut("$root\Jellyfin good.lnk").TargetPath -ne $exe -or $wsh.CreateShortcut("$root\Jellyfin broken.lnk").TargetPath -ne "$root\Jellyfin-Library.exe"){throw 'Shortcut bug'}
'Shortcut PASS'
Set-Content "$root\version.cs" '[assembly:System.Reflection.AssemblyVersion("9.0.0.0")]class T {static void Main(){}}'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /out:"$root\Jellyfin-Library.exe" "$root\version.cs"
$par=[object[]]@($root,$null,$null);$par[2]=[string[]]@()
$refused=$false
try{$w.GetMethod('Install').Invoke($null,$par)}catch{$refused=$true}
if(!$refused -or [Reflection.AssemblyName]::GetAssemblyName("$root\Jellyfin-Library.exe").Version.Major -ne 9){throw 'Rollback failed'}
'Downgrade protection PASS'
$app=[Reflection.Assembly]::LoadFile($exe)
$b=[Activator]::CreateInstance($app.GetType('LibraryWindow+Bucket'),$true)
$b.Root=$root;$b.Subfolders=$true;$b.Pattern='^[a-f0-9]{64}\.srt$'
$dir=New-Item -ItemType Directory "$root\$('A'*40)"
Set-Content "$root\test.srt" 'abc'
Set-Content "$dir\target.txt" "$root\test.srt" -Encoding UTF8
$active=(Get-FileHash "$root\test.srt").Hash
$k=50
foreach($h in $active,('B'*64),('C'*64)){
    Set-Content "$dir\$h.srt" 'backup'
    [IO.File]::SetLastWriteTimeUtc("$dir\$h.srt",[datetime]::UtcNow.AddDays(-$k));$k--
}
$b.Scan()
if($b.Old.Count -ne 1 -or $b.Old[0].Name -ne ('B'*64+'.srt')){throw 'Backup protection failed'}
'Storage protection PASS'
