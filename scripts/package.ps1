param([string]$BuildDirectory, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
$taskBuild = if ($BuildDirectory) { [IO.Path]::GetFullPath($BuildDirectory) } else { Join-Path $taskRoot 'dist' }
$taskOutput = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $taskRoot 'dist\packages' }
$taskVersion = (Get-Content -LiteralPath (Join-Path $taskRoot 'package.json') -Raw | ConvertFrom-Json).version
if ($taskVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package version' }
$taskSource = Join-Path $taskBuild 'CANNLabTunnel.exe'
if ((Get-Item -LiteralPath $taskSource).VersionInfo.FileVersion -ne ($taskVersion + '.0')) { throw 'EXE and package versions differ' }
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne ('v' + $taskVersion)) { throw 'Tag and package versions differ' }
New-Item -ItemType Directory -Force -Path $taskOutput | Out-Null
$taskExe = Join-Path $taskOutput ("CANNLabTunnel-$taskVersion-windows-x64.exe")
Copy-Item -LiteralPath $taskSource -Destination $taskExe -Force
$taskStage = Join-Path $taskRoot ('build\package-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $taskStage | Out-Null
Copy-Item -LiteralPath $taskSource -Destination (Join-Path $taskStage 'CANNLabTunnel.exe')
Copy-Item -LiteralPath (Join-Path $taskRoot 'README.md'),(Join-Path $taskRoot 'THIRD-PARTY-NOTICES.md') -Destination $taskStage
Copy-Item -LiteralPath (Join-Path $taskRoot 'assets\NODE-LICENSE.txt'),(Join-Path $taskRoot 'assets\WS-LICENSE.txt') -Destination $taskStage
$taskZip = Join-Path $taskOutput ("CANNLabTunnel-$taskVersion-windows-x64.zip")
Compress-Archive -Path (Join-Path $taskStage '*') -DestinationPath $taskZip -Force
$taskLines = @($taskExe,$taskZip) | ForEach-Object { ((Get-FileHash -Algorithm SHA256 -LiteralPath $_).Hash.ToLowerInvariant()) + '  ' + [IO.Path]::GetFileName($_) }
[IO.File]::WriteAllLines((Join-Path $taskOutput 'SHA256SUMS.txt'),$taskLines,[Text.UTF8Encoding]::new($false))
Get-ChildItem -LiteralPath $taskOutput -File | Select-Object Name,Length
