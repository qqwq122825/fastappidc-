param([Parameter(Mandatory=$true)][string]$Root)
$ErrorActionPreference='Stop'
$workspace=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/DataFileWorkspace.cs') -Raw
$simulation=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Engine/DataFileWorkspace.Simulation.cs') -Raw
$models=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Contracts/FileModels.cs') -Raw
$native=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/LauncherForm.Files.cs') -Raw
$web=Get-Content -LiteralPath (Join-Path $Root 'src/Node.Host/wwwroot/file-io.js') -Raw
[ordered]@{
 live_queue_100=($workspace -match 'LiveResults' -and $workspace -match 'LiveResultCapacity\s*=\s*100')
 page_live_contract=($models -match 'LiveCache' -and $models -match 'LiveCapacity')
 returned_before_commit_cached=($simulation -match 'LiveResults\.Enqueue\(result\)')
 native_refreshes_rows_finished=($native -match 'RowsFinished' -and $native -match '实时缓存')
 web_refreshes_rows_finished=($web -match 'rowsFinished' -and $web -match '实时缓存')
}|ConvertTo-Json -Compress
