$ErrorActionPreference = 'Stop'
$w = $PSScriptRoot
$out = Join-Path $w 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:library /optimize+ /out:"$out\SubtitleTiming.dll" /r:System.Web.Extensions.dll "$w\SubtitleTiming.cs"
if ($LASTEXITCODE) { throw "Timing build failed" }
& $csc /nologo /target:winexe /optimize+ /out:"$out\Jellyfin-Library.exe" `
    /win32icon:"$w\assets\app.ico" /win32manifest:"$w\JellyfinLibraryApp.manifest" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    /r:System.Net.Http.dll /r:System.Management.dll /r:System.Security.dll /r:System.Xml.dll /r:Microsoft.VisualBasic.dll `
    /resource:"$w\assets\JellyfinLogo,JellyfinLogo" `
    /resource:"$w\jellyfin-subtitle-report.ps1,SubtitleReport" `
    /resource:"$w\jellyfin-episode-inbox.ps1,EpisodeSorter" `
    /resource:"$w\send-protected-media.ps1,ProtectedTransfer" /resource:"$out\SubtitleTiming.dll,SubtitleTiming" `
    "$w\Release.cs" "$w\ArchiveDrop.cs" "$w\Maintenance.cs" "$w\JellyfinLibraryApp.cs" "$w\JellyfinAutomation.cs" "$w\JellyfinServiceSync.cs" "$w\JellyfinServiceConnections.cs" "$w\JellyfinInbox.cs"
if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }


$resources = @()
foreach ($relative in @(
    'README-AR.md',
    'Source/assets/app.ico',
    'Source/assets/JellyfinLogo',
    'Source/build.ps1',
    'Source/ArchiveDrop.cs',
    'Source/jellyfin-episode-inbox.ps1',
    'Source/jellyfin-subtitle-report.ps1',
    'Source/JellyfinAutomation.cs',
    'Source/JellyfinInbox.cs',
    'Source/JellyfinLibraryApp.cs',
    'Source/JellyfinLibraryApp.manifest',
    'Source/JellyfinServiceConnections.cs',
    'Source/JellyfinServiceSync.cs',
    'Source/Maintenance.cs',
    'Source/Release.cs',
    'Source/send-protected-media.ps1',
    'Source/Setup.cs',
    'Source/SubtitleTiming.cs',
    'Tests/Archive.ps1',
    'Tests/Cache.ps1',
    'Tests/Duplicates.ps1',
    'Tests/Engine.ps1',
    'Tests/Fixtures.py',
    'Tests/Integration.ps1',
    'Tests/Lazy.ps1',
    'Tests/Leftovers.ps1',
    'Tests/MovieSubtitle.ps1',
    'Tests/Normal.ps1',
    'Tests/Percent.ps1',
    'Tests/Protection.ps1',
    'Tests/Race.ps1',
    'Tests/Report.ps1',
    'Tests/SeasonOrder.ps1',
    'Tests/Selected.ps1',
    'Tests/Stalled.ps1',
    'Tests/Transfer.ps1',
    'Tests/VerifySetup.ps1'
)) {
    $path = Join-Path (Split-Path $w -Parent) $relative
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing source: $relative" }
    $resources += "/resource:$path,SourceFile/$relative"
}
& $csc /nologo /target:winexe /optimize+ /out:"$out\Jellyfin-Setup.exe" /win32icon:"$w\assets\app.ico" /win32manifest:"$w\JellyfinLibraryApp.manifest" /r:Microsoft.CSharp.dll /resource:"$out\Jellyfin-Library.exe,App" @resources "$w\Release.cs" "$w\Setup.cs"
if ($LASTEXITCODE) { throw "Setup build failed" }


