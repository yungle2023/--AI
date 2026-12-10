[CmdletBinding()]
param(
    [string] $ScriptRepoIndex,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string] $OutputName = 'BetterGI.Modular'
)

$ErrorActionPreference = 'Stop'
if ($ScriptRepoIndex) { $ScriptRepoIndex = (Resolve-Path -LiteralPath $ScriptRepoIndex).Path }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$previousPackages = $env:NUGET_PACKAGES
Push-Location $root
try {
    $env:NUGET_PACKAGES = Join-Path $root '.local/nuget'
    $distParent = Join-Path $root '.local/dist'
    $distRoot = Join-Path $distParent $OutputName
    $buildRoot = Join-Path $root ('.local/publish-artifacts/' + [Guid]::NewGuid().ToString('N'))
    $mainPublishDir = Join-Path $buildRoot 'main'
    $automationDistDir = Join-Path $mainPublishDir 'Automation'

    dotnet publish 'BetterGenshinImpact/BetterGenshinImpact.csproj' -c Release -p:PublishProfile=FolderProfile `
        --self-contained true -p:ArtifactsPath=$buildRoot -o $mainPublishDir
    if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }
    & (Join-Path $PSScriptRoot 'Copy-ScriptRepoFrontend.ps1') -DestinationRoot $mainPublishDir -ScriptRepoIndex $ScriptRepoIndex

    dotnet publish 'BetterGI.McpBridge/BetterGI.McpBridge.csproj' -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded `
        -p:DebugSymbols=false -p:ArtifactsPath=$buildRoot -o $automationDistDir
    if ($LASTEXITCODE -ne 0) { throw '随包桥接发布失败' }

    Get-ChildItem -Path $mainPublishDir -Recurse -Include '*.lib', '*.pdb', '*ffmpeg*.dll' -File | Remove-Item -Force
    if (Test-Path -LiteralPath $distRoot) {
        $existing = Get-Item -LiteralPath $distRoot
        $resolvedParent = (Get-Item -LiteralPath $distParent).FullName
        if ($existing.Parent.FullName -ne $resolvedParent -or
            $existing.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw '分发目标不是预期的本地目录'
        }
        Remove-Item -LiteralPath $existing.FullName -Recurse -Force
    }
    New-Item -ItemType Directory -Path $distRoot -Force | Out-Null

    Copy-Item -Path (Join-Path $mainPublishDir '*') -Destination $distRoot -Recurse -Force
    $automationDistDir = Join-Path $distRoot 'Automation'

    $commit = (git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw '无法读取源码提交' }
    $dirty = @(git status --porcelain --untracked-files=all).Count -gt 0
    if ($LASTEXITCODE -ne 0) { throw '无法读取工作区状态' }

    $mainExePath = Join-Path $distRoot 'BetterGI.exe'
    $bridgeExePath = Join-Path $automationDistDir 'BetterGI.McpBridge.exe'
    $releaseManifest = [ordered]@{
        channel = 'modular'
        appName = 'BetterGI.Modular'
        mcpServerName = 'bettergi_modular'
        apiVersion = 1
        commit = $commit
        dirty = $dirty
        builtAt = (Get-Date).ToString('o')
        mainExecutable = 'BetterGI.exe'
        mainExecutableSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $mainExePath).Hash
        mcpBridge = 'Automation/BetterGI.McpBridge.exe'
        mcpBridgeSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $bridgeExePath).Hash
        dispatchSkill = 'Automation/skills/bettergi-dispatch/SKILL.md'
    }
    $releaseManifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $automationDistDir 'manifest.json') -Encoding utf8

    Write-Output "独立分发包已生成：$distRoot"
}
finally {
    $env:NUGET_PACKAGES = $previousPackages
    if ($buildRoot -and (Test-Path -LiteralPath $buildRoot)) {
        Remove-Item -LiteralPath $buildRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
