$ErrorActionPreference='Stop'
$test=Join-Path $pwd ([guid]::NewGuid().ToString('N'))
$shows="$test\Shows"
$season="$shows\Bookworm\Season 01"
$inbox="$test\Inbox"
New-Item -ItemType Directory -Path $season,$inbox | Out-Null
foreach ($n in 1,2,3) { Copy-Item movie.mkv "$season\S01E0$n.mkv" }
Copy-Item ref.srt "$season\S01E01.ar.srt"
Copy-Item ref.srt "$season\S01E02.en.srt"
# Use a synthetic API response. No network or real user credentials.
$report = Get-Content -Raw "$PSScriptRoot\..\Source\jellyfin-subtitle-report.ps1"
$i=$report.IndexOf('    Add-Type -AssemblyName System.Security')
$j=$report.IndexOf('        $libraries = Invoke-RestMethod')
$report=$report.Substring(0,$i)+'    $bytes = [byte[]](0); try {' + [Environment]::NewLine +$report.Substring($j)
function Invoke-RestMethod {
    param($Uri,$Headers,$MaximumRedirection,$TimeoutSec)
    if ($Uri -like '*/VirtualFolders') {
        return [pscustomobject]@{CollectionType='tvshows';Locations=@('/Shows');ItemId='11111111111111111111111111111111'}
    }
    if ($Uri -match 'includeItemTypes=Series'){return [pscustomobject]@{Items=@([pscustomobject]@{Name='Bookworm';Id='22222222222222222222222222222222'})}}
    if($Uri -notmatch 'parentId=22222222222222222222222222222222'){throw 'Requested all episodes'}
    $episodes=foreach($n in 1,2,3) {
        [pscustomobject]@{Path="/Shows/Bookworm/Season 01/S01E0$n.mkv";SeriesName='Bookworm';ParentIndexNumber=1;IndexNumber=$n;Name="Test $n";
            MediaStreams=@([pscustomobject]@{Type='Subtitle';Language='eng';IsExternal=($n -eq 1)})}
    }
    [pscustomobject]@{Items=$episodes}
}
$base=@{Inbox=$inbox;Shows=$shows;StateDirectory=$test;ServerShows='/Shows';Structured=$true;NoOpen=$true}
$index=& ([scriptblock]::Create($report)) @base -ListSeries | ConvertFrom-Json
if ($index.Catalog.Count -ne 1 -or $index.Catalog[0].Name -ne 'Bookworm'){throw 'Catalog failed'}
$json=& ([scriptblock]::Create($report)) -LibraryId $index.Catalog[0].Library -SeriesId $index.Catalog[0].Id -Inbox $inbox -Shows $shows -StateDirectory $test -ServerShows /Shows -Structured -NoOpen
$r=$json | ConvertFrom-Json
if($r.Rows.Count -ne 3 -or -not $r.Rows[0].External -or $r.Rows[0].Sidecars[0] -ne 'ar.srt' -or $r.Rows[0].HasUnindexedFile -or -not $r.Rows[1].HasUnindexedFile -or $r.MissingExternal -ne 1 -or $r.UnindexedSidecars -ne 1 -or $r.Rows[2].External){throw "Bad report $json"}
'Report checks passed'
