#requires -Version 7.0
# 构建时刷新公共模板，图像仅进入本机缓存，不随源码提交。
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$source = 'https://api-takumi-static.mihoyo.com/common/blackboard/ys_obc/v1/home/content/list?app_sn=ys_obc&channel_id=25&page=1&page_size=200'
$data = Invoke-RestMethod -Uri $source -TimeoutSec 30
$rows = ($data.data.list | Where-Object id -eq 25).list
$assets = Get-Content "$root/BetterGenshinImpact/GameTask/AutoFight/Assets/combat_avatar.json" -Raw | ConvertFrom-Json
$cache = (New-Item -ItemType Directory "$root/.local/character-catalog" -Force).FullName
$travelers = @{ '10000005'=505499; '10000007'=505504 }
$stars = @{ '四星'=4; '五星'=5 }
$items = foreach ($avatar in $assets) {
    if ($avatar.id -in '99999999','20000000') { continue }
    $id = [string]$avatar.id
    if ($id -notmatch '^100[0-9]{5}$') { throw "角色 ID 不支持 $id" }
    $matchesByName = if ($travelers.ContainsKey($id)) {
        $rows | Where-Object content_id -eq $travelers[$id]
    } else { $rows | Where-Object title -ceq $avatar.name }
    if (@($matchesByName).Count -ne 1) { throw "请人工核对 $id $($avatar.name)" }
    $item = $matchesByName
    if ($item.icon -cnotmatch '^https://(act-upload|uploadstatic)\.mihoyo\.com/[a-zA-Z0-9/_.-]+\.(png|jpg)$') { throw "检查图源 $id" }
    $tags = @{}
    foreach ($pair in (($item.ext | ConvertFrom-Json).c_25.filter.text | ConvertFrom-Json)) {
        $k,$v = $pair.Split('/',2)
        $tags[$k]=$v
    }
    if ($travelers.ContainsKey($id)) { $tags.Remove('元素') }
    $star = if ($tags['星级']) { $stars[$tags['星级']] }
    [ordered]@{ id=$id; name=$avatar.name; nameEn=$avatar.nameEn; element=$tags['元素']; stars=$star
        category=$tags['武器']; region=$tags['地区']; entry=$item.content_id; portrait=$item.icon }
}
if ($items.Count -lt 120 -or ($items.id | Sort-Object -Unique).Count -ne $items.Count) { throw '图鉴数据不完整' }
$items | ForEach-Object -ThrottleLimit 4 -Parallel {
    $ErrorActionPreference = 'Stop'
    $path = Join-Path $using:cache ($_.id + '.img')
    Invoke-WebRequest -Uri $_.portrait -OutFile $path -MaximumRedirection 0 -TimeoutSec 20 -MaximumRetryCount 1 -RetryIntervalSec 1
}
$lines = foreach ($entry in $items) {
    $path = Join-Path $cache ($entry.id + '.img')
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -gt 1048576 -or $bytes.Length -lt 500 -or
        !(($bytes[0] -eq 137 -and $bytes[1] -eq 80) -or ($bytes[0] -eq 255 -and $bytes[1] -eq 216))) { throw "无效头像 $($entry.name)" }
    $entry.sha256 = (Get-FileHash $path).Hash
    '  ' + ($entry | ConvertTo-Json -Compress)
}
Set-Content -LiteralPath "$root/BetterGenshinImpact/Service/Agent/CharacterCatalog.json" -Value ("[`n" + ($lines -join ",`n") + "`n]") -Encoding utf8
"已生成 $($items.Count) 份公共模板，头像缓存位于 $cache"
