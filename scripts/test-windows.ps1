param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
$taskAssembly = [IO.Path]::GetFullPath($AssemblyPath)
$taskShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
# Live tests are deliberately excluded: CI must never read an account, start NPU,
# open a cloud tunnel, or sync files.
foreach ($taskTest in @('test-config.ps1','test-sync.ps1','test-npu.ps1','test-npu-storage.ps1','test-dpi.ps1')) {
    & $taskShell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $taskRoot ('tests\windows\' + $taskTest)) -AssemblyPath $taskAssembly
    if ($LASTEXITCODE -ne 0) { throw "Windows check failed: $taskTest" }
}
