param([Parameter(Mandatory=$true)][string]$Root)
$ErrorActionPreference='Stop'
$preflight=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/DataFileWorkspace.Preflight.cs') -Raw
$simulation=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/DataFileWorkspace.Simulation.cs') -Raw
$native=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/LauncherForm.Results.cs') -Raw
$web=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/wwwroot/file-io.js') -Raw
[ordered]@{
 selection_has_no_shard_preload=($preflight -notmatch 'private static .*Preload\(' -and $preflight -notmatch 'ContinuePreloadAsync')
 ready_rows_remain_zero=($preflight -match 'TotalRows=0,RowsRead=0,PreflightBytes=0')
 persisted_ready_preload_hook_is_noop=($preflight -match 'private void StartPreload\(Job job\)[\s\S]*?_ = job;')
 native_says_read_starts_on_click=($native -match '未预载账号' -and $native -match '点击开始验证后由当前进程按 10 万行')
 web_says_read_starts_on_click=($web -match '账号行尚未读取' -and $web -match '按10万行有界分片读取')
 validation_queue_is_bounded_100k=($simulation -match 'QueueCapacity = Math\.Max\(100_000,options\.Concurrency \* 2\)' -and $simulation -match 'initialBatchReady')
}|ConvertTo-Json -Compress
