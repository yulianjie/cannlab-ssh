param([string]$OutputName = 'CANNLabTunnel.exe', [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$taskScriptRoot = $PSScriptRoot
$taskDesktopRoot = Split-Path $taskScriptRoot -Parent
$taskBuildRoot = Join-Path $taskDesktopRoot 'build'
$taskOutputRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $taskDesktopRoot 'dist' }
$taskNodePath = (Get-Command node.exe -ErrorAction Stop).Source
$taskPythonPath = (Get-Command python.exe -ErrorAction Stop).Source
$taskCompiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$taskPackage = Get-Content -LiteralPath (Join-Path $taskDesktopRoot 'package.json') -Raw | ConvertFrom-Json
$taskExpectedNode = (Get-Content -LiteralPath (Join-Path $taskDesktopRoot '.node-version') -Raw).Trim()
if ((& $taskNodePath --version) -ne ('v' + $taskExpectedNode)) { throw "Build requires Node.js $taskExpectedNode to match the bundled runtime license." }
if (!(Test-Path -LiteralPath $taskCompiler)) { throw '.NET Framework 4.8 C# compiler was not found.' }
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne ('v' + $taskPackage.version)) { throw 'Tag and package versions differ.' }
New-Item -ItemType Directory -Force -Path $taskBuildRoot,$taskOutputRoot | Out-Null
& $taskNodePath (Join-Path $taskScriptRoot 'bundle-backend.cjs')
if ($LASTEXITCODE -ne 0) { throw 'Backend bundle failed' }
& $taskPythonPath (Join-Path $taskScriptRoot 'prepare-resources.py') $taskNodePath
if ($LASTEXITCODE -ne 0) { throw 'Resource generation failed' }
$taskCompilerArgs = @(
  '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/utf8output',
  ('/out:' + (Join-Path $taskOutputRoot $OutputName)),
  ('/win32icon:' + (Join-Path $taskDesktopRoot 'assets\app.ico')),
  ('/win32manifest:' + (Join-Path $taskDesktopRoot 'resources\app.manifest')),
  '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
  '/reference:System.Web.Extensions.dll', '/reference:System.Security.dll',
  '/reference:System.IO.Compression.dll',
  ('/resource:' + (Join-Path $taskBuildRoot 'node.gz') + ',node.gz'),
  ('/resource:' + (Join-Path $taskBuildRoot 'tunnel.cjs') + ',tunnel.cjs'),
  ('/resource:' + (Join-Path $taskDesktopRoot 'resources\dpapi.ps1') + ',dpapi.ps1'),
  ('/resource:' + (Join-Path $taskDesktopRoot 'assets\app.ico') + ',app.ico'),
  ('/resource:' + (Join-Path $taskDesktopRoot 'assets\app.png') + ',app.png'),
  ('/resource:' + (Join-Path $taskDesktopRoot 'assets\NODE-LICENSE.txt') + ',node-license.txt'),
  ('/resource:' + (Join-Path $taskDesktopRoot 'assets\WS-LICENSE.txt') + ',ws-license.txt'),
  (Join-Path $taskDesktopRoot 'src\desktop\App.cs'), (Join-Path $taskDesktopRoot 'src\desktop\Sync.cs'), (Join-Path $taskDesktopRoot 'src\desktop\Npu.cs'), (Join-Path $taskDesktopRoot 'src\desktop\DpiForm.cs'), (Join-Path $taskDesktopRoot 'src\desktop\DpiControls.cs'), (Join-Path $taskBuildRoot 'BuildResources.cs')
)
& $taskCompiler $taskCompilerArgs
if ($LASTEXITCODE -ne 0) { throw 'Native desktop build failed' }
if ((Get-Item -LiteralPath (Join-Path $taskOutputRoot $OutputName)).VersionInfo.FileVersion -ne ($taskPackage.version + '.0')) { throw 'Native EXE version differs from package.json.' }
Get-Item -LiteralPath (Join-Path $taskOutputRoot $OutputName) | Select-Object FullName, Length
