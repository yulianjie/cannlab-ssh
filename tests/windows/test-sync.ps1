param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath)) | Out-Null
$taskDefaults = [CannlabTunnel.SyncPreferences]::new()
$taskPaths = @('/mnt/workspace/', '/home/developer/Ascend/', '/home/developer/.bashrc')
if (($taskDefaults.ToNpu.Source -join '|') -ne ($taskPaths -join '|') -or ($taskDefaults.ToNpu.Target -join '|') -ne ($taskPaths -join '|')) { throw 'Default paths differ from the plugin' }
$taskDefaults.ToNpu.RemoveRange(1,2)
if ([CannlabTunnel.SyncPreferences]::Normalize($taskDefaults).ToNpu.Count -ne 3) { throw 'Legacy default was not updated' }
$taskDefaults.ToNpu.RemoveRange(1,2)
if ([CannlabTunnel.SyncPreferences]::Normalize($taskDefaults).ToNpu.Count -ne 1) { throw 'Explicitly saved settings were overwritten' }
$taskRow = [CannlabTunnel.SyncPath]::new(); $taskRow.Source='/mnt/workspace/project/'; $taskRow.Target='/mnt/workspace/project-copy/'
$taskRows = [CannlabTunnel.SyncPath[]]@($taskRow)
$taskPush = [CannlabTunnel.SyncPlan]::new($false,$taskRows)
$taskPull = [CannlabTunnel.SyncPlan]::new($true,$taskRows)
if ($taskPush.ConfigText -cne "sync_1 /mnt/workspace/project/ /mnt/workspace/project-copy/ yes`n" -or $taskPush.RemoteCommand -notmatch 'sync -v --config' -or $taskPush.RemoteCommand.Contains($taskRow.Source) -or $taskPush.RemoteCommand -notmatch 'mktemp' -or $taskPush.RemoteCommand -notmatch 'trap') { throw 'Push command contract failed' }
if ($taskPull.ConfigText -ne '' -or $taskPull.RemoteCommand -notmatch 'pull "\$1" -v --dest "\$2"' -or $taskPull.RemoteCommand -notmatch "cannlab-sync '/mnt/workspace/project/' '/mnt/workspace/project-copy/'") { throw 'Pull command contract failed' }
foreach ($taskBad in @('/', '/mnt/workspace/../root', '/mnt/workspace/x;touch', '/mnt/workspace/a,b', "/mnt/workspace/`nextra", '/mnt/workspace/space path')) {
    $taskRow.Source=$taskBad; $taskRejected=$false
    try { [void][CannlabTunnel.SyncPlan]::new($false,$taskRows) } catch { $taskRejected=$true }
    if (!$taskRejected) { throw 'Unsafe path accepted' }
}
$taskRow.Source='/mnt/workspace/project/'
$taskOther=[CannlabTunnel.SyncPath]::new(); $taskOther.Source='/mnt/workspace/second/'; $taskOther.Target='/mnt/workspace/project-copy/child/'
$taskRejected=$false
try { [void][CannlabTunnel.SyncPlan]::new($false,[CannlabTunnel.SyncPath[]]@($taskRow,$taskOther)) } catch { $taskRejected=$true }
if (!$taskRejected) { throw 'Nested destination accepted' }
if ([CannlabTunnel.SyncRunner]::TranslateStage('[STAGE_SYNC_PUSH_DONE] secret=not-for-output') -eq $null -or [CannlabTunnel.SyncRunner]::TranslateStage('token=not-for-output') -ne $null) { throw 'Progress redaction contract failed' }
$taskNode=(Get-Command node.exe -ErrorAction Stop).Source
$taskFixture=Join-Path $PSScriptRoot '..\backend\sync-fixture.cjs'
$taskInfo=[Diagnostics.ProcessStartInfo]::new($taskNode,([CannlabTunnel.Backend]::Quote($taskFixture)+' '+[CannlabTunnel.Backend]::Quote($taskPush.RemoteCommand)))
$taskInfo.EnvironmentVariables['CANNLAB_SYNC_FIXTURE_ARG']=$taskPush.RemoteCommand
$taskInfo.UseShellExecute=$false; $taskInfo.CreateNoWindow=$true; $taskInfo.RedirectStandardOutput=$true; $taskInfo.RedirectStandardError=$true
$taskExit=[CannlabTunnel.SyncRunner]::Run($taskInfo,$null).GetAwaiter().GetResult()
if ($taskExit -ne 0) { throw "Fixture failed to receive exact command and config (exit $taskExit)" }
$taskInfo.EnvironmentVariables['CANNLAB_SYNC_FIXTURE_FAIL']='1'
if ([CannlabTunnel.SyncRunner]::Run($taskInfo,$null).GetAwaiter().GetResult() -ne 44) { throw 'Fixture failure exit code was lost' }
Write-Output 'PASS: push/pull command, safe paths, overlapping destinations, safe stage output, exact config transport and exit codes.'
