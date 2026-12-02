param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$taskAssembly = [IO.Path]::GetFullPath($AssemblyPath)
$taskDirectory = Join-Path $PSScriptRoot 'build\dpi-test'
New-Item -ItemType Directory -Force -Path $taskDirectory | Out-Null
$taskReference = Join-Path $taskDirectory ([IO.Path]::GetFileName($taskAssembly))
Copy-Item -LiteralPath $taskAssembly -Destination $taskReference -Force
$taskTestExe = Join-Path $taskDirectory 'test-dpi.exe'
& (Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:exe /platform:x64 /utf8output /reference:System.Windows.Forms.dll /reference:System.Drawing.dll (('/reference:')+$taskReference) (('/out:')+$taskTestExe) (('/win32manifest:')+(Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'resources\app.manifest')) (Join-Path $PSScriptRoot 'test-dpi.cs')
if($LASTEXITCODE){throw 'DPI test harness failed to compile'}
& $taskTestExe (Join-Path $PSScriptRoot 'dpi-regression')
if($LASTEXITCODE){throw 'DPI regression test failed'}
