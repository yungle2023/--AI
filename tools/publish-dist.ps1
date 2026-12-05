[CmdletBinding()]
param([string] $ScriptRepoIndex)

$ErrorActionPreference = 'Stop'
if ($ScriptRepoIndex) { $ScriptRepoIndex = (Resolve-Path -LiteralPath $ScriptRepoIndex).Path }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$previousPackages = $env:NUGET_PACKAGES
Push-Location $root
try {
    $env:NUGET_PACKAGES = Join-Path $root '.local/nuget'
    $distRoot = Join-Path $root '.local/dist/BetterGI.Modular'
    if (Test-Path -LiteralPath $distRoot) {
        Remove-Item -LiteralPath $distRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $distRoot -Force | Out-Null

    dotnet publish 'BetterGenshinImpact/BetterGenshinImpact.csproj' -c Release -p:PublishProfile=FolderProfile
    if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }

    $mainPublishDir = Join-Path $root 'BetterGenshinImpact/bin/x64/Release/net8.0-windows10.0.22621.0/publish/win-x64'
    Copy-Item -Path (Join-Path $mainPublishDir '*') -Destination $distRoot -Recurse -Force
    & (Join-Path $PSScriptRoot 'Copy-ScriptRepoFrontend.ps1') -DestinationRoot $distRoot -ScriptRepoIndex $ScriptRepoIndex

    $automationDistDir = Join-Path $distRoot 'Automation'
    dotnet publish 'BetterGI.McpBridge/BetterGI.McpBridge.csproj' -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=embedded -p:DebugSymbols=false -o $automationDistDir
    if ($LASTEXITCODE -ne 0) { throw '随包桥接发布失败' }

    Get-ChildItem -Path $distRoot -Recurse -Include '*.lib', '*.pdb', '*ffmpeg*.dll' -File -ErrorAction SilentlyContinue | Remove-Item -Force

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
    Pop-Location
}
