# One-off reel: red-team theatrical hull shots, upgrade-tree order.
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$repo = "c:\Users\jason\Documents\repo\Titan-Orbit"
$shipsRoot = Join-Path $repo "Titan Orbit\Assets\Prefabs\Ships"
$outDir = Join-Path $repo "Videos"
$outMp4 = Join-Path $outDir "RedTeam-ShipUpgradeTree.mp4"
$frameDir = Join-Path $env:TEMP "titan-red-ship-reel"
$ffmpeg = "C:\Program Files\SteelSeries\GG\apps\moments\ffmpeg.exe"

$families = @(
    "AstroEagle", "CosmicShark", "ForceBadger", "GalaxyRaptor", "HyperFalcon", "LightFox",
    "MeteorMantis", "NightAye", "ProtonLegacy", "SpaceExcalibur", "StarForce", "StriderOx"
)

function Format-FamilyName([string]$name) {
    return (($name -creplace '([a-z0-9])([A-Z])', '$1 $2')).ToUpperInvariant()
}

function Get-TreeEntries([string]$assetPath) {
    $lines = [System.IO.File]::ReadAllLines($assetPath)
    $entries = New-Object System.Collections.Generic.List[object]
    $inTree = $false
    $cur = $null
    $inTeamTheatrical = $false
    $awaitRedGuid = $false

    foreach ($line in $lines) {
        if (-not $inTree) {
            if ($line -eq "  upgradeTree:") { $inTree = $true }
            continue
        }
        if ($line -match "^  [A-Za-z]") { break }

        if ($line -match "^  - chassisId:\s*(.+)$") {
            if ($null -ne $cur) { $entries.Add($cur) }
            $cur = [pscustomobject]@{
                Chassis = $Matches[1].Trim()
                Name = ""
                Level = 0
                TheatricalGuid = ""
                RedGuid = ""
            }
            $inTeamTheatrical = $false
            $awaitRedGuid = $false
            continue
        }
        if ($null -eq $cur) { continue }

        if ($line -match "^\s+upgradeTreeShipName:\s*(.*)$") {
            $cur.Name = $Matches[1].Trim()
            continue
        }
        if ($line -match "theatricalMenuPreviewSprite:.*guid:\s*([a-f0-9]+)") {
            $cur.TheatricalGuid = $Matches[1]
            continue
        }
        if ($line -match "^\s+teamTheatricalMenuPreviewSprites:") {
            $inTeamTheatrical = $true
            continue
        }
        if ($line -match "^\s+minHomePlanetLevel:\s*(\d+)") {
            $cur.Level = [int]$Matches[1]
            $inTeamTheatrical = $false
            $awaitRedGuid = $false
            continue
        }
        if ($inTeamTheatrical -and $line -match "variantName:\s*Red\s*$") {
            $awaitRedGuid = $true
            continue
        }
        if ($awaitRedGuid -and $line -match "guid:\s*([a-f0-9]+)") {
            $cur.RedGuid = $Matches[1]
            $awaitRedGuid = $false
        }
    }
    if ($null -ne $cur) { $entries.Add($cur) }
    return $entries
}

Write-Host "Indexing red preview sprites..."
$guidToPath = @{}
Get-ChildItem -Path $shipsRoot -Recurse -Filter *.png.meta | Where-Object { $_.Directory.Name -eq "Red" } | ForEach-Object {
    $head = Get-Content -LiteralPath $_.FullName -TotalCount 6
    foreach ($l in $head) {
        if ($l -match "^guid:\s*([a-f0-9]+)") {
            $guidToPath[$Matches[1]] = $_.FullName.Substring(0, $_.FullName.Length - 5)
            break
        }
    }
}
Write-Host ("Red sprites indexed: {0}" -f $guidToPath.Count)

$playlist = New-Object System.Collections.Generic.List[object]
$missing = New-Object System.Collections.Generic.List[string]
foreach ($fam in $families) {
    $asset = Join-Path $shipsRoot "$fam\${fam}ShipFamily.asset"
    $entries = @(Get-TreeEntries $asset)
    $levels = ($entries | ForEach-Object { $_.Level }) -join ","
    Write-Host ("{0}: {1} hulls  levels={2}" -f $fam, $entries.Count, $levels)
    foreach ($e in $entries) {
        $guid = $e.RedGuid
        if ([string]::IsNullOrEmpty($guid)) { $guid = $e.TheatricalGuid }
        $png = $null
        if (-not [string]::IsNullOrEmpty($guid)) { $png = $guidToPath[$guid] }
        if ([string]::IsNullOrEmpty($png) -or -not (Test-Path -LiteralPath $png)) {
            $missing.Add("$fam $($e.Chassis) guid=$guid")
            continue
        }
        $display = $e.Name
        if ([string]::IsNullOrWhiteSpace($display)) { $display = $e.Chassis }
        $playlist.Add([pscustomobject]@{
            Family = $fam
            FamilyLabel = (Format-FamilyName $fam)
            Name = $display
            Level = $e.Level
            Chassis = $e.Chassis
            Png = $png
        })
    }
}

if ($missing.Count -gt 0) {
    Write-Host "MISSING SPRITES:"
    $missing | ForEach-Object { Write-Host "  $_" }
}
if ($playlist.Count -eq 0) { throw "No red-team hull shots resolved." }
Write-Host ("Playlist: {0} hulls" -f $playlist.Count)

