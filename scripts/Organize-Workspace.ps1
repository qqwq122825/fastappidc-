param([switch]$Apply)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$artifacts=[IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
$state=Get-Content -LiteralPath (Join-Path $root 'WORKSPACE_STATE.json') -Raw | ConvertFrom-Json
$current=[IO.Path]::GetFullPath($state.web_review_contract.exe)
$keep=Split-Path $current -Parent
if((Split-Path $keep -Parent) -ne $artifacts){throw 'Current release must be one directory below artifacts'}
if((Get-FileHash -LiteralPath $current -Algorithm SHA256).Hash -ne $state.modified_exe_sha256){throw 'Current EXE hash does not match confirmed state'}
$records=[Collections.Generic.List[object]]::new();$protected=[Collections.Generic.List[object]]::new()
function Assert-Scoped([string]$Path){
 $absolute=[IO.Path]::GetFullPath($Path)
 if(!$absolute.StartsWith($artifacts+'\',[StringComparison]::OrdinalIgnoreCase)){throw "Outside artifacts: $absolute"}
 $item=Get-Item -LiteralPath $absolute -Force
 if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Link refused: $absolute"}
 if($item.PSIsContainer){foreach($child in Get-ChildItem -LiteralPath $absolute -Recurse -Force){if($child.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Linked child refused: $($child.FullName)"}}}
 return $absolute
}
function Running-In([string]$Path){
 if(!$script:processCacheAt -or ((Get-Date)-$script:processCacheAt).TotalSeconds -ge 1){$script:processCache=@(Get-CimInstance Win32_Process | Where-Object {$_.ExecutablePath});$script:processCacheAt=Get-Date}
 @($script:processCache | Where-Object {$_.ExecutablePath.Equals($Path,[StringComparison]::OrdinalIgnoreCase) -or $_.ExecutablePath.StartsWith($Path+'\',[StringComparison]::OrdinalIgnoreCase)})
}
function Remove-Generated([string]$Path,[string]$Reason){
 $absolute=Assert-Scoped $Path
 $running=@(Running-In $absolute)
 if($running.Count){$protected.Add([pscustomobject]@{path=$absolute;reason='Running program retained; never force stopped';processIds=@($running.ProcessId)});return}
 $item=Get-Item -LiteralPath $absolute -Force
 $files=if($item.PSIsContainer){@(Get-ChildItem -LiteralPath $absolute -Recurse -File -Force)}else{@($item)}
 $bytes=($files|Measure-Object Length -Sum).Sum
 $records.Add([pscustomobject]@{path=$absolute;bytes=[long]$bytes;files=$files.Count;reason=$Reason})
 if($Apply){Remove-Item -LiteralPath $absolute -Recurse -Force}
}
$releases=@(Get-ChildItem -LiteralPath $artifacts -Directory | Where-Object {$_.Name -match '-win-x64(?:-.*)?$'})
# References from retained user histories protect source paths in generated-looking folders.
$references=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$dataRoots=@($releases|ForEach-Object {Join-Path $_.FullName 'data'})+@(Join-Path $artifacts 'archive/preserved-runtime-data')
foreach($data in $dataRoots){if(Test-Path -LiteralPath $data){foreach($file in Get-ChildItem -LiteralPath $data -Recurse -File -Filter job.json){try{$saved=Get-Content -LiteralPath $file.FullName -Raw|ConvertFrom-Json;$source=$saved.sourcePath;if($source){$full=[IO.Path]::GetFullPath($source);if($full.StartsWith($artifacts+'\',[StringComparison]::OrdinalIgnoreCase)){$relative=$full.Substring($artifacts.Length+1);$null=$references.Add(($relative -split '[\\/]')[0])}}}catch{throw "Cannot safely inspect retained history: $($file.FullName)"}}}}
$prefix='^(account-resume-|account-skip-|control-delta-|delivery-io-review-|delivery-standalone-|device-cooldown-|device-pool-check-|export-check-|multicore-|package-smoke-|skip-option-1g-|success-db-profile-|ui-copy-|ui-trim-|web-review-probe-|web-protocol-contract$)'
$exact=@('__pycache__','api-fixture-data','api-portable-fixture-data','multicore-harness','evidence')
$targets=@(Get-ChildItem -LiteralPath $artifacts -Directory|Where-Object {$_.FullName -ne $keep -and $_.Name -notin @('archive','transaction','cli-home') -and ($_.Name -match $prefix -or $_.Name -in $exact -or $_.Name -match '-win-x64(?:-.*)?$')})
$archive=Join-Path $artifacts 'archive';$bundle=Join-Path $archive 'verification-evidence.zip'
$topKeep=@('NodeController-server-win-x64.zip','FINAL_ROLE_REOPEN.json','WEB_PROTOCOL_RESULT.json','SKIP_OPTION_1G_PERFORMANCE.json','DELIVERY_AUDIT.json','DELIVERY_AUDIT.txt','WORKSPACE_CLEANUP.json')
$topFiles=@(Get-ChildItem -LiteralPath $artifacts -File|Where-Object {$_.Name -notin $topKeep -and $_.Name -notmatch '^(workspace-cleanup\.|cleanup\.)'})
$evidence=Join-Path $artifacts 'evidence';$evidenceFiles=@();if(Test-Path -LiteralPath $evidence){$null=Assert-Scoped $evidence;$evidenceFiles=@(Get-ChildItem -LiteralPath $evidence -Recurse -File)}
# Reopen archived evidence before removing loose logs; no runtime/source TXT enters it.
if($Apply -and ($topFiles.Count+$evidenceFiles.Count -gt 0)){
 New-Item -ItemType Directory -Path $archive -Force|Out-Null
 Add-Type -AssemblyName System.IO.Compression;Add-Type -AssemblyName System.IO.Compression.FileSystem
 $zip=[IO.Compression.ZipFile]::Open($bundle,[IO.Compression.ZipArchiveMode]::Update)
 try{foreach($file in @($topFiles)+@($evidenceFiles)){$null=Assert-Scoped $file.FullName;$name=$file.FullName.Substring($artifacts.Length+1).Replace('\','/');$entry=$zip.GetEntry($name);if($entry){$entry.Delete()};$entry=$zip.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal);$output=$entry.Open();$input=[IO.File]::OpenRead($file.FullName);try{$input.CopyTo($output)}finally{$input.Dispose();$output.Dispose()}}}finally{$zip.Dispose()}
 $zip=[IO.Compression.ZipFile]::OpenRead($bundle)
 try{foreach($file in @($topFiles)+@($evidenceFiles)){$name=$file.FullName.Substring($artifacts.Length+1).Replace('\','/');$entry=$zip.GetEntry($name);if(!$entry -or $entry.Length -ne $file.Length){throw 'Evidence archive mismatch'};$stream=$entry.Open();$hash=[Security.Cryptography.SHA256]::Create();try{$digest=([BitConverter]::ToString($hash.ComputeHash($stream))).Replace('-','');if($digest -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash){throw 'Evidence archive hash mismatch'}}finally{$hash.Dispose();$stream.Dispose()}}}finally{$zip.Dispose()}
}
foreach($file in $topFiles){Remove-Generated $file.FullName 'Loose generated evidence consolidated into verified ZIP'}
foreach($directory in $targets){
 $running=@(Running-In $directory.FullName)
 if($running.Count){$protected.Add([pscustomobject]@{path=$directory.FullName;reason='Running old version retained, not force stopped';processIds=@($running.ProcessId)});continue}
 if($directory.Name -match '-win-x64(?:-.*)?$'){
  $null=Assert-Scoped $directory.FullName
  # Remove binaries only; never move/delete old runtime data or unknown original inputs.
  foreach($name in @('NodeController.exe','README.txt','SHA256SUMS.txt')){$p=Join-Path $directory.FullName $name;if(Test-Path -LiteralPath $p){Remove-Generated $p 'Obsolete release binary/document; original data and paths preserved'}}
  if(@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0){Remove-Generated $directory.FullName 'Empty obsolete build directory'}else{$protected.Add([pscustomobject]@{path=$directory.FullName;reason='User history/settings/original files left at original paths'})}
 }elseif($references.Contains($directory.Name)){$protected.Add([pscustomobject]@{path=$directory.FullName;reason='Source referenced by retained user history'})}
 else{Remove-Generated $directory.FullName 'Generated test workspace, benchmark input copy or preview cache'}
}
$transaction=Join-Path $artifacts 'transaction';$rollback=Join-Path $transaction 'ROLLBACK.sh'
$transactionKeep=@('MODIFIED_FILE.zip','DIFF_FILE.patch','VERIFICATION.txt','ROLLBACK.sh','ORIGINAL_ARCHIVE.zip')+@([regex]::Matches((Get-Content -LiteralPath $rollback -Raw),'BASELINE_[A-Z_]+\.(exe|dll)')|ForEach-Object {$_.Value}|Sort-Object -Unique)
foreach($dir in Get-ChildItem -LiteralPath $transaction -Directory){if($dir.Name -match '(^BASELINE_|-patch-|^patch-)'){Remove-Generated $dir.FullName 'Disposable source snapshot or binary-patch reconstruction workspace'}}
foreach($file in Get-ChildItem -LiteralPath $transaction -File){if($file.Name -notin $transactionKeep){Remove-Generated $file.FullName 'Old baselines, duplicate ledgers and disposable rollback copies; latest rollback dependencies retained'}}
$result=[ordered]@{applied=[bool]$Apply;root=$root;keptRelease=$keep;currentExeSha256=(Get-FileHash -LiteralPath $current -Algorithm SHA256).Hash.ToLowerInvariant();removedFiles=($records|Measure-Object files -Sum).Sum;removedBytes=($records|Measure-Object bytes -Sum).Sum;protected=$protected.ToArray();records=$records.ToArray();evidenceArchive=$bundle;transactionKeptFiles=$transactionKeep;sourceAndTests='src/tests/fixtures/scripts/Git/SDK retained';originalInputs='test-inputs and all external source paths untouched';runtimeData='All retained history/settings/original files remain at original paths; no moves'}
if($Apply){[IO.File]::WriteAllText((Join-Path $artifacts 'WORKSPACE_CLEANUP.json'),($result|ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))}
[pscustomobject]$result|Select-Object applied,keptRelease,removedFiles,removedBytes,protected|ConvertTo-Json -Depth 5
