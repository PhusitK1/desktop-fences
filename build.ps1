# Builds DesktopFences.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# The media widget uses Windows' media-session API, so the Windows SDK metadata (Windows.winmd) is
# referenced at compile time only; the finished exe does not need the SDK.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc  = Join-Path $fw 'csc.exe'
$winmd = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\*\Windows.winmd" -ErrorAction SilentlyContinue |
         Where-Object { $_.Directory.Name -match '^\d+(\.\d+)+$' } |   # versioned SDK folders only, not the Facade stub
         Sort-Object { [version]$_.Directory.Name } -Descending | Select-Object -First 1
if (-not $winmd) { throw "Windows SDK metadata (Windows.winmd) not found: install the Windows 10/11 SDK to build." }
$sources = Get-ChildItem "$here\*.cs" | ForEach-Object { $_.FullName }
& $csc /nologo /optimize+ /target:winexe /codepage:65001 `
    "/out:$here\DesktopFences.exe" `
    "/win32manifest:$here\app.manifest" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:System.Web.Extensions.dll /r:Microsoft.VisualBasic.dll /r:System.Security.dll `
    "/r:$($winmd.FullName)" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
"Built $here\DesktopFences.exe"
