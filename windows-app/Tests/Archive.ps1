$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
public class ShellTest {
[ComImport,Guid("b63ea76d-1f85-456f-a19c-48159efa858b"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface Item {void BindToHandler(IntPtr ctx,ref Guid handler,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out object result);}
[DllImport("shell32.dll",CharSet=CharSet.Unicode,PreserveSig=false)] static extern void SHParseDisplayName(string name,IntPtr ctx,out IntPtr pidl,uint mask,IntPtr attr);
[DllImport("shell32.dll",PreserveSig=false)] static extern void SHCreateShellItemArrayFromIDLists(uint count,IntPtr[] pidls,out Item item);
public static DataObject Read(string[] paths){
Item item;
IntPtr[] ids=new IntPtr[paths.Length];
try{
for(int n=0;n<paths.Length;n++)SHParseDisplayName(paths[n],IntPtr.Zero,out ids[n],0,IntPtr.Zero);
SHCreateShellItemArrayFromIDLists((uint)ids.Length,ids,out item);
}finally{foreach(IntPtr id in ids)if(id!=IntPtr.Zero)Marshal.FreeCoTaskMem(id);}
Guid h=new Guid("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4");
Guid d=typeof(System.Runtime.InteropServices.ComTypes.IDataObject).GUID;
object result;
item.BindToHandler(IntPtr.Zero,ref h,ref d,out result);
return new DataObject(result);
}
}
"@
$dir="$pwd\drag-"+[guid]::NewGuid()
[void][IO.Directory]::CreateDirectory($dir)
$name="الحلقة 01.ar.srt"
[IO.File]::WriteAllText("$dir\$name",("مرحبا بالعالم"*19000))
[IO.File]::WriteAllText("$dir\second.ass","[Script Info]")
[IO.File]::WriteAllText("$dir\note.txt","skip")
[IO.Compression.ZipFile]::CreateFromDirectory($dir,"$dir.zip")
$data=[ShellTest]::Read(@("$dir.zip\$name","$dir.zip\note.txt","$dir.zip\second.ass"))
$data.GetFormats($false)
$a=[Reflection.Assembly]::LoadFile("$PSScriptRoot\..\Source\out\Jellyfin-Library.exe")
$t=$a.GetType('LibraryWindow+ArchiveDrop')
$b=[Activator]::CreateInstance($t)
try{
$files=$b.Read($data,$false)
if ($files.Count -ne 2 -or [IO.Path]::GetFileName($files[0]) -ne $name -or (Get-FileHash -LiteralPath $files[0]).Hash -ne (Get-FileHash -LiteralPath "$dir\$name").Hash){throw 'mismatch'}
if ((Get-FileHash -LiteralPath $files[1]).Hash -ne (Get-FileHash -LiteralPath "$dir\second.ass").Hash){throw 'second file mismatch'}
'PASS shell ZIP' 
}finally{$b.Dispose()}
if(Test-Path -LiteralPath $files[0]){throw 'temp'}
# An ordinary file dragged from Explorer is used where it is: no copy in the temporary folder.
# Files inside %TEMP% are copied on purpose (archive tools extract there), so this needs a folder outside it.
if ("$dir\".StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()),[StringComparison]::OrdinalIgnoreCase)){ "SKIP ordinary file: run Archive.ps1 from a folder outside %TEMP%"; return }
$plain="$dir\plain.ass"
[IO.File]::WriteAllText($plain,"[Script Info]")
$data=[ShellTest]::Read(@($plain))
$b=[Activator]::CreateInstance($t)
try{
$files=$b.Read($data,$false)
if ($files.Count -ne 1 -or $files[0] -ne $plain){throw "ordinary file copied: $($files -join ', ')"}
'PASS ordinary file'
}finally{$b.Dispose()}
