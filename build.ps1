$ErrorActionPreference = 'Stop'
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $fw 'WPF'
$out = Join-Path $PSScriptRoot 'AIUsageBar.exe'
$src = Join-Path $PSScriptRoot 'AIUsageBar.cs'
& (Join-Path $fw 'csc.exe') /nologo /optimize+ /target:winexe /out:$out /r:"$wpf\PresentationFramework.dll" /r:"$wpf\PresentationCore.dll" /r:"$wpf\WindowsBase.dll" /r:"$fw\System.Xaml.dll" /r:"$fw\System.Windows.Forms.dll" /r:"$fw\System.Drawing.dll" /r:"$fw\System.Web.Extensions.dll" $src
if($LASTEXITCODE -ne 0){throw 'Compilation failed'}
