param([Parameter(Mandatory=$true)][string]$Root)
$ErrorActionPreference='Stop'
$sim=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/DataFileWorkspace.Simulation.cs') -Raw
$contract=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/Verification/VerificationContracts.cs') -Raw
$pool=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/Verification/DevicePool.cs') -Raw
$files=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/LauncherForm.Files.cs') -Raw
$web=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/wwwroot/file-io.js') -Raw
[ordered]@{
  move_proxy_api=($contract -match 'MoveProxyAsync')
  healthy_rotation_preserves_headers=($sim -match 'EntryUseLimit.*refreshHeaders\s*:\s*false')
  cross_route_pool_reuse=($pool -notmatch 'bound\.ProxyAddress,request\.ProxyAddress')
  native_new_file_resets_100=($files -match 'ResetTaskDefaults\(\)')
  web_new_file_resets_100=($web -match 'resetTaskDefaults\(\)')
  running_status_worker_retry=($files -match '当前 Worker 自动重试')
} | ConvertTo-Json -Compress
