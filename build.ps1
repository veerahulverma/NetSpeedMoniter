# Builds NetSpeed Monitor with the C# compiler that ships with Windows (.NET Framework 4.x).
# Output:
#   dist\NetSpeedMonitor-Setup.exe   <- installer, copy this to any Windows 10/11 PC
#   dist\NetSpeedMonitor.exe         <- portable app (no install)
$ErrorActionPreference = 'Stop'
$root  = $PSScriptRoot
$csc   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$build = Join-Path $root 'build'
$dist  = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $build, $dist | Out-Null

function Invoke-Csc([string[]]$cscArgs) {
    & $csc /nologo @cscArgs
    if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
}

Write-Host 'Generating icon...'
Invoke-Csc @('/target:exe', "/out:$build\MakeIcon.exe", '/r:System.Drawing.dll',
             "$root\tools\MakeIcon.cs", "$root\src\IconArt.cs")
& "$build\MakeIcon.exe" "$build\app.ico"
if ($LASTEXITCODE -ne 0) { throw 'MakeIcon failed' }

Write-Host 'Compiling NetSpeedMonitor.exe...'
$src = Get-ChildItem "$root\src\*.cs", "$root\src\ui\*.cs" | ForEach-Object { $_.FullName }
Invoke-Csc (@('/target:winexe', '/optimize+', '/platform:anycpu', "/out:$dist\NetSpeedMonitor.exe",
              "/win32icon:$build\app.ico", "/win32manifest:$root\src\app.manifest",
              "/resource:$root\src\ui\MainWindow.xaml,MainWindow.xaml", "/resource:$root\src\ui\Flyout.xaml,Flyout.xaml", "/resource:$root\src\ui\Styles.xaml,Styles.xaml", "/resource:$root\server\nsm-bond-server.py,nsm-bond-server.py",
              "/lib:$(Split-Path $csc)\WPF", '/r:WindowsFormsIntegration.dll',
              '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
              '/r:UIAutomationClient.dll', '/r:UIAutomationTypes.dll', '/r:WindowsBase.dll',
              '/r:PresentationCore.dll', '/r:PresentationFramework.dll', '/r:System.Xaml.dll', '/r:System.Web.Extensions.dll', '/r:System.Security.dll', '/nowarn:618') + $src)

Write-Host 'Compiling NetSpeedMonitor-Setup.exe...'
Invoke-Csc @('/target:winexe', '/optimize+', '/platform:anycpu', "/out:$dist\NetSpeedMonitor-Setup.exe",
             "/win32icon:$build\app.ico", "/win32manifest:$root\setup\setup.manifest",
             "/resource:$dist\NetSpeedMonitor.exe,NetSpeedMonitor.exe",
             '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
             "$root\setup\Setup.cs")

Get-ChildItem $dist | Format-Table Name, @{n='Size (KB)';e={[math]::Round($_.Length/1KB)}} -AutoSize
