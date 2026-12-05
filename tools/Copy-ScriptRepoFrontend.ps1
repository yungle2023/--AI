[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $DestinationRoot,
    [string] $ScriptRepoIndex
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$relativeIndex = 'Assets/Web/ScriptRepo/index.html'
# This asset is assembled by the upstream release workflow, separately from NuGet.
$assetVersion = '0.67.0'
$indexHash = 'EE4B4DFC6C21B8F42BE91E7883FAC18DE21600C8ED3B89654AB20B86C5E488D5'
$archiveHash = '7BBE9F9A108B46CB9AE2E9164D3FBBFE7F8655A9AB9C377A203064A45A822079'
$cacheFolder = Join-Path $root ".local/build-assets/script-repo-$assetVersion"
$cachedIndex = Join-Path $cacheFolder 'index.html'

function Test-IndexHash([string] $IndexPath) {
    (Test-Path -LiteralPath $IndexPath -PathType Leaf) -and
        (Get-FileHash -LiteralPath $IndexPath -Algorithm SHA256).Hash -eq $indexHash
}

if ($ScriptRepoIndex -and !(Test-IndexHash $ScriptRepoIndex)) {
    throw "Use $relativeIndex from the official BetterGI $assetVersion distribution."
}

if (!(Test-IndexHash $cachedIndex)) {
    New-Item -ItemType Directory -Path $cacheFolder -Force | Out-Null
    $staging = Join-Path $cacheFolder ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $staging | Out-Null
    $archive = Join-Path $staging 'bettergi.7z'
    $stagedIndex = Join-Path $staging 'index.html'
    try {
        if ($ScriptRepoIndex) {
            Copy-Item -LiteralPath $ScriptRepoIndex -Destination $stagedIndex
        }
        else {
            Write-Host "Downloading BetterGI $assetVersion once to cache the script repository frontend."
            $url = "https://github.com/babalae/better-genshin-impact/releases/download/$assetVersion/BetterGI_v$assetVersion.7z"
            curl.exe --fail --silent --show-error --location --max-time 300 --output $archive $url
            if ($LASTEXITCODE -ne 0) {
                throw "Could not download the official BetterGI $assetVersion archive. Provide -ScriptRepoIndex to use an existing copy."
            }
            if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $archiveHash) {
                throw 'Official BetterGI archive SHA-256 mismatch.'
            }

            tar.exe -xf $archive -C $staging --strip-components 4 "BetterGI/$relativeIndex"
            if ($LASTEXITCODE -ne 0) {
                throw 'Could not extract the script repository frontend from the official archive.'
            }
        }
        if (!(Test-IndexHash $stagedIndex)) {
            throw 'Script repository frontend SHA-256 mismatch.'
        }
        Move-Item -LiteralPath $stagedIndex -Destination $cachedIndex -Force
    }
    finally {
        foreach ($file in @($archive, $stagedIndex)) {
            if (Test-Path -LiteralPath $file -PathType Leaf) {
                Remove-Item -LiteralPath $file -Force
            }
        }
        [System.IO.Directory]::Delete($staging)
    }
}

$destination = Join-Path $DestinationRoot $relativeIndex
if (!(Test-IndexHash $destination)) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $cachedIndex -Destination $destination -Force
}
