param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$taskTestRoot = Join-Path $PSScriptRoot 'config-regression\spaces and unicode 测试'
[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath)) | Out-Null
$taskBackend = New-Object CannlabTunnel.Backend($taskTestRoot)
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $taskBackend.State 'keys') | Out-Null
    $taskId = 'regression_test'
    $taskKey = Join-Path $taskBackend.State ('keys\' + $taskId)
    [IO.File]::WriteAllText($taskKey, 'TEST ONLY - config parse does not use the private key')
    $taskProfile = @{devEnvId=$taskId; username='developer'; identityFile=$taskKey} | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($taskBackend.ProfilePath, $taskProfile, [Text.UTF8Encoding]::new($false))
    $taskBackend.EnsureSshConfig(34022)
    if (-not (Test-Path -LiteralPath $taskBackend.SshConfigPath)) { throw 'Missing config was not generated' }
    $taskParsed = & "$env:SystemRoot\System32\OpenSSH\ssh.exe" -T -G -F $taskBackend.SshConfigPath cannlab-tunnel 2>$null
    if ($LASTEXITCODE -ne 0 -or $taskParsed -notcontains 'port 34022' -or $taskParsed -notcontains 'user developer') { throw 'OpenSSH could not parse generated config' }
    foreach ($taskExpected in @('passwordauthentication no','kbdinteractiveauthentication no','preferredauthentications publickey')) {
        if ($taskParsed -notcontains $taskExpected) { throw ('Missing public-key-only setting: ' + $taskExpected) }
    }
    [IO.File]::WriteAllText($taskBackend.SshConfigPath, 'broken config')
    $taskBackend.EnsureSshConfig(34023)
    $taskParsed = & "$env:SystemRoot\System32\OpenSSH\ssh.exe" -T -G -F $taskBackend.SshConfigPath cannlab-tunnel 2>$null
    if ($LASTEXITCODE -ne 0 -or $taskParsed -notcontains 'port 34023') { throw 'Corrupt config was not repaired with updated port' }
    if ([IO.File]::ReadAllText($taskBackend.SshConfigPath).Contains('\')) { throw 'SSH paths were not normalized to forward slashes' }
    Write-Output 'PASS: missing config generation, corrupt config repair, port update, spaces/Unicode OpenSSH parsing and public-key-only policy.'
} finally { $taskBackend.Dispose() }
