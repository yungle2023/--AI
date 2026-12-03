[CmdletBinding()]
param([switch]$Check)

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$server = (Join-Path $root 'mcp/server.mjs').Replace('\', '/')
$quotedServer = ConvertTo-Json -InputObject $server -Compress
$setting = "mcp_servers.bettergi_modular={command='node',args=[$quotedServer]}"
if ($Check) {
    codex -C $root -c $setting mcp get bettergi_modular
} else {
    codex -C $root -c $setting
}
exit $LASTEXITCODE
