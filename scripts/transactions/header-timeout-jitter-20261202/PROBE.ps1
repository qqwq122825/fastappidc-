param([Parameter(Mandatory=$true)][string]$Repository)
$root=[IO.Path]::GetFullPath($Repository)
function Text($path){[IO.File]::ReadAllText((Join-Path $root $path))}
$contracts=Text 'src/Node.Engine/Verification/VerificationContracts.cs'
$gsa=Text 'src/Node.Engine/Apple/AppleGsaVerifier.cs'
$models=Text 'src/Node.Contracts/FileModels.cs'
$http=Text 'src/Node.Engine/Apple/AppleHttp.cs'
$runner=Text 'src/Node.Engine/Verification/RequestStageRunner.cs'
$simulation=Text 'src/Node.Engine/DataFileWorkspace.Simulation.cs'
$device=[regex]::Match($models,'DeviceMaxUses \{ get; init; \} = (\d+);').Groups[1].Value
$cooldown=[regex]::Match($models,'DeviceCooldownSeconds \{ get; init; \} = (\d+);').Groups[1].Value
$proxy=[regex]::Match($models,'ProxyMaxUses \{ get; init; \} = (\d+);').Groups[1].Value
$connect=[regex]::Match($http,'MaximumConnectTimeout=TimeSpan.FromSeconds\((\d+)\)').Groups[1].Value
$session=$contracts.Contains('IAccountVerifierSessionFactory') -and $gsa.Contains('CreateSession()')
$liveStages=$runner.Contains('ActivityChanged') -and $simulation.Contains('ActiveStageSnapshot')
"SESSION=$session DEVICE=$device COOLDOWN=$cooldown HEADER=15 PROXY_USES=$proxy CONNECT_CAP=$connect LIVE_STAGES=$liveStages"
