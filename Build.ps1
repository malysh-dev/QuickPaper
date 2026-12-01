param([string]$OutputPath = (Join-Path $PSScriptRoot 'QuickPaper.exe'))
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$references = @(
    'System.Drawing.dll'
    'System.Windows.Forms.dll'
    (Join-Path $wpf 'WindowsBase.dll')
    (Join-Path $wpf 'PresentationCore.dll')
    (Join-Path $wpf 'PresentationFramework.dll')
    (Join-Path $framework 'System.Xaml.dll')
) | ForEach-Object { "/reference:$_" }

$manifest = Join-Path $PSScriptRoot 'QuickPaper.manifest'
$sources = @('QuickPaper.cs', 'Carousel.cs', 'DesktopTransition.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
& $compiler /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ "/out:$OutputPath" "/win32manifest:$manifest" @references @sources
if ($LASTEXITCODE -ne 0) { throw "QuickPaper build failed ($LASTEXITCODE)." }

