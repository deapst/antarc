# Builds AntarcSetup.exe, one file that installs Antarc on any 64-bit Windows 10 or 11 PC. .NET is packed inside.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path $env:TEMP ('antarc-build-' + [guid]::NewGuid().ToString('N'))
$app  = Join-Path $work 'app'
$csc  = "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','Microsoft.CSharp.dll' | ForEach-Object { "/r:$_" }
$common = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', "/win32icon:$root\src\antarc.ico", "/win32manifest:$PSScriptRoot\setup.manifest") + $refs

try {
    New-Item -ItemType Directory $app | Out-Null
    dotnet publish "$root\src" -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $app --nologo -v q
    if ($LASTEXITCODE) { throw 'The browser did not build.' }
    Get-ChildItem $app | Where-Object { $_.Extension -in '.xml', '.pdb' -or $_.Name -like '*WebView2.WinForms*' } | Remove-Item

    # The licences of the parts that are passed on with Antarc.
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$env:USERPROFILE\.nuget\packages" }
    $licences = New-Item -ItemType Directory "$app\licenses"
    $web = ([xml](Get-Content "$root\src\Antarc.csproj")).SelectSingleNode('//PackageReference').Version
    $net = (Get-Content "$app\Antarc.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks[0].version
    Copy-Item "$packages\microsoft.web.webview2\$web\LICENSE.txt" "$licences\WebView2.txt"
    Copy-Item "$packages\microsoft.web.webview2\$web\NOTICE.txt" "$licences\WebView2 notices.txt"
    Copy-Item "$packages\microsoft.netcore.app.runtime.win-x64\$net\LICENSE.TXT" "$licences\DotNet.txt"
    Copy-Item "$packages\microsoft.netcore.app.runtime.win-x64\$net\THIRD-PARTY-NOTICES.TXT" "$licences\DotNet notices.txt"

    # uBlock Origin Lite is passed on unchanged, under the GPL. Its zip holds the licence too; this copy is easy to find.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ublock = Get-Item "$app\ublock\uBOLite_*.edge.zip"
    $zip = [IO.Compression.ZipFile]::OpenRead($ublock.FullName)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('LICENSE.txt'), "$licences\uBlock Origin Lite.txt") } finally { $zip.Dispose() }
    Set-Content "$licences\uBlock Origin Lite source.txt" "Antarc includes an unmodified copy of $($ublock.Name) by Raymond Hill, under the GNU General Public License v3.`r`nSource code: https://github.com/uBlockOrigin/uBOL-home and https://github.com/gorhill/uBlock" -Encoding utf8

    $version = ([xml](Get-Content "$root\src\Antarc.csproj")).SelectSingleNode('//Version').InnerText
    Set-Content "$work\Version.cs" "[assembly: System.Reflection.AssemblyVersion(`"$version.0`")]"

    & $csc @common "/out:$app\Uninstall.exe" "$work\Version.cs" "$PSScriptRoot\Setup.cs" "$root\src\DefaultBrowser.cs"
    if ($LASTEXITCODE) { throw 'The uninstaller did not build.' }

    [IO.Compression.ZipFile]::CreateFromDirectory($app, "$work\app.zip", 'Optimal', $false)
    & $csc @common "/res:$work\app.zip,app.zip" "/out:$root\AntarcSetup.exe" "$work\Version.cs" "$PSScriptRoot\Setup.cs" "$root\src\DefaultBrowser.cs"
    if ($LASTEXITCODE) { throw 'The installer did not build.' }
    $size = (Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum
    "AntarcSetup.exe $version`: $([math]::Round((Get-Item "$root\AntarcSetup.exe").Length / 1MB)) MB, installs $([math]::Round($size / 1MB)) MB, .NET $net"
} finally { if (Test-Path $work) { Remove-Item $work -Recurse -Force } }
