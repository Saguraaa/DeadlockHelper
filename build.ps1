[CmdletBinding()]
param([string]$Output, [string[]]$Sources = @())
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if (!$Output) { $Output = "dist/DeadlockHelper-win-x64" }
    $dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
    if (Test-Path -LiteralPath $dest) { throw "Choose an unused -Output path. Already exists at $dest" }
    $weights = Get-Content contracts/weights.json -Raw -Encoding UTF8 | ConvertFrom-Json
    $vision = Get-Content contracts/vision-runtime.json -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($k in @($weights.psobject.Properties) + @($vision.psobject.Properties)) {
        if ($k.Name.StartsWith('artifacts/templates/')) { continue }
        if (!(Test-Path -LiteralPath $k.Name) -or (Get-FileHash -LiteralPath $k.Name).Hash -ne $k.Value) {
            throw "Missing or changed file $($k.Name). See README for the matching model bundle."
        }
    }
    & ./tools/build-capture.ps1
    $flags = @('-c','Release','-r','win-x64','--self-contained','true','-m:1',
        '-p:Version=0.1.0','-p:IncludeSourceRevisionInInformationalVersion=false',
        '-p:DebugType=None','-p:DebugSymbols=false','-p:UseSharedCompilation=false')
    foreach ($src in $Sources) { $flags += @('--source',$src) }
    if ($Sources.Count) { $flags += '-p:NuGetAudit=false' }
    foreach ($project in 'src/DLAssistant.Desktop','tools/ReplayHud','tools/AssetReader') {
        $out = if ($project.StartsWith('src/')) { $dest } else { Join-Path $dest "$project/publish" }
        & dotnet publish $project @flags -o $out
        if ($LASTEXITCODE) { throw "Build failed for $project" }
    }
    $include = @('Setup.ps1','Setup.cmd','README.md','requirements.txt','tools/replay/positions.py','contracts/vision-runtime.json','contracts/weights.json')
    $include += $weights.psobject.Properties.Name
    $include += $vision.psobject.Properties.Name | Where-Object { $_ -like 'src/*' }
    foreach($folder in 'runtime/src','research/vision','notices'){
        $include += Get-ChildItem -LiteralPath $folder -File -Recurse | Where-Object { $_.Extension -in '.py','.txt','.md' } | ForEach-Object { $_.FullName.Substring($PSScriptRoot.Length+1) }
    }
    foreach ($name in $include) {
        $dst = Join-Path $dest $name
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -LiteralPath $name -Destination $dst
    }
    Write-Host "Release written to $dest"
} finally { Pop-Location }