if (Test-Path $frameDir) { Remove-Item -LiteralPath $frameDir -Recurse -Force }
New-Item -ItemType Directory -Path $frameDir | Out-Null
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$width = 1920
$height = 1080
$ice = [System.Drawing.Color]::FromArgb(255, 158, 199, 242)
$ink = [System.Drawing.Color]::FromArgb(255, 232, 238, 248)
$dim = [System.Drawing.Color]::FromArgb(255, 140, 156, 176)
$fontFamily = "Segoe UI"
$titleFont = New-Object System.Drawing.Font($fontFamily, 28, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$nameFont = New-Object System.Drawing.Font($fontFamily, 42, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$subFont = New-Object System.Drawing.Font($fontFamily, 28, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$heroFont = New-Object System.Drawing.Font($fontFamily, 72, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$center = New-Object System.Drawing.StringFormat
$center.Alignment = [System.Drawing.StringAlignment]::Center
$center.LineAlignment = [System.Drawing.StringAlignment]::Center

function New-Canvas {
    $bmp = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Black)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    return @{ Bmp = $bmp; G = $g }
}

function Save-Frame($bag, [int]$index) {
    $path = Join-Path $frameDir ("f_{0:D4}.png" -f $index)
    $bag.Bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bag.G.Dispose()
    $bag.Bmp.Dispose()
}

$frame = 1
function Write-Title([string]$kicker, [string]$hero) {
    $bag = New-Canvas
    $g = $bag.G
    $pen = New-Object System.Drawing.Pen $ice, 2
    $g.DrawLine($pen, 760, 470, 1160, 470)
    $pen.Dispose()
    $g.DrawString($kicker, $subFont, (New-Object System.Drawing.SolidBrush $ice), (New-Object System.Drawing.RectangleF(0, 390, $width, 50)), $center)
    $g.DrawString($hero, $heroFont, (New-Object System.Drawing.SolidBrush $ink), (New-Object System.Drawing.RectangleF(80, 500, ($width - 160), 120)), $center)
    # Title cards hold twice as long as a hull (two frames at the same rate).
    Save-Frame $bag  $script:frame
    $script:frame++
    # Second copy so the card stays up.
    $bag2 = New-Canvas
    $g2 = $bag2.G
    $pen2 = New-Object System.Drawing.Pen $ice, 2
    $g2.DrawLine($pen2, 760, 470, 1160, 470)
    $pen2.Dispose()
    $g2.DrawString($kicker, $subFont, (New-Object System.Drawing.SolidBrush $ice), (New-Object System.Drawing.RectangleF(0, 390, $width, 50)), $center)
    $g2.DrawString($hero, $heroFont, (New-Object System.Drawing.SolidBrush $ink), (New-Object System.Drawing.RectangleF(80, 500, ($width - 160), 120)), $center)
    Save-Frame $bag2 $script:frame
    $script:frame++
}

Write-Title "TITAN ORBIT" "RED TEAM"

$lastFamily = ""
foreach ($item in $playlist) {
    if ($item.Family -ne $lastFamily) {
        Write-Title "RED TEAM" $item.FamilyLabel
        $lastFamily = $item.Family
        Write-Host ("Card {0}" -f $item.FamilyLabel)
    }

    $bag = New-Canvas
    $g = $bag.G
    $src = [System.Drawing.Image]::FromFile($item.Png)
    try {
        $maxW = 1500
        $maxH = 820
        $scale = [Math]::Min($maxW / $src.Width, $maxH / $src.Height)
        $dw = [int][Math]::Round($src.Width * $scale)
        $dh = [int][Math]::Round($src.Height * $scale)
        $dx = [int](($width - $dw) / 2)
        $dy = [int]((900 - $dh) / 2)
        $g.DrawImage($src, (New-Object System.Drawing.Rectangle($dx, $dy, $dw, $dh)))
    }
    finally {
        $src.Dispose()
    }

    $g.DrawString($item.FamilyLabel, $titleFont, (New-Object System.Drawing.SolidBrush $ice), (New-Object System.Drawing.RectangleF(0, 930, $width, 40)), $center)
    $caption = "{0}    ·    Lv {1}" -f $item.Name, $item.Level
    $g.DrawString($caption, $subFont, (New-Object System.Drawing.SolidBrush $ink), (New-Object System.Drawing.RectangleF(0, 980, $width, 44)), $center)
    Save-Frame $bag $frame
    $frame++
}

$frameCount = $frame - 1
Write-Host ("Frames written: {0}" -f $frameCount)

function Invoke-Encode([string]$encoder, [string[]]$extra) {
    $args = @(
        "-y", "-hide_banner", "-loglevel", "error",
        "-framerate", "5/3",
        "-start_number", "1",
        "-i", (Join-Path $frameDir "f_%04d.png"),
        "-vf", "fps=30,format=yuv420p"
    ) + @("-c:v", $encoder) + $extra + @($outMp4)
    & $ffmpeg @args
    return $LASTEXITCODE
}

Write-Host "Encoding..."
$code = Invoke-Encode "h264_nvenc" @("-preset", "p5", "-rc", "vbr", "-cq", "19", "-b:v", "0")
if ($code -ne 0) {
    Write-Host "nvenc failed ($code), trying qsv..."
    $code = Invoke-Encode "h264_qsv" @("-global_quality", "20")
}
if ($code -ne 0) {
    Write-Host "qsv failed ($code), trying amf..."
    $code = Invoke-Encode "h264_amf" @("-quality", "quality", "-rc", "cqp", "-qp_i", "18", "-qp_p", "18")
}
if ($code -ne 0) { throw "ffmpeg encode failed: $code" }

Remove-Item -LiteralPath $frameDir -Recurse -Force
Write-Host ("Wrote {0}" -f $outMp4)
& $ffmpeg -hide_banner -i $outMp4 -f null - 2>&1 | Select-String -Pattern "Duration|Video:"
