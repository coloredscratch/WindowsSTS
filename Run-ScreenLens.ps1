param([switch]$SelfTest, [switch]$Tray)

$ErrorActionPreference = 'Stop'
trap {
    if ($Tray) {
        $failure = $_.Exception.Message
        Add-Type -AssemblyName System.Windows.Forms
        [void][Windows.Forms.MessageBox]::Show($failure, 'Screen Lens startup',
            [Windows.Forms.MessageBoxButtons]::OK, [Windows.Forms.MessageBoxIcon]::Warning)
        exit 1
    }
    break
}
$sdkVersion = '1.0.3650.58'
$sdkCache = Join-Path $env:LOCALAPPDATA "ScreenLens\Sdk\$sdkVersion"
$packageAssemblies = Join-Path $sdkCache 'lib\net462'
$existingAssemblies = Join-Path ${env:ProgramFiles(x86)} 'Lenovo\Legion Arena'
$coreName = 'Microsoft.Web.WebView2.Core.dll'
$formsName = 'Microsoft.Web.WebView2.WinForms.dll'
$architecture = $env:PROCESSOR_ARCHITECTURE.ToLowerInvariant().Replace('amd64', 'x64')

$assemblies = $packageAssemblies
$nativeFolder = Join-Path $sdkCache "runtimes\win-$architecture\native"
if (!(Test-Path (Join-Path $assemblies $formsName)) -or
    !(Test-Path (Join-Path $assemblies $coreName)) -or
    !(Test-Path (Join-Path $nativeFolder 'WebView2Loader.dll'))) {
    $existingNative = Join-Path $existingAssemblies "runtimes\win-$architecture\native"
    if ((Test-Path (Join-Path $existingAssemblies $formsName)) -and
        (Test-Path (Join-Path $existingAssemblies $coreName)) -and
        (Test-Path (Join-Path $existingNative 'WebView2Loader.dll'))) {
        $assemblies = $existingAssemblies
        $nativeFolder = $existingNative
    } else {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $package = [IO.Path]::GetTempFileName()
        try {
            $url = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$sdkVersion/microsoft.web.webview2.$sdkVersion.nupkg"
            Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $package
            $archive = [IO.Compression.ZipFile]::OpenRead($package)
            try {
                $files = @(
                    @{ Entry = "lib/net462/$coreName"; Folder = $assemblies; Name = $coreName }
                    @{ Entry = "lib/net462/$formsName"; Folder = $assemblies; Name = $formsName }
                    @{ Entry = "runtimes/win-$architecture/native/WebView2Loader.dll"; Folder = $nativeFolder; Name = 'WebView2Loader.dll' }
                )
                foreach ($file in $files) {
                    $entry = $archive.GetEntry($file.Entry)
                    if (!$entry) { throw "Missing WebView2 SDK file $($file.Entry)" }
                    [void][IO.Directory]::CreateDirectory($file.Folder)
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $file.Folder $file.Name), $true)
                }
            } finally { $archive.Dispose() }
        } finally { Remove-Item -LiteralPath $package -ErrorAction SilentlyContinue }
    }
}

$core = Join-Path $assemblies $coreName
$forms = Join-Path $assemblies $formsName
$env:PATH = "$nativeFolder;$env:PATH"
[void][Reflection.Assembly]::LoadFrom($core)
[void][Reflection.Assembly]::LoadFrom($forms)
$sources = @((Join-Path $PSScriptRoot 'ScreenLens.cs'), (Join-Path $PSScriptRoot 'LensWindow.cs'))
Add-Type -Path $sources -ReferencedAssemblies @(
    'System.dll', 'System.Core.dll', 'System.Drawing.dll',
    'System.Windows.Forms.dll', $core, $forms
)

if ($SelfTest) {
    [ScreenLens.Program]::SelfTest()
    Write-Output ("WebView2 runtime " + [Microsoft.Web.WebView2.Core.CoreWebView2Environment]::GetAvailableBrowserVersionString())
} else {
    [ScreenLens.Program]::Run($PSCommandPath)
}
