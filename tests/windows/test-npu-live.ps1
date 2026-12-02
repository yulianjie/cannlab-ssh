param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath)) | Out-Null
$taskBackend = [CannlabTunnel.Backend]::new($null)
$taskSsh = Join-Path $env:SystemRoot 'System32\OpenSSH\ssh.exe'
$taskOptions = @('-F',$taskBackend.SshConfigPath,'-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=8','-n','-T','cannlab-tunnel')
try {
    $taskState = $taskBackend.Status()
    if ($null -eq $taskState -or !$taskState.connected) {throw 'CPU tunnel is not connected'}
    # Metadata-only path: require existing keys, use config (no power-on or sync).
    $ErrorActionPreference = 'Continue'
    try {
        $taskMetadata = & $taskSsh @taskOptions 'test -f "$HOME/.ssh/ssh_host_rsa_key" && test -f "$HOME/.ssh/ssh_host_rsa_key.pub" && bash -ic ''exec bash /usr/local/bin/remote_tool.sh config''' 2>$null
        $taskMetadataCode = $LASTEXITCODE
    } finally { $ErrorActionPreference = 'Stop' }
    if ($taskMetadataCode -or $taskMetadata -notcontains 'SSH_CONNECTION=true') {throw 'Existing NPU is not reachable; live test will not start it'}
    $taskTarget = [CannlabTunnel.NpuTarget]::Parse(($taskMetadata -join "`n"))
    $taskListener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $taskListener.Start(); $taskPort=$taskListener.LocalEndpoint.Port; $taskListener.Stop()
    $taskOpen = [CannlabTunnel.NpuBridge].GetMethod('OpenMapping',[Reflection.BindingFlags]'Instance,NonPublic')
    $taskResult = $taskOpen.Invoke($taskBackend.Npu,@($taskTarget,[int]$taskPort,[int]$taskState.port))
    $taskResult.GetAwaiter().GetResult()
    $taskKey = $taskBackend.Npu.KeyPath
    $taskConfig = $taskBackend.Npu.ConfigPath
    $taskNpuHost = (& $taskSsh -F $taskConfig -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=8 cannlab-npu hostname).Trim()
    if($LASTEXITCODE -or !$taskNpuHost){throw 'NPU public-key SSH verification failed'}
    $taskCpuHost = (& $taskSsh @taskOptions hostname).Trim()
    if($LASTEXITCODE -or !$taskCpuHost -or $taskCpuHost -eq $taskNpuHost -or !$taskBackend.Npu.Running){throw 'Distinct CPU and NPU SSH sessions not verified'}
    $taskBackend.Npu.Stop()
    if ($taskKey -ne $taskBackend.Npu.FixedKeyPath -or $taskConfig -ne $taskBackend.Npu.FixedConfigPath -or !(Test-Path -LiteralPath $taskKey) -or !(Test-Path -LiteralPath $taskConfig)) {throw 'Fixed NPU credentials were not retained'}
    $taskListener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $taskListener.Start(); $taskPort=$taskListener.LocalEndpoint.Port; $taskListener.Stop()
    $taskOpen.Invoke($taskBackend.Npu,@($taskTarget,[int]$taskPort,[int]$taskState.port)).GetAwaiter().GetResult() | Out-Null
    if($taskBackend.Npu.KeyPath -ne $taskKey -or $taskBackend.Npu.ConfigPath -ne $taskConfig){throw 'NPU file paths changed across mapping restarts'}
    & $taskSsh -F $taskConfig -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=8 cannlab-npu true
    if($LASTEXITCODE){throw 'Fixed-path NPU login failed after restart'}
    $taskBackend.Npu.Stop()
    & $taskSsh @taskOptions true
    if($LASTEXITCODE){throw 'CPU failed after NPU mapping stopped'}
    'PASS: NPU public-key login across two mappings; key/config paths fixed and retained; CPU stayed connected.'
} finally { $taskBackend.Dispose() }
