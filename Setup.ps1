[CmdletBinding()]
param([string]$Vpk, [string]$Python, [switch]$UseExisting)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Push-Location -LiteralPath $root
try {
    if (!$Vpk) {
        $steam = (Get-ItemProperty -LiteralPath 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        $libraries = @()
        if ($steam) {
            $libraries += $steam
            $file = Join-Path $steam 'steamapps/libraryfolders.vdf'
            if (Test-Path -LiteralPath $file) {
                foreach ($line in (Get-Content -LiteralPath $file -Encoding UTF8)) {
                    if ($line -match '"path"\s+"([^"]+)"') { $libraries += $Matches[1].Replace('\\','\') }
                }
            }
        }
        foreach ($library in $libraries) {
            $index = Join-Path $library 'steamapps/common/Deadlock/game/citadel/pak01_dir.vpk'
            if (Test-Path -LiteralPath $index -PathType Leaf) { $Vpk=$index; break }
        }
        if (!$Vpk) { $Vpk = (Read-Host 'Path to Deadlock/game/citadel/pak01_dir.vpk').Trim('"') }
    }
    $Vpk = (Resolve-Path -LiteralPath $Vpk).Path
    $reader = Join-Path $root 'tools/AssetReader/publish/AssetReader.exe'
    if (!(Test-Path -LiteralPath $reader)) { throw 'Extract the Windows release ZIP or run the source build first.' }
    $inventory = Get-Content -LiteralPath 'contracts/vision-runtime.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $temp = Join-Path $root ('artifacts/tmp/setup-' + [guid]::NewGuid().ToString('N'))
    New-Item -Path $temp -ItemType Directory | Out-Null
    & $reader $Vpk "$temp/templates"
    if ($LASTEXITCODE) { throw 'Could not read hero templates from the local game.' }
    foreach ($entry in $inventory.psobject.Properties) {
        if (!$entry.Name.StartsWith('artifacts/templates/')) { continue }
        $asset = Join-Path "$temp/templates" (Split-Path -Leaf $entry.Name)
        if (!(Test-Path -LiteralPath $asset) -or (Get-FileHash -LiteralPath $asset).Hash -ne $entry.Value) {
            throw "This game build has different templates ($($entry.Name)). Check for a matching DeadlockHelper release."
        }
    }
    $templates = Join-Path $root 'artifacts/templates'
    if (Test-Path -LiteralPath $templates) {
        foreach ($entry in $inventory.psobject.Properties) {
            if ($entry.Name.StartsWith('artifacts/templates/')) {
                Copy-Item -LiteralPath (Join-Path "$temp/templates" (Split-Path -Leaf $entry.Name)) -Destination $templates
            }
        }
    } else {
        Copy-Item -LiteralPath "$temp/templates" -Destination $templates -Recurse
    }
    & $reader --items $Vpk "$temp/item-icons"
    if (!$LASTEXITCODE) {
        New-Item -ItemType Directory -Force -Path "$root/artifacts/item-icons" | Out-Null
        Get-ChildItem -LiteralPath "$temp/item-icons" -File | Copy-Item -Destination "$root/artifacts/item-icons"
    } else { Write-Warning 'Shop icons unavailable. Recommendations will use text.' }
    if ($UseExisting) {
        if (!$Python) { $Python = $env:DLASSISTANT_PYTHON }
        if (!$Python) { throw 'Supply -Python with the path to a configured python.exe.' }
        $Python = (Resolve-Path -LiteralPath $Python).Path
        $env:DLASSISTANT_PYTHON = $Python
    } else {
        if (!(Test-Path -LiteralPath '.venv/Scripts/python.exe')) {
            if ($Python) { & $Python -m venv .venv }
            elseif (Get-Command py.exe -ErrorAction SilentlyContinue) { & py.exe -3.11 -m venv .venv }
            else { & python.exe -m venv .venv }
            if ($LASTEXITCODE) { throw 'Install 64-bit Python 3.11 and retry.' }
        }
        $Python = (Resolve-Path -LiteralPath '.venv/Scripts/python.exe').Path
        & $Python -c "import sys; assert sys.version_info[:2]==(3,11) and sys.maxsize>2**32, 'Use Python 3.11 x64'"
        if ($LASTEXITCODE) { throw 'Check the Python version in .venv.' }
        & $Python -m pip install -r requirements.txt
        if ($LASTEXITCODE) { throw 'Could not install the Python requirements.' }
        if ($env:DLASSISTANT_PYTHON) { Write-Warning 'DLASSISTANT_PYTHON overrides .venv. Clear this variable before starting the app.' }
    }
    $env:PYTHONPATH = Join-Path $root 'runtime/src'
    $env:PYTHONUTF8 = '1'
    & $Python -B -c "from dlassistant_runtime.vision import PortraitReader; from dlassistant_runtime.st import STScorer,A2_ID; reader=PortraitReader(); scorer=STScorer(model_id=A2_ID); scorer.warm_up(); print('A2 ready on',scorer.device)"
    if ($LASTEXITCODE) { throw 'Check your NVIDIA driver and CUDA PyTorch environment.' }
    if ($UseExisting) { Write-Host 'Keep DLASSISTANT_PYTHON set to this interpreter when launching the app.' }
    Write-Host 'Ready. Start DLAssistant.Desktop.exe.'
} finally { Pop-Location }
