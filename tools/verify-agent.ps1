[CmdletBinding()]
param([string] $InstallRoot)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputDir = Join-Path $root 'BetterGenshinImpact/bin/x64/Release/net8.0-windows10.0.22621.0'
if ($InstallRoot) { $outputDir = (Resolve-Path -LiteralPath $InstallRoot).Path }
$bridgeExe = Join-Path $outputDir 'Automation/BetterGI.McpBridge.exe'

if (-not (Test-Path -LiteralPath $bridgeExe)) {
    throw "未找到随包桥接产物：$bridgeExe，请先运行 tools/build.ps1"
}

function Invoke-McpSession {
    param(
        [string]$BridgePath,
        [string]$InstallRoot,
        [string]$PipeName
    )

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $BridgePath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.EnvironmentVariables['BETTERGI_MODULAR_ROOT'] = $InstallRoot
    $psi.EnvironmentVariables['BETTERGI_MODULAR_PIPE'] = $PipeName

    $proc = [System.Diagnostics.Process]::Start($psi)
    $utf8Writer = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, [System.Text.UTF8Encoding]::new($false))
    $utf8Writer.AutoFlush = $true
    try {
        $initReq = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"verify-agent","version":"1.0.0"}}}'
        $utf8Writer.WriteLine($initReq)
        $initLine = $proc.StandardOutput.ReadLine()

        $utf8Writer.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
        $utf8Writer.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
        $toolsLine = $proc.StandardOutput.ReadLine()

        $utf8Writer.WriteLine('{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_instance","arguments":{}}}')
        $instanceLine = $proc.StandardOutput.ReadLine()

        $utf8Writer.WriteLine('{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_capabilities","arguments":{}}}')
        $capsLine = $proc.StandardOutput.ReadLine()

        $topics = @('index', 'capabilities', 'first-run', 'settings', 'handoff', 'accounts', 'daily',
            'routes', 'combat', 'resin', 'tcg', 'inventory', 'characters', 'scripts', 'troubleshooting', 'experience')
        $requestId = 4
        foreach ($topic in ($topics + @('../manifest'))) {
            $requestId++
            $request = @{ jsonrpc = '2.0'; id = $requestId; method = 'tools/call'
                params = @{ name = 'read_guide'; arguments = @{ topic = $topic } } }
            $utf8Writer.WriteLine(($request | ConvertTo-Json -Depth 5 -Compress))
            $answer = ($proc.StandardOutput.ReadLine() | ConvertFrom-Json).result.content[0].text
            if ($topic -eq '../manifest') {
                if ($answer -notlike 'unknown_topic*') { throw 'read_guide 未拒绝路径参数' }
            } elseif (!(Test-Path -LiteralPath (Join-Path $InstallRoot 'BetterGI.exe'))) {
                if ($answer -notlike 'guide_unavailable*') { throw '空目录不应返回其他安装的指南' }
            } else {
                $file = if ($topic -eq 'index') { 'SKILL.md' } else { "references/$topic.md" }
                $guide = Join-Path $InstallRoot "Automation/skills/bettergi-dispatch/$file"
                if (!$answer -or $answer -cne [IO.File]::ReadAllText($guide)) { throw "随包指南读取不一致 $topic" }
            }
        }

        $utf8Writer.Close()
        [void]$proc.WaitForExit(3000)

        $initObj = $initLine | ConvertFrom-Json
        if ($initObj.result.instructions -notmatch 'bettergi_modular' -or $initObj.result.instructions -notmatch 'read_guide') {
            throw 'MCP 握手缺少新版接入说明'
        }
        $toolsObj = $toolsLine | ConvertFrom-Json
        $instObj = (($instanceLine | ConvertFrom-Json).result.content[0].text) | ConvertFrom-Json
        $capsObj = (($capsLine | ConvertFrom-Json).result.content[0].text) | ConvertFrom-Json

        return [ordered]@{
            serverInfo = $initObj.result.serverInfo
            guideCount = $topics.Count
            tools = @($toolsObj.result.tools | ForEach-Object { $_.name })
            instance = $instObj
            capabilitiesState = $capsObj.state
        }
    }
    finally {
        if (-not $proc.HasExited) {
            $proc.Kill()
        }
        $proc.Dispose()
    }
}

$emptyDir = Join-Path ([System.IO.Path]::GetTempPath()) ("bgi-empty-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $emptyDir -Force | Out-Null
$unusedPipe = "BetterGI.Modular.v2.verify-" + [Guid]::NewGuid().ToString('N') + ".root"

try {
    $notInstalled = Invoke-McpSession -BridgePath $bridgeExe -InstallRoot $emptyDir -PipeName $unusedPipe
    if ($notInstalled.instance.state -ne 'not_installed') {
        throw "预期 not_installed，实际为 $($notInstalled.instance.state)"
    }

    $installedOffline = Invoke-McpSession -BridgePath $bridgeExe -InstallRoot $outputDir -PipeName $unusedPipe
    if ($installedOffline.instance.state -ne 'installed_not_running') {
        throw "预期 installed_not_running，实际为 $($installedOffline.instance.state)"
    }

    foreach ($requiredTool in 'get_instance', 'list_capabilities', 'get_setting', 'set_setting',
        'list_settings', 'get_settings', 'set_settings', 'list_setting_changes',
        'start_app', 'start_game', 'submit_run', 'get_run', 'stop_run',
        'list_plan_templates', 'get_plan', 'import_plan', 'save_plan', 'preflight_plan', 'submit_plan', 'list_runs',
        'verify_account', 'switch_account', 'submit_plan_batch', 'list_local_assets', 'create_script_group', 'inspect_task', 'read_guide',
        'get_character_catalog', 'get_character_archive', 'stage_character_import',
        'scan_inventory', 'ingest_inventory_snapshot', 'get_inventory_snapshot', 'get_goals', 'save_goals') {
        if ($installedOffline.tools -notcontains $requiredTool) {
            throw "随包桥接缺少预期 MCP 工具：$requiredTool"
        }
    }

    $appVersion = $installedOffline.instance.installedVersion
    if (!$appVersion -or $installedOffline.serverInfo.version -ne $appVersion) {
        throw "随包桥接版本 $($installedOffline.serverInfo.version) 与主程序版本 $appVersion 不一致"
    }
    $bridgeSizeKb = [Math]::Round((Get-Item -LiteralPath $bridgeExe).Length / 1KB, 1)
    $summary = [ordered]@{
        bridgePath = $bridgeExe
        bridgeSizeKb = $bridgeSizeKb
        serverName = $installedOffline.serverInfo.name
        serverVersion = $installedOffline.serverInfo.version
        registeredTools = $installedOffline.tools
        verifiedGuides = $installedOffline.guideCount
        notInstalledCheck = $notInstalled.instance.state
        installedNotRunningCheck = [ordered]@{
            state = $installedOffline.instance.state
            channel = $installedOffline.instance.channel
            installRoot = $installedOffline.instance.installRoot
            skillsDirectory = $installedOffline.instance.skillsDirectory
            pipeName = $installedOffline.instance.pipeName
        }
    }

    $summary | ConvertTo-Json -Depth 6
}
finally {
    if (Test-Path -LiteralPath $emptyDir) {
        Remove-Item -LiteralPath $emptyDir -Recurse -Force
    }
}
