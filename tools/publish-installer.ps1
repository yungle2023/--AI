[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DistRoot,
    [Parameter(Mandatory)][string] $MakeMicaPath
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$dist = Get-Item -LiteralPath $DistRoot
$makeMica = (Resolve-Path -LiteralPath $MakeMicaPath).Path
$sevenZip = Join-Path $root 'Build/MicaSetup.Tools/7-Zip/7z.exe'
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
Push-Location $dist.FullName
try {
    & $sevenZip a -t7z -mx=3 (Join-Path $stage 'publish.7z') '*'
    if ($LASTEXITCODE -ne 0) { throw '安装载荷压缩失败' }
}
finally { Pop-Location }

Copy-Item -LiteralPath (Join-Path $root 'Build/micasetup.json'), (Join-Path $root 'LICENSE') -Destination $stage
$icons = New-Item -ItemType Directory -Path (Join-Path $stage 'img')
Copy-Item -Path (Join-Path $root 'Build/micasetup/*') -Destination $icons.FullName
Push-Location $stage
try {
    & $makeMica micasetup.json
    if ($LASTEXITCODE -ne 0) { throw 'MicaSetup 打包失败' }
    Copy-Item -LiteralPath 'BetterGI.Modular_Setup.exe' -Destination $installer
}
finally { Pop-Location }

Get-FileHash -Algorithm SHA256 -LiteralPath $installer
