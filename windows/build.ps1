# Builds qlip with the C# compiler that ships with Windows (.NET Framework 4.x). No SDK needed.
#   .\build.ps1                  build bin\qlip.exe (marked as a "dev" build)
#   .\build.ps1 -Version 1.2.0   stamp a version into the exe (a leading "v" is accepted, as in a git tag)
#   .\build.ps1 -Test            also build and run the tests (the end-to-end test takes over
#                                the keyboard focus and the clipboard for about a minute)
#   .\build.ps1 -Test -SkipE2E   run only the queue-logic tests (what the release workflow does)
param([switch]$Test, [switch]$SkipE2E, [string]$Version = '')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe not found: .NET Framework 4.x is required.' }

$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
$refs = '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll'

# The version shows in the exe's file properties and at the bottom of the tray menu.
$numeric = '0.0.0.0'
$display = 'dev'
if ($Version) {
    if ($Version -notmatch '^v?(\d+\.\d+\.\d+)(-[0-9A-Za-z.-]+)?$') { throw "Version '$Version' is not of the form 1.2.3 (or v1.2.3, 1.2.3-beta)." }
    $numeric = $Matches[1] + '.0'
    $display = $Version.TrimStart('v')
}
$versionFile = Join-Path $bin 'Version.g.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("qlip")]
[assembly: AssemblyProduct("qlip")]
[assembly: AssemblyDescription("Queue-based clipboard")]
[assembly: AssemblyVersion("$numeric")]
[assembly: AssemblyFileVersion("$numeric")]
[assembly: AssemblyInformationalVersion("$display")]
"@ | Set-Content -Path $versionFile -Encoding utf8

function Compile([string]$target, [string]$out, [string[]]$sources) {
    & $csc /nologo /warn:4 /optimize+ "/target:$target" "/out:$out" $refs $sources
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $out (if qlip is running, exit it first)" }
    Write-Host "built $out"
}

Compile 'winexe' (Join-Path $bin 'qlip.exe') (@((Get-ChildItem (Join-Path $root 'src\*.cs')).FullName) + $versionFile)
Write-Host "version $display"

if ($Test) {
    # 0649: the queue tests compile ClipQueue.cs alone, so fields only the clipboard code fills look unassigned.
    Compile 'exe' (Join-Path $bin 'queue-tests.exe') @('/nowarn:0649', (Join-Path $root 'tests\QueueTests.cs'), (Join-Path $root 'src\ClipQueue.cs'))
    & (Join-Path $bin 'queue-tests.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Queue tests failed.' }

    if (-not $SkipE2E) {
        Compile 'exe' (Join-Path $bin 'e2e.exe') @((Join-Path $root 'tests\E2E.cs'))
        & (Join-Path $bin 'e2e.exe') (Join-Path $bin 'qlip.exe')
        if ($LASTEXITCODE -ne 0) { throw 'End-to-end tests failed.' }
    }
}
