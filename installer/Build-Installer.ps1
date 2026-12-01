param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.1.3',
    [string]$CompilerPath
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Run this build script in Windows PowerShell (powershell.exe).'
}

if (!$CompilerPath) {
    $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($compiler) {
        $CompilerPath = $compiler.Source
    } else {
        $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    }
}
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'Install Inno Setup 6 or provide the path to ISCC.exe with -CompilerPath.'
}

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'Run-ScreenLens.ps1') -SelfTest
$logoType = [ScreenLens.Program].Assembly.GetType('ScreenLens.LensIcon')
$renderLogo = $logoType.GetMethod('RenderLogo', [Reflection.BindingFlags]'NonPublic,Static')
$assets = Join-Path ([IO.Path]::GetTempPath()) ('WindowsSTS-installer-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($assets)
$iconPath = Join-Path $assets 'WindowsSTS.ico'
$wizardLogo = Join-Path $assets 'WizardLogo.bmp'

try {
    $frames = foreach ($size in 16, 32, 48, 64, 256) {
        $image = $renderLogo.Invoke($null, @($size))
        $stream = New-Object IO.MemoryStream
        try {
            $image.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
            if ($size -eq 256) {
                # Inno Setup 6.4's wizard loads this image as a Windows bitmap.
                $bitmap = New-Object Drawing.Bitmap $size,$size,([Drawing.Imaging.PixelFormat]::Format24bppRgb)
                try {
                    $graphics = [Drawing.Graphics]::FromImage($bitmap)
                    try {
                        $graphics.Clear([Drawing.Color]::White)
                        $graphics.DrawImageUnscaled($image, 0, 0)
                    } finally { $graphics.Dispose() }
                    $bitmap.Save($wizardLogo, [Drawing.Imaging.ImageFormat]::Bmp)
                } finally { $bitmap.Dispose() }
            }
            [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
        } finally {
            $stream.Dispose()
            $image.Dispose()
        }
    }

    $writer = New-Object IO.BinaryWriter([IO.File]::Create($iconPath))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$frames.Count)
        $offset = 6 + 16 * $frames.Count
        foreach ($frame in $frames) {
            $dimension = [byte]($frame.Size % 256)
            $writer.Write($dimension)
            $writer.Write($dimension)
            $writer.Write([byte]0)
            $writer.Write([byte]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([uint32]$frame.Bytes.Length)
            $writer.Write([uint32]$offset)
            $offset += $frame.Bytes.Length
        }
        foreach ($frame in $frames) {
            $writer.Write([byte[]]$frame.Bytes)
        }
    } finally { $writer.Dispose() }

    & $CompilerPath "/DAppVersion=$Version" "/DLogoIcon=$iconPath" "/DWizardLogo=$wizardLogo" (Join-Path $PSScriptRoot 'WindowsSTS.iss')
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup failed with exit code $LASTEXITCODE."
    }
    Get-Item -LiteralPath (Join-Path $root "dist\WindowsSTS-Setup-$Version.exe")
} finally {
    Remove-Item -LiteralPath $iconPath,$wizardLogo -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $assets -ErrorAction SilentlyContinue
}
