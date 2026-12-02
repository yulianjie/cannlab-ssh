param([ValidateSet('protect','unprotect','secure')][string]$Mode, [string]$Target)
$ErrorActionPreference = 'Stop'
try {
    if ($Mode -eq 'secure') {
        $taskSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        & icacls.exe $Target /inheritance:r /grant:r "*${taskSid}:(OI)(CI)F" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Unable to restrict directory permissions' }
        exit 0
    }
    Add-Type -AssemblyName System.Security
    $taskBytes = [Convert]::FromBase64String([Console]::In.ReadToEnd().Trim())
    $taskScope = [System.Security.Cryptography.DataProtectionScope]::CurrentUser
    if ($Mode -eq 'protect') {
        $taskResult = [System.Security.Cryptography.ProtectedData]::Protect($taskBytes, $null, $taskScope)
    } else {
        $taskResult = [System.Security.Cryptography.ProtectedData]::Unprotect($taskBytes, $null, $taskScope)
    }
    [Console]::Out.Write([Convert]::ToBase64String($taskResult))
} catch {
    [Console]::Error.WriteLine('Windows credential protection failed. Use the same Windows account.')
    exit 1
}
