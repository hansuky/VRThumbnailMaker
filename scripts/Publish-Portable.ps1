param(
    [ValidateSet('FrameworkDependent', 'SelfContained')]
    [string]$Mode = 'FrameworkDependent',
    [string]$Version = '0.1.0-preview.3'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$suffix = if ($Mode -eq 'SelfContained') { 'self-contained' } else { 'framework-dependent' }
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw 'Invalid candidate version.' }
$name = "VRThumbnailMaker-$Version-win-x64-$suffix"
$artifactRoot = Join-Path $root 'artifacts'
$target = Join-Path $artifactRoot $name
$archive = "$target.zip"
if ((Test-Path $target) -or (Test-Path $archive)) {
    throw "Output exists. Use a new version or move the existing candidate out of artifacts: $target"
}

$selfContained = if ($Mode -eq 'SelfContained') { 'true' } else { 'false' }
$project = Join-Path $root 'VRThumbnailMaker.App/VRThumbnailMaker.App.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained $selfContained -o $target "-p:Version=$Version" "-p:DebugType=None" "-p:DebugSymbols=false"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish exited with $LASTEXITCODE." }

Copy-Item (Join-Path $root 'docs/user-guide.md') $target
Copy-Item (Join-Path $root 'docs/third-party-notices.md') $target
$assetsFile = Join-Path (Split-Path $project -Parent) 'obj/project.assets.json'
$assets = Get-Content -LiteralPath $assetsFile -Raw | ConvertFrom-Json
foreach ($library in $assets.libraries.PSObject.Properties) {
    if ($library.Value.type -ne 'package') { continue }
    foreach ($packageFolder in $assets.packageFolders.PSObject.Properties.Name) {
        $packagePath = Join-Path $packageFolder $library.Value.path
        if (!(Test-Path -LiteralPath $packagePath)) { continue }
        $notices = Get-ChildItem -LiteralPath $packagePath -File | Where-Object Name -Match '^(licen[cs]e|third.?party.?notices|copying)(\.|$)'
        if ($notices) {
            $noticePath = Join-Path $target ('licenses/' + $library.Name.Replace('/', '-'))
            New-Item -ItemType Directory -Force $noticePath | Out-Null
            $notices | Copy-Item -Destination $noticePath
        }
        break
    }
}
Compress-Archive -LiteralPath $target -DestinationPath $archive
[pscustomobject]@{
    Path = (Get-Item -LiteralPath $archive).FullName
    Bytes = (Get-Item -LiteralPath $archive).Length
    SHA256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
}
