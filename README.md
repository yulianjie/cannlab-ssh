# CANNLab SSH

独立的 Windows CANNLab CPU/NPU SSH 隧道与托盘客户端。单文件 EXE 内置 Node.js 运行时，使用时不需要安装 Node.js 或启动 VS Code。

## 功能

- GitCode 浏览器登录、Windows DPAPI 加密凭据和自动刷新令牌。
- CPU SSH/SFTP 本机端口映射，默认 `127.0.0.1:34022`。
- 经 CPU 打开配对 NPU 终端；NPU 可另映射到 `127.0.0.1:34023`。
- 可编辑 CPU → NPU / NPU → CPU 同步路径，执行前显示覆盖与删除规则。
- 当前用户开机启动、托盘运行、端口设置和连接状态。
- 4K/2K 混合 DPI 及跨屏布局适配。

## 下载与使用

在仓库的 [Actions](https://github.com/yulianjie/cannlab-ssh/actions/workflows/windows.yml) 页面选择成功的 **Windows build**，下载 `cannlab-ssh-windows-x64` artifact；版本标签构建也会发布到 [Releases](https://github.com/yulianjie/cannlab-ssh/releases)。

运行 `CANNLabTunnel.exe`，点击「浏览器登录」，授权后刷新环境列表，选择运行中的 CPU 环境并启动隧道。程序支持 Windows 10/11 x64，依赖系统 .NET Framework 4.8 和 OpenSSH 客户端。

同一环境已经由 VS Code CANNLab 扩展建立隧道时，先断开旧连接，避免网关抢占。第三方 SSH 工具可填写本机地址、界面配置的端口、环境用户名和对应私钥；也可直接使用「复制 SSH 命令」。首次主机指纹会保存，指纹变更需要人工核对。

「NPU 终端与映射」通过 CPU 获取配对 NPU 信息，不自动同步文件。启用映射可能启动关机中的 NPU；需要在界面确认。NPU 私钥和配置使用固定路径：

```text
Documents/CANNLabTunnel/.state/npu/identity
Documents/CANNLabTunnel/.state/npu/ssh-config
```

停止映射会保留固定凭据，下次验证后更新其内容。NPU 映射依赖 CPU 隧道；单独停止 NPU 映射不会断开 CPU。

## 手动同步

「NPU 同步」支持按方向保存多组源/目标路径。保存设置不会执行同步。

CPU → NPU 默认路径：

| CPU 源路径 | NPU 目标路径 |
|---|---|
| `/mnt/workspace/` | `/mnt/workspace/` |
| `/home/developer/Ascend/` | `/home/developer/Ascend/` |
| `/home/developer/.bashrc` | `/home/developer/.bashrc` |

CPU → NPU 会覆盖同名文件，并删除目标目录内仅存在于 NPU 的文件。NPU → CPU 会覆盖同名文件，保留其他 CPU 文件。执行前请核对方向和路径。平台脚本可能启动 NPU；同步没有自动重试。

## 数据与凭据

运行数据保存到 Windows「文档」目录中的 `CANNLabTunnel`，不会写进仓库。OAuth 令牌、连接码用当前 Windows 用户 DPAPI 加密；供 SSH 客户端使用的私钥保存在限制当前用户访问的目录中。不要分享 `.state`。

仓库及 Actions 包只包含程序代码、依赖许可证和公共资源，不包含账号、私钥、主机指纹或环境运行数据。GitHub Actions 的测试不连接云端、不读取真实登录、不启动 NPU、不执行实际同步。

## 本地构建

工具版本：Windows x64、.NET Framework 4.8、Node.js **24.14.1**、Python 3.12。

```powershell
npm ci
python -m pip install -r requirements-build.txt
npm test
./scripts/build.ps1
./scripts/test-windows.ps1 -AssemblyPath dist/CANNLabTunnel.exe
./scripts/package.ps1
```

生成文件：

```text
dist/CANNLabTunnel.exe
dist/packages/CANNLabTunnel-<version>-windows-x64.exe
dist/packages/CANNLabTunnel-<version>-windows-x64.zip
dist/packages/SHA256SUMS.txt
```

构建不覆盖 Documents 中正在运行的程序或用户配置。调试界面可用隔离配置，禁止自动连接：

```powershell
./dist/CANNLabTunnel.exe --no-auto-connect --data-dir "$PWD/build/gui-preview"
```

## GitHub Actions

`main` 推送、Pull Request 和手动触发都会执行锁定依赖安装、后端测试、Windows 原生回归测试及打包，并上传 EXE、便携 ZIP 和 SHA-256 校验文件。

推送与 `package.json` 一致的版本标签（如 `v1.1.11`）会在构建通过后发布 GitHub Release。常规构建只需仓库只读权限；仅标签发布任务拥有 `contents: write`。版本升级时保持 `package.json`、桌面程序集版本、manifest、资源版本及锁文件一致；构建会校验版本。

## 目录

```text
src/desktop/      Windows 窗口、托盘、DPI 和 CPU/NPU 管理
src/backend/      OAuth、网关协议、SSH 密钥校验、环境选择
resources/        manifest 与 Windows DPAPI helper
assets/           图标与内置依赖许可证
scripts/          构建、打包、Windows 测试入口
tests/backend/    网关、认证、配对环境离线测试
tests/windows/    同步、NPU、存储、原生 DPI 回归测试
.github/workflows/windows.yml
```

`test-npu-live.ps1` 是需要真实账号与已运行环境的手动测试，**不在 CI 中执行**。它可能更新本机固定 NPU 凭据，只应由环境所有者手动运行。

真实双屏、第三方 SSH 客户端以及云端 SSH/SFTP 已在开发环境验证；GitHub hosted runner 的原生测试不能代替每种显示器和云环境组合的验收。

第三方依赖说明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
