[CmdletBinding()]
param([string] $ScriptRepoIndex)

$ErrorActionPreference = 'Stop'
if ($ScriptRepoIndex) { $ScriptRepoIndex = (Resolve-Path -LiteralPath $ScriptRepoIndex).Path }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$previousPackages = $env:NUGET_PACKAGES
Push-Location $root
try {
    $env:NUGET_PACKAGES = Join-Path $root '.local/nuget'
    $project = 'BetterGenshinImpact/BetterGenshinImpact.csproj'
    $bridgeProject = 'BetterGI.McpBridge/BetterGI.McpBridge.csproj'
    $output = 'BetterGenshinImpact/bin/x64/Release/net8.0-windows10.0.22621.0'
    $automationOutput = "$output/Automation"
    $commit = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw '无法读取源码提交' }
    $changes = @(git status --porcelain --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw '无法读取工作区状态' }
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0) { throw '请安装 global.json 中固定的 .NET SDK' }
    dotnet build $project -c Release -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw 'BetterGI 编译失败' }
    & (Join-Path $PSScriptRoot 'Copy-ScriptRepoFrontend.ps1') -DestinationRoot $output -ScriptRepoIndex $ScriptRepoIndex
    dotnet publish $bridgeProject -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=embedded -p:DebugSymbols=false -o $automationOutput
    if ($LASTEXITCODE -ne 0) { throw 'BetterGI.McpBridge 发布失败' }
    $files = foreach ($rel in 'BetterGI.exe', 'BetterGI.dll', 'Automation/BetterGI.McpBridge.exe') {
        $file = "$output/$rel"
        @{ path = $file; sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash }
    }
    $manifest = [ordered]@{
        project = 'bettergi-modular'
        channel = 'modular'
        upstream = (Get-Content -Raw -Encoding utf8 workspace.json | ConvertFrom-Json).upstreamCommit
        commit = $commit
        dirty = $changes.Count -gt 0
        sdk = $sdk
        configuration = 'Release-x64'
        files = @($files)
    }
    New-Item .local -ItemType Directory -Force | Out-Null
    $manifest | ConvertTo-Json -Depth 4 | Set-Content .local/build-manifest.json -Encoding utf8
    Write-Output '构建清单位于 .local/build-manifest.json'
}
finally {
    $env:NUGET_PACKAGES = $previousPackages
    Pop-Location
}
