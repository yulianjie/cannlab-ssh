param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath)) | Out-Null
$taskInfo = "[STAGE_CONNECT_START]`nHOST=10.45.0.18`nINSTANCE_ID=npu-test`nPORT=22`nUSER=developer`nIDENTITY=`"/home/developer/.ssh/ssh_host_rsa_key`"`n[STAGE_CONNECT_DONE]`n"
$taskTarget=[CannlabTunnel.NpuTarget]::Parse($taskInfo)
if($taskTarget.Forward(34023,34022) -ne '127.0.0.1:34023:10.45.0.18:22'){throw 'Incorrect loopback route'}
if([CannlabTunnel.NpuTarget]::PrepareCommand -notmatch 'connect --no-sync' -or $taskTarget.TerminalCommand -notmatch 'StrictHostKeyChecking=accept-new' -or $taskTarget.ReadIdentityCommand -notmatch 'test ! -L'){throw 'Unsafe NPU setup or SSH options'}
foreach($taskBad in @($taskInfo.Replace('10.45.0.18','127.0.0.1'),$taskInfo.Replace('10.45.0.18','169.254.169.254'),$taskInfo.Replace('PORT=22','PORT=99999'),$taskInfo.Replace('/home/developer/.ssh/ssh_host_rsa_key','/etc/shadow'),$taskInfo.Replace('USER=developer','USER=developer;echo'),($taskInfo+'HOST=10.45.0.19'))) {
  $taskRejected=$false; try {[void][CannlabTunnel.NpuTarget]::Parse($taskBad)} catch {$taskRejected=$true}
  if(!$taskRejected){throw 'Unsafe or ambiguous target accepted'}
}
foreach($taskPort in @(0,1023,34022,65536)) {
  $taskRejected=$false; try {[void]$taskTarget.Forward($taskPort,34022)} catch {$taskRejected=$true}
  if(!$taskRejected){throw 'Invalid or overlapping local port accepted'}
}
'PASS: platform metadata parsing, no-sync terminal, credential-path restrictions, independent loopback ports.'
