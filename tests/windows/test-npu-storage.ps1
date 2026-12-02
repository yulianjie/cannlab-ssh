param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference='Stop'
[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath)) | Out-Null
$taskRoot=Join-Path $PSScriptRoot ('storage-regression\'+[Guid]::NewGuid().ToString('N'))
$taskBackend=[CannlabTunnel.Backend]::new($taskRoot)
try {
  if($taskBackend.Npu.FixedKeyPath -ne (Join-Path $taskRoot '.state\npu\identity') -or $taskBackend.Npu.FixedConfigPath -ne (Join-Path $taskRoot '.state\npu\ssh-config')){throw 'Unstable fixed-path contract'}
  New-Item -ItemType Directory -Force -Path (Split-Path $taskBackend.Npu.FixedKeyPath) | Out-Null
  $taskWrite=[CannlabTunnel.NpuBridge].GetMethod('AtomicWrite',[Reflection.BindingFlags]'Static,NonPublic')
  $taskWrite.Invoke($null,@($taskBackend.Npu.FixedKeyPath,'TEST-ONLY-OLD-CREDENTIAL'))
  $taskWrite.Invoke($null,@($taskBackend.Npu.FixedKeyPath,'TEST-ONLY-NEW-CREDENTIAL'))
  $taskWrite.Invoke($null,@($taskBackend.Npu.FixedConfigPath,'TEST-ONLY-SSH-CONFIG'))
  $taskBackend.Npu.Stop()
  if([IO.File]::ReadAllText($taskBackend.Npu.FixedKeyPath) -ne 'TEST-ONLY-NEW-CREDENTIAL' -or !(Test-Path -LiteralPath $taskBackend.Npu.FixedConfigPath)){throw 'Stop deleted credentials or replacement failed'}
  $taskFileNames=@(Get-ChildItem -LiteralPath (Split-Path $taskBackend.Npu.FixedKeyPath) -File)
  if($taskFileNames.Count -ne 2){throw 'Credential replacement left temporary files'}
  'PASS: fixed paths, replacement of existing identity, retained files after stop, no temporary-file residue.'
} finally {$taskBackend.Dispose()}
