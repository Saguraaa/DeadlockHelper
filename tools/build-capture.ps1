# Build the x64 WinRT bridge using installed VS and Windows SDK tools only.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts\capture'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$source = Join-Path $root 'src\DLAssistant.Capture\Native\WindowCapture.cpp'
$target = Join-Path $out 'DLAssistant.Capture.Native.dll'
if ((Test-Path -LiteralPath $target) -and
    (Get-Item -LiteralPath $target).LastWriteTimeUtc -gt (Get-Item -LiteralPath $source).LastWriteTimeUtc -and
    (Get-Item -LiteralPath $target).LastWriteTimeUtc -gt (Get-Item -LiteralPath $PSCommandPath).LastWriteTimeUtc) {
    Write-Host "WinRT bridge up to date: $target"
    return
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -nologo -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ x64 build tools.' }
$version = (Get-Content -LiteralPath "$vs\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt" -Raw).Trim()
$vc = "$vs\VC\Tools\MSVC\$version"
$sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
$kit = Get-ChildItem "$sdk\Include" -Directory | Where-Object {
    $_.Name -like '10.0.*' -and [version]$_.Name -ge [version]'10.0.26100.0' -and
    (Test-Path -LiteralPath "$($_.FullName)\cppwinrt\winrt\Windows.Graphics.Capture.h")
} | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
if (!$kit) { throw 'Install the Windows SDK 10.0.26100.0 or newer with C++/WinRT.' }

$flags = @('/nologo', '/std:c++20', '/LD', '/O2', '/EHsc', '/MT', '/W4', '/WX', '/utf-8', '/guard:cf',
    '/DNOMINMAX', '/DWIN32_LEAN_AND_MEAN', "/I$vc\include")
foreach ($folder in ('cppwinrt', 'shared', 'ucrt', 'um', 'winrt')) {
    $flags += "/I$sdk\Include\$kit\$folder"
}
$link = @('/link', '/NOLOGO', '/INCREMENTAL:NO', '/GUARD:CF', "/LIBPATH:$vc\lib\x64",
    "/LIBPATH:$sdk\Lib\$kit\um\x64", "/LIBPATH:$sdk\Lib\$kit\ucrt\x64",
    'windowsapp.lib', 'user32.lib', 'ole32.lib', 'd3d11.lib')
$priorTemp, $priorTmp = $env:TEMP, $env:TMP
Push-Location -LiteralPath $out
try {
    $env:TEMP = $env:TMP = $out
    # C++/WinRT embeds source locations. Keep the builder's absolute path private.
    $relativeSource = Resolve-Path -LiteralPath $source -Relative
    & "$vc\bin\Hostx64\x64\cl.exe" @flags $relativeSource "/Fe:$target" @link
    if ($LASTEXITCODE) { throw 'WinRT bridge build failed.' }
} finally {
    Pop-Location
    $env:TEMP, $env:TMP = $priorTemp, $priorTmp
}
