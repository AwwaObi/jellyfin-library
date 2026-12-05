# Builds Jellyfin-Library.exe from this folder and updates the installed copy in place
# (closes it, swaps the exe, keeps the old one as .bak, starts it again). No reinstall needed:
# settings, sign-in and the server connection live in %LOCALAPPDATA%\JellyfinEpisodeInbox and stay.
param([string]$Installed = "$env:USERPROFILE\Desktop\jelly\Jellyfin-Library.exe")
$ErrorActionPreference = 'Stop'
$w = $PSScriptRoot
$out = Join-Path $w 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /optimize+ /out:"$out\Jellyfin-Library.exe" `
    /win32icon:"$w\assets\app.ico" /win32manifest:"$w\JellyfinLibraryApp.manifest" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    /r:System.Net.Http.dll /r:System.Security.dll /r:System.Xml.dll /r:Microsoft.VisualBasic.dll `
    /resource:"$w\assets\JellyfinLogo,JellyfinLogo" `
    /resource:"$w\jellyfin-subtitle-report.ps1,SubtitleReport" `
    /resource:"$w\jellyfin-episode-inbox.ps1,EpisodeSorter" `
    /resource:"$w\send-protected-media.ps1,ProtectedTransfer" /resource:"$w\assets\alass-cli.exe,Alass" `
    "$w\JellyfinLibraryApp.cs" "$w\JellyfinAutomation.cs" "$w\JellyfinServiceSync.cs" "$w\JellyfinServiceConnections.cs" "$w\JellyfinInbox.cs"
if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }

# A sort or upload in progress is never cut off: the app is asked to close (it finishes the running sort
# first), and it is only stopped once no sorter is running. Stopping it mid-sort leaves the sorter running
# alone and holding its lock, and files dropped meanwhile wait.
# A sort is running while one of the sort locks is held (the app starts the sorter with an encoded command,
# so its command line does not name it; the lock is the reliable sign).
function Test-SortRunning {
    $locks = @(Get-ChildItem -Path "$env:LOCALAPPDATA\JellyfinEpisodeInbox" -Filter 'sort.lock' -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($lock in $locks) {
        try { $stream = [IO.File]::Open($lock.FullName, 'Open', 'ReadWrite', 'None'); $stream.Dispose() }
        catch [IO.IOException] { return $true }
        catch { }
    }
    return $false
}
function Wait-SortsDone([int]$Minutes) {
    $until = (Get-Date).AddMinutes($Minutes)
    while ((Test-SortRunning) -and (Get-Date) -lt $until) { Write-Host 'Waiting for the running sort to finish...'; Start-Sleep -Seconds 5 }
    return -not (Test-SortRunning)
}
# The app stays open and usable while a sort finishes; it is closed only once nothing is running.
if (-not (Wait-SortsDone 30)) { throw 'A sort is still running after 30 minutes. Nothing was replaced; try again later.' }
$running = @(Get-Process | Where-Object { $_.Path -eq $Installed })
# Every copy is stopped (also one only showing a message), so the file is free to replace.
foreach ($p in $running) { [void]$p.CloseMainWindow() }
foreach ($p in $running) { if (-not $p.WaitForExit(3000)) { try { $p.Kill(); [void]$p.WaitForExit() } catch {} } }
# A sort the app started in the moment before it stopped finishes on its own; the new app starts after it.
[void](Wait-SortsDone 30)
Copy-Item -LiteralPath $Installed -Destination "$Installed.bak" -Force
for ($try = 1; ; $try++) {
    try { Copy-Item -LiteralPath "$out\Jellyfin-Library.exe" -Destination $Installed -Force -ErrorAction Stop; break }
    catch {
        if ($try -ge 10) { throw }
        Get-Process | Where-Object { $_.Path -eq $Installed } | ForEach-Object { try { $_.Kill(); [void]$_.WaitForExit() } catch {} }
        Start-Sleep -Seconds 1
    }
}
# Started again when it was running before (or was closed by the failed update just now).
if ($running.Count -or -not (Get-Process | Where-Object { $_.Path -eq $Installed })) { Start-Process -FilePath $Installed }
"Updated $Installed (previous copy: $Installed.bak)"
