[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DistRoot,
    [Parameter(Mandatory)][string] $KachinaBuilderPath,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')][string] $Repository
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$dist = Get-Item -LiteralPath $DistRoot
$builder = (Resolve-Path -LiteralPath $KachinaBuilderPath).Path
$installer = Join-Path $dist.Parent.FullName ($dist.Name + '_Setup.exe')
$stage = Join-Path ([IO.Path]::GetTempPath()) ('bettergi-modular-setup-' + [Guid]::NewGuid().ToString('N'))

$manifestPath = Join-Path $dist.FullName 'Automation/manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw '请使用 tools/publish-dist.ps1 生成分发包后再打包安装程序'
}
if (Test-Path -LiteralPath $installer) { throw "目标安装程序已存在：$installer" }

$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
$defaultUserFiles = git -C $root -c core.quotepath=false ls-tree -r --name-only $manifest.commit -- 'BetterGenshinImpact/User'
if ($LASTEXITCODE -ne 0) { throw '无法读取分发包对应的源码清单' }
$userRoot = Join-Path $dist.FullName 'User'
if (Test-Path -LiteralPath $userRoot) {
    foreach ($file in (Get-ChildItem -LiteralPath $userRoot -File -Force -Recurse)) {
        $relativePath = [IO.Path]::GetRelativePath($dist.FullName, $file.FullName).Replace('\', '/')
        if ("BetterGenshinImpact/$relativePath" -notin $defaultUserFiles) {
            throw "分发包包含额外的用户文件：$relativePath"
        }
    }
}

New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $metadataPath = Join-Path $stage 'metadata.json'
    $dataDir = Join-Path $stage 'data'
    $configPath = Join-Path $stage 'config.json'
    $version = (Get-Item -LiteralPath (Join-Path $dist.FullName $manifest.mainExecutable)).VersionInfo.ProductVersion.Split('+')[0]
    $config = Get-Content -Raw -LiteralPath (Join-Path $root 'Build/kachina.config.json') | ConvertFrom-Json
    $config.runtimes = @($config.runtimes | Where-Object { $_ -ne 'Microsoft.DotNet.DesktopRuntime.8' })
    $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $configPath -Encoding utf8

    & $builder gen -i $dist.FullName -m $metadataPath -o $dataDir -r $Repository -t $version -j 6
    if ($LASTEXITCODE -ne 0) { throw '生成安装载荷失败' }

    # The packer uses a fixed temporary executable name for its resource update.
    $packTemp = New-Item -ItemType Directory -Path (Join-Path $stage 'packer-temp')
    $stagedInstaller = Join-Path $stage 'BetterGI.Modular_Setup.exe'
    $previousTemp, $previousTmp = $env:TEMP, $env:TMP
    try {
        $env:TEMP = $packTemp.FullName
        $env:TMP = $packTemp.FullName
        & $builder pack -c $configPath -m $metadataPath -d $dataDir -o $stagedInstaller
        if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $stagedInstaller).Length -eq 0) {
            throw 'Kachina 安装程序打包失败'
        }
    }
    finally {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
    }

    Copy-Item -LiteralPath $stagedInstaller -Destination $installer
    Get-FileHash -Algorithm SHA256 -LiteralPath $installer
}
finally {
    if ($stage -and (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
