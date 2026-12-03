# Builds libdjvulibre.dll (DjVuLibre decoding library) with MSVC.
# Usage: powershell -ExecutionPolicy Bypass -File native\build-djvulibre.ps1 [-Arch x64|arm64]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64'
)

$ErrorActionPreference = 'Stop'

$src = Join-Path $PSScriptRoot 'djvulibre\libdjvu'
$out = Join-Path $PSScriptRoot "bin\$Arch"
$obj = Join-Path $PSScriptRoot "obj\$Arch"
New-Item -ItemType Directory -Force $out, $obj | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vcvars = if ($Arch -eq 'x64') { 'vcvars64.bat' } else { 'vcvarsamd64_arm64.bat' }
# -all also lists instances Visual Studio Installer marks as incomplete; they often still have a working compiler.
$vcvarsPath = & $vswhere -all -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath |
    ForEach-Object { Join-Path $_ "VC\Auxiliary\Build\$vcvars" } |
    Where-Object { Test-Path $_ } |
    Select-Object -Last 1
if (-not $vcvarsPath) { throw "MSVC (Visual Studio C++ build tools) not found: no $vcvars." }

$defines = 'HAVE_NAMESPACES', 'DJVUAPI_EXPORT', 'DDJVUAPI_EXPORT', 'MINILISPAPI_EXPORT',
    'WIN32', 'NDEBUG', '_WINDOWS', '_USRDLL', 'LIBDJVULIBRE_EXPORTS', '_CRT_SECURE_NO_WARNINGS'
$defineArgs = ($defines | ForEach-Object { "/D$_" }) -join ' '

# Static CRT (/MT) so the DLL has no Visual C++ redistributable dependency.
$cl = "cl /nologo /c /O2 /MT /EHsc /GS /Gy /W0 /MP /utf-8 $defineArgs /I`"$src`" /Fo`"$obj\\`" `"$src\*.cpp`""
$link = "link /nologo /DLL /OPT:REF /OPT:ICF /OUT:`"$out\libdjvulibre.dll`" /IMPLIB:`"$obj\libdjvulibre.lib`" `"$obj\*.obj`" user32.lib advapi32.lib"

cmd /c "`"$vcvarsPath`" >nul && $cl && $link"
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

Write-Host "Built $out\libdjvulibre.dll"
