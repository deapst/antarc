# Installs Antarc for the current user and adds a "Antarc" folder to the Start menu.
# Run it again after a rebuild to update. History and settings are not touched.
$ErrorActionPreference = 'Stop'
$from = Join-Path $PSScriptRoot 'app'
$to   = Join-Path $env:LOCALAPPDATA 'Programs\Antarc'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Antarc'

if (-not (Test-Path (Join-Path $from 'Antarc.exe'))) { throw "Antarc.exe was not found in $from" }
if ((Test-Path $to) -and (Get-ChildItem $to -Force) -and -not (Test-Path (Join-Path $to 'Antarc.dll'))) { throw "$to already holds something else, so nothing was changed." }
$same = (Test-Path (Join-Path $to 'Antarc.dll')) -and (Get-FileHash (Join-Path $to 'Antarc.dll')).Hash -eq (Get-FileHash (Join-Path $from 'Antarc.dll')).Hash
# The browser was called Sliver until the end of 2026. This replaces that copy; Antarc itself moves the data.
$old = Join-Path $env:LOCALAPPDATA 'Programs\Sliver'
if (Get-Process Sliver -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $old 'Sliver.exe') }) { throw 'Close Sliver first, then run this again.' }
$open = Get-Process Antarc -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $to 'Antarc.exe') }
if ($open -and -not $same) { throw 'Close Antarc first, then run this again.' }

New-Item -ItemType Directory -Force $to, $menu | Out-Null
if (-not $open) { Copy-Item (Join-Path $from '*') $to -Recurse -Force }

$shell = New-Object -ComObject WScript.Shell
function New-AntarcShortcut([string]$Name, [string]$Arguments, [string]$Description) {
    $link = $shell.CreateShortcut((Join-Path $menu "$Name.lnk"))
    $link.TargetPath = Join-Path $to 'Antarc.exe'
    $link.Arguments = $Arguments
    $link.WorkingDirectory = $to
    $link.Description = $Description
    $link.IconLocation = "$(Join-Path $to 'Antarc.exe'),-32512"
    $link.Save()
}
New-AntarcShortcut 'Antarc' '' 'Browse the web'
New-AntarcShortcut 'Antarc private window' '--private' 'Browse without keeping history or cookies'

# Lists Antarc with Windows as a browser. Making it the default is up to you, in Settings.
Start-Process (Join-Path $to 'Antarc.exe') '--register' -Wait

"Installed to $to"
Get-ChildItem $menu | ForEach-Object { "Start menu: $($_.FullName) -> $($shell.CreateShortcut($_.FullName).TargetPath) $($shell.CreateShortcut($_.FullName).Arguments)" }

# Lets you type "antarc" in PowerShell, Command Prompt or Win+R. The rest of your PATH is kept exactly as it is.
$key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
$path = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
if (($path -split ';' | ForEach-Object { $_.TrimEnd('\') }) -notcontains $to) {
    $joined = (@($path.TrimEnd(';'), $to) | Where-Object { $_ }) -join ';'
    $kind = if ($path) { $key.GetValueKind('Path') } else { 'ExpandString' }
    $key.SetValue('Path', $joined, $kind)
    # Setting and clearing any variable this way tells Windows to reload the environment for new windows.
    [Environment]::SetEnvironmentVariable('AntarcSetup', '1', 'User')
    [Environment]::SetEnvironmentVariable('AntarcSetup', $null, 'User')
    'Added to PATH: open a new PowerShell window and type antarc'
} else { 'Already on PATH' }

if (Test-Path (Join-Path $old 'Sliver.dll')) {
    $known = 'Sliver.exe', 'Sliver.dll', 'Sliver.deps.json', 'Sliver.runtimeconfig.json', 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll', 'WebView2Loader.dll', 'runtimes\win-x64\native\WebView2Loader.dll', 'ublock\uBOLite_*.edge.zip'
    $known | ForEach-Object { Join-Path $old $_ } | Where-Object { Test-Path $_ } | Remove-Item
    if (Get-ChildItem $old -Recurse -File) { "Left in place, because it isn't part of Sliver: $((Get-ChildItem $old -Recurse -File).FullName)" } else { Remove-Item $old -Recurse }
    $oldMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Sliver'
    'Sliver.lnk', 'Sliver private window.lnk' | ForEach-Object { Join-Path $oldMenu $_ } | Where-Object { Test-Path $_ } | Remove-Item
    if ((Test-Path $oldMenu) -and -not (Get-ChildItem $oldMenu -Force)) { Remove-Item $oldMenu }
    $path = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
    $kept = ($path -split ';' | Where-Object { $_.TrimEnd('\') -ne $old }) -join ';'
    if ($kept -ne $path) { $key.SetValue('Path', $kept, $key.GetValueKind('Path')) }
    'Removed the old Sliver program. Its data moves over when you open Antarc.'
}
$key.Close()
