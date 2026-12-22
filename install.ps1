<#
Builds AudioSpy and installs it for the current user, with a Start menu shortcut. No admin rights needed.
Needs the .NET 10 SDK to build. The installed app needs nothing else.
Remove it with:  .\install.ps1 -Uninstall   (recordings, voices and scripts are kept)
#>
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:LOCALAPPDATA 'Programs\AudioSpy'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'AudioSpy.lnk'

if (Get-Process AudioSpy -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$target\*" }) { throw 'AudioSpy is open. Close it first.' }
if ($Uninstall) {
    Remove-Item $shortcut -ErrorAction SilentlyContinue
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    "AudioSpy was removed. Recordings are still in $env:LOCALAPPDATA\AudioSpy."
    return
}

# Build beside the target and swap, so a failed build never breaks a working install.
$new = "$target.new"
if (Test-Path $new) { Remove-Item $new -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'src\AudioSpy.App\AudioSpy.App.csproj') -c Release --self-contained -o $new -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
if (Test-Path $target) { Remove-Item $target -Recurse -Force }
Move-Item $new $target

$link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
$link.TargetPath = Join-Path $target 'AudioSpy.exe'
$link.WorkingDirectory = $target
$link.Description = 'Record meetings and get a script with names'
$link.Save()
"Installed. Open AudioSpy from the Start menu."
