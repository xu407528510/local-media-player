param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$outputName = -join ([char[]](0x672C, 0x5730, 0x97F3, 0x4E50))
$exe = if ($OutputPath) { [IO.Path]::GetFullPath($OutputPath) } else { Join-Path (Split-Path -Parent $PSScriptRoot) ($outputName + '.exe') }
$icon = Join-Path $PSScriptRoot 'App.ico'
$xaml = Join-Path $PSScriptRoot 'MainWindow.xaml'
$refs = @(
    "/reference:$wpf\WindowsBase.dll"
    "/reference:$wpf\PresentationCore.dll"
    "/reference:$wpf\PresentationFramework.dll"
    "/reference:$wpf\UIAutomationTypes.dll"
    "/reference:$framework\System.Xaml.dll"
    "/reference:$framework\System.Runtime.Serialization.dll"
    "/reference:$framework\Microsoft.CSharp.dll"
    "/reference:$framework\System.Windows.Forms.dll"
)
$sources = @('MusicLibrary.cs', 'Mp3Lyrics.cs', 'PlayerWindow.cs', 'AudioSpectrum.cs', 'PlayerTheme.cs', 'TrackSearch.cs', 'PlaybackWindow.cs', 'PlayerBackground.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
& (Join-Path $framework 'csc.exe') /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    "/out:$exe" "/win32icon:$icon" "/resource:$icon,LocalMusic.App.ico" "/resource:$xaml,LocalMusic.MainWindow.xaml" `
    @refs @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
Get-Item -LiteralPath $exe
