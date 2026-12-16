#Requires -Version 5.1
<#
.SYNOPSIS
    Turns Assets/app.png into the application icon.

.DESCRIPTION
    Windows executables need an .ico. This script converts the launcher artwork into
    Assets/app.ico and makes sure the project references it, so the built exe carries
    the logo as well as the window.

    Keep the Windows binary and installer in sync with the package PNG used on Linux.
    The running application also ships its separate, non-seasonal icon.

.EXAMPLE
    .\scripts\make-app-icon.ps1
#>
[CmdletBinding()]
param(
    [string]$Source = (Join-Path (Split-Path $PSScriptRoot -Parent) 'src\STlauncher.App\Assets\app.png')
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Source)) {
    throw "Logo not found at $Source. Save the image there first."
}

Add-Type -AssemblyName System.Drawing

$assets = Split-Path $Source -Parent
$target = Join-Path $assets 'app.ico'

$bitmap = [System.Drawing.Image]::FromFile($Source)

try {
    # Store actual PNG frames for tray, taskbar and Explorer. ICONDIR uses zero for 256.
    $sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
    $frames = foreach ($size in $sizes) {
        $square = [System.Drawing.Bitmap]::new($size, $size)
        $png = [System.IO.MemoryStream]::new()
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($square)
            try {
                $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half
                $graphics.DrawImage($bitmap, 0, 0, $size, $size)
            }
            finally {
                $graphics.Dispose()
            }
            $square.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
            [PSCustomObject]@{ Size = $size; Bytes = $png.ToArray() }
        }
        finally {
            $png.Dispose()
            $square.Dispose()
        }
    }

    $writer = [System.IO.BinaryWriter]::new([System.IO.File]::Create($target))
    try {
        $writer.Write([UInt16]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]$frames.Count)
        $offset = 6 + 16 * $frames.Count
        foreach ($frame in $frames) {
            $writer.Write([Byte]($frame.Size % 256))
            $writer.Write([Byte]($frame.Size % 256))
            $writer.Write([UInt16]0)
            $writer.Write([UInt16]1)
            $writer.Write([UInt16]32)
            $writer.Write([UInt32]$frame.Bytes.Length)
            $writer.Write([UInt32]$offset)
            $offset += $frame.Bytes.Length
        }
        foreach ($frame in $frames) {
            $writer.Write([byte[]]$frame.Bytes)
        }
    }
    finally {
        $writer.Dispose()
    }
}
finally {
    $bitmap.Dispose()
}

Write-Host "Icon written to $target"

$project = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\STlauncher.App\STlauncher.App.csproj'
$content = Get-Content -LiteralPath $project -Raw

if ($content -notmatch '<ApplicationIcon>') {
    $content = $content -replace '(<Nullable>enable</Nullable>)', "`$1`r`n    <ApplicationIcon>Assets\app.ico</ApplicationIcon>"
    Set-Content -LiteralPath $project -Value $content -Encoding UTF8
    Write-Host 'Added <ApplicationIcon> to the project.'
}
else {
    Write-Host '<ApplicationIcon> is already set.'
}
