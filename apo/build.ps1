# Builds MicPadApo.dll (x64, static CRT) and the APO test harness with MSVC.
# Usage: .\apo\build.ps1 [-Test]
#
# If the installed Windows SDK is incomplete (no "shared" headers), the official
# Microsoft.Windows.SDK.CPP NuGet packages are downloaded once into .tools\winsdk.
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'build\apo'
New-Item -ItemType Directory -Force $out | Out-Null
# Start from an empty folder: the linker updates an existing PDB in place and gives it a new
# signature, which lands in the DLL, so a rebuild over old outputs never matches a clean one.
Get-ChildItem $out -File | Remove-Item -Force -ErrorAction Stop

$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
$vs = & "$installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ build tools not found.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

function Get-LocalSdk {
    $sdk = Join-Path $root '.tools\winsdk'
    if (-not (Test-Path "$sdk\include\shared\winapifamily.h")) {
        Write-Host 'Installed Windows SDK is incomplete; fetching Microsoft.Windows.SDK.CPP from nuget.org...'
        $ver = '10.0.26100.9457'
        $tmp = Join-Path ([IO.Path]::GetTempPath()) "micpad-winsdk-$PID"
        New-Item -ItemType Directory -Force $tmp | Out-Null
        foreach ($p in 'microsoft.windows.sdk.cpp', 'microsoft.windows.sdk.cpp.x64') {
            $zip = "$tmp\$p.zip"
            Invoke-WebRequest -UseBasicParsing "https://api.nuget.org/v3-flatcontainer/$p/$ver/$p.$ver.nupkg" -OutFile $zip
            Expand-Archive $zip -DestinationPath "$tmp\$p" -Force
        }
        New-Item -ItemType Directory -Force "$sdk\include" | Out-Null
        foreach ($d in 'shared', 'um', 'ucrt') {
            Move-Item "$tmp\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0\$d" "$sdk\include\$d" -Force
        }
        Move-Item "$tmp\microsoft.windows.sdk.cpp.x64\c\um\x64" "$sdk\lib-um-x64" -Force
        Move-Item "$tmp\microsoft.windows.sdk.cpp.x64\c\ucrt\x64" "$sdk\lib-ucrt-x64" -Force
        Remove-Item -Recurse -Force $tmp
    }
    return $sdk
}

$sdkSetup = ''
$installedShared = "${env:ProgramFiles(x86)}\Windows Kits\10\Include\10.0.26100.0\shared\winapifamily.h"
$sdk = $null
if ($env:MICPAD_WINSDK) {
    # An already downloaded SDK folder with the .tools\winsdk layout (e.g. shared by a worktree).
    $sdk = $env:MICPAD_WINSDK
    foreach ($p in 'include\shared\winapifamily.h', 'include\um', 'include\ucrt', 'lib-um-x64', 'lib-ucrt-x64') {
        if (-not (Test-Path (Join-Path $sdk $p))) { throw "MICPAD_WINSDK=$sdk is missing $p" }
    }
} elseif (-not (Test-Path $installedShared)) {
    $sdk = Get-LocalSdk
}
if ($sdk) {
    # !VAR! (delayed expansion) so the values set by vcvars64.bat are extended.
    $sdkSetup = "set `"INCLUDE=$sdk\include\ucrt;$sdk\include\um;$sdk\include\shared;!INCLUDE!`" && " +
                "set `"LIB=$sdk\lib-ucrt-x64;$sdk\lib-um-x64;!LIB!`" && "
}

$src = $PSScriptRoot
# Same source, same DLL bytes: the app and the Setup compare the registered DLL with the app's
# by SHA-256, and a DLL that differed on every build looked like a new effect each time (the
# Setup restarted the audio service for nothing). /Brepro (compiler and linker) drops the
# timestamps; /Z7 instead of /Zi keeps the debug info in the .obj, because a /Zi object points
# at a compiler PDB with a random signature (and that PDB was shared by the three cl runs, which
# could fail with C1041). /PDBALTPATH keeps the build folder out of the DLL.
$common = '/nologo /std:c++17 /O2 /MT /EHsc /W4 /WX /sdl /permissive- /guard:cf /DUNICODE /D_UNICODE /Z7 /Brepro'

# /DEBUG:FULL makes the linker honour /PDB (without /DEBUG no PDB is written).
$dllCmd = "cl $common /LD `"$src\MicPadApo.cpp`" /Fo`"$out\\`" " +
          "/link /DEF:`"$src\MicPadApo.def`" /OUT:`"$out\MicPadApo.dll`" /DEBUG:FULL /PDB:`"$out\MicPadApo.pdb`" /Brepro /PDBALTPATH:MicPadApo.pdb " +
          "/IMPLIB:`"$out\MicPadApo.lib`" " +
          "/guard:cf /CETCOMPAT /DYNAMICBASE /NXCOMPAT /OPT:REF /OPT:ICF ole32.lib advapi32.lib"
$testCmd = "cl $common `"$src\test\ApoHarness.cpp`" /Fo`"$out\\`" " +
           "/link /OUT:`"$out\ApoHarness.exe`" ole32.lib"
$e2eCmd = "cl $common `"$src\test\E2EHost.cpp`" /Fo`"$out\\`" " +
          "/link /OUT:`"$out\E2EHost.exe`" ole32.lib"

$log = cmd /v:on /c "set `"PATH=%PATH%;$installer`" && `"$vcvars`" >nul && $sdkSetup$dllCmd && $testCmd && $e2eCmd" 2>&1
# MSVC speaks the system language: 'erro' / 'aviso' on a Portuguese Windows.
$log | Where-Object { $_ -match 'error|warning|erro|aviso|Creating library|Criando biblioteca' } | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw "MSVC build failed ($LASTEXITCODE)" }
Write-Host "Built $out\MicPadApo.dll"

if ($Test) {
    & "$out\ApoHarness.exe" "$out\MicPadApo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'APO tests failed' }
}
