param([switch]$Tests)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$sdk = (dotnet --list-sdks | Select-Object -Last 1)
if ($sdk -notmatch '^(\S+) \[(.+)\]$') { throw 'Install the .NET SDK 8 or later.' }
$compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
$ref = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
if (!(Test-Path -LiteralPath "$ref\PresentationFramework.dll")) { throw 'Install .NET Framework 4.8 targeting pack.' }
$references = @('mscorlib', 'System', 'System.Core', 'System.Xaml', 'System.Xml', 'System.Runtime.Serialization',
                'System.Security', 'System.Windows.Forms', 'System.Drawing',
                'System.IO.Compression', 'System.IO.Compression.FileSystem', 'System.Net.Http', 'WindowsBase', 'PresentationCore', 'PresentationFramework')
$common = @('/noconfig','/nostdlib+','/nologo','/langversion:latest','/optimize+','/platform:x64','/utf8output',
            '/codepage:65001','/deterministic+', '/warnaserror+', '/win32manifest:app.manifest','/win32icon:icons\Mio.ico',
            '/resource:Shell.xaml,Shell.xaml','/resource:icons\LICENSE.txt,LICENSE.txt','/resource:catalog\v1.json,v1.json')
$common += $references | ForEach-Object { "/reference:$ref\$_.dll" }
$common += Get-ChildItem -Path 'icons\*.png' | Sort-Object Name | ForEach-Object { "/resource:icons\$($_.Name),$($_.Name)" }
$common += @('Catalog.cs','Feed.cs','FeedCache.cs','Detection.cs','Downloads.cs','Installer.cs','Library.cs','Updates.cs','Launcher.cs')
[void][IO.Directory]::CreateDirectory("$PSScriptRoot\dist")
& dotnet $compiler @common /target:winexe /out:dist\MioModLauncher.exe
if ($LASTEXITCODE -ne 0) { throw 'Launcher compilation failed.' }
$hash = (Get-FileHash -LiteralPath 'dist\MioModLauncher.exe' -Algorithm SHA256).Hash
Set-Content -LiteralPath 'dist\SHA256SUMS.txt' -Value "$hash  MioModLauncher.exe" -Encoding ascii
Write-Output "MioModLauncher.exe  $hash"
if ($Tests) {
    [void][IO.Directory]::CreateDirectory("$PSScriptRoot\build")
    & dotnet $compiler @common /target:exe /main:MioLauncher.Checks /out:build\Checks.exe tests\Checks.cs tests\FeedChecks.cs tests\UpdateChecks.cs
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
}
