# PortKill

<div align="center">

**Windows 端口占用排查与释放工具**

查看 TCP/UDP 端口占用、定位所属进程或 Docker 容器，并在确认后释放连接或停止占用者。桌面端使用 .NET 11、Avalonia 12.2.1 和 Native AOT。

[![最新版本](https://img.shields.io/github/v/release/xiao-xiong8/PortKill?display_name=tag&sort=semver&label=最新版本)](https://github.com/xiao-xiong8/PortKill/releases/latest)
[![下载量](https://img.shields.io/github/downloads/xiao-xiong8/PortKill/total?label=下载量)](https://github.com/xiao-xiong8/PortKill/releases)
[![更新渠道](https://img.shields.io/badge/更新渠道-签名校验-2563eb)](docs/AUTO-UPDATE.md)

[下载最新版本](https://github.com/xiao-xiong8/PortKill/releases/latest) · [自动更新说明](docs/AUTO-UPDATE.md) · [架构说明](docs/ARCHITECTURE.md) · [提交问题](https://github.com/xiao-xiong8/PortKill/issues)

</div>

## 项目简介

PortKill 将 Windows 实时网络快照与进程、应用和 Docker 发布端口关联，帮助开发者和运维人员定位占用来源。详情面板展示端点、PID、进程树和应用信息。执行释放或停止操作前，程序会核验目标，并在操作后复检占用状态。

桌面程序为 `PortKiller.exe`。正式发布使用 Windows x64 Native AOT，包含运行所需的原生依赖，解压后即可运行；项目不依赖系统中预装的 .NET 运行时。

## 主要功能

| 功能 | 说明 |
| --- | --- |
| 端口监控 | 实时查看 TCP/UDP 端口、连接状态、本地与远端地址、PID 和进程名 |
| 连接释放 | 对选中的连接执行释放并进行结果复检，避免只更新界面而未改变系统状态 |
| 进程诊断 | 查看进程树、文件描述、产品名称和应用名称，支持按应用或进程信息搜索 |
| HTTP.sys 诊断 | 识别 Windows HTTP 服务占用及相关监听信息 |
| Docker 容器 | 通过本机 Docker Engine 的发布映射识别容器，按宿主地址、端口、协议及地址族精确筛选，确认后停止整个容器 |
| 桌面体验 | 支持浅色、深色和跟随系统主题，提供托盘、HUD、快捷操作和多显示器 DPI 适配 |
| 安全更新 | 验证更新清单的 RSA 签名及清单中记录的软件包 SHA-256，支持实时通知、轮询、暂停续传和失败恢复 |
| 更新清理 | 更新成功后清理下载包、备份和工作副本；文件暂时被占用时会在下次启动继续处理 |

## 下载与安装

1. 打开 [Releases](https://github.com/xiao-xiong8/PortKill/releases/latest)，下载 `PortKiller-<版本>-win-x64.zip`。
2. 将 ZIP 解压到有写入权限的目录，例如 `C:\Tools\PortKill`。
3. 双击 `PortKiller.exe` 启动。

建议将程序放在独立目录中，不要直接覆盖正在运行的文件。首次启动后，应用会在用户配置目录保存设置；配置不会被更新包覆盖。

以 GitHub Releases 中对应版本的发布说明为准。 [查看发布记录](https://github.com/xiao-xiong8/PortKill/releases)

## 使用方式

### 查看端口占用

启动后进入端口页面，使用搜索框按端口、地址、PID、进程名或应用名称筛选。选中连接后可查看详情、复制信息或执行释放操作；高风险操作会显示确认提示。

### 处理 Docker 端口占用

展开端口页的“精确筛选与 Docker 容器”，填写本地端口、完整宿主 IP，并选择 TCP/UDP、IPv4/IPv6 和占用者。普通搜索同时支持容器名称、完整或部分 ID、镜像、Compose 项目和服务名；精确字段不会匹配远端端口或 PID。

识别使用 Docker Engine 的实际发布映射，不依赖 Java、Node.js 等服务名称。Windows 网络记录与 Docker 发布记录分别展示，发布记录的 PID 显示为“—”，顶部计数只统计 Windows 网络表。详情展示容器身份、镜像、Compose 标签、重启策略和端口映射。

“停止容器”会关闭整个容器中的全部服务及其他发布端口。默认保留重启策略并等待优雅退出；等待到期只提示后续选择，强制终止需要单独确认。可选择禁用自动重启，原策略先写入本地恢复记录，随后通过“查看重启策略恢复记录”选择容器恢复；恢复操作不启动容器。关闭观察面板或退出 PortKill 不代表已撤回发给 Engine 的停止请求。

当前连接范围为本机 Named Pipe，遵循当前 Docker context/环境配置；远程端点不参与宿主端口关联。多候选、特殊网络、数据过期或查询失败时会明确拒绝不确定操作。停止结果同时检查容器、Engine 发布和 Windows 端点；原发布没有 Windows 监听行时，目前缺少 HNS/WinNAT 转发核验，会报告释放状态未确认。

本机 Docker 关联已覆盖行为与管道模拟检查。实际 Docker Desktop 的 Linux 和 Windows 后端仍需分别验收，已发布版本的功能以对应发布说明为准。

### 处理更新

当检测到新版本时，主界面版本区域会显示更新提示，托盘菜单也可直接打开更新操作。点击更新徽章即可查看版本说明、下载进度和校验结果；下载完成后由用户确认重启，程序再完成替换和清理。

设置中的“应用更新”页面用于查看更新源、自动检查开关、当前状态和历史错误，适合需要手动检查或排查网络问题时使用。更新过程不需要管理后台账号，桌面端只读取经过签名验证的公开清单。

## 系统要求

- Windows 10/11 x64。
- 首次使用端口释放、进程终止或 HTTP.sys 诊断时，可能需要管理员权限；普通查看不要求管理员权限。
- 正式 ZIP 已包含 Native AOT 运行时文件，不要求安装 .NET Runtime。

## 从源码构建

使用 Windows、PowerShell 7 和 .NET SDK 11.0.100。项目允许同一功能带的较新 SDK 补丁，具体约束见 [`global.json`](global.json)。Native AOT 还需要 Visual Studio 的「使用 C++ 的桌面开发」工作负载和 Windows SDK。

```powershell
# 仅构建桌面端
pwsh -File scripts/build/Build-Desktop.ps1

# 构建并执行业务、架构和更新回归
pwsh -File scripts/build/Build.ps1 -RunRegression

# 运行桌面程序
dotnet run --project src/PortKiller.Desktop/PortKiller.Desktop.csproj

# 在已初始化 MSVC x64 工具链的 PowerShell 中发布 Native AOT
pwsh -File scripts/build/Publish-Aot.ps1
```

常规编译产物位于各项目的 `bin/`，Native AOT 默认输出到 `.local/artifacts/publish/win-x64`。也可用 `-VcVarsAllPath` 向发布脚本传入本机 `vcvarsall.bat` 的路径。

### 管理后台和前端

更新管理后台由独立的 API、Worker、Notifier、SQLite 和 Vue 前端组成。以下命令用于初始化和构建后台组件。

```powershell
. ./scripts/dev/Initialize-Dev.ps1 -InstallWebTools
pwsh -File scripts/build/Build-Admin.ps1
pwsh -File scripts/build/Build-Web.ps1
```

后台配置、密钥和数据库只应放在本机或受控服务器。示例配置位于 [`deploy/examples/`](deploy/examples/)，生产部署流程见 [`docs/AUTO-UPDATE.md`](docs/AUTO-UPDATE.md)。

## 项目结构

| 路径 | 说明 |
| --- | --- |
| `src/PortKiller.Desktop/` | Avalonia 桌面界面、Shell、页面、配置和资源 |
| `src/PortKiller.Core/` | 共享模型、日志和保护策略 |
| `src/PortKiller.Infrastructure.Windows/` | Windows API、权限、进程元数据和系统偏好 |
| `src/Modules/PortKiller.Modules.Ports/` | 端口采集、查询、连接释放和进程操作 |
| `src/Modules/PortKiller.Updates/` | 更新检测、下载、安装、恢复和清理 |
| `src/Modules/PortKiller.UpdateProtocol/` | 客户端与服务端共用的签名、清单和包验证协议 |
| `src/Tools/PortKiller.UpdateTool/` | 服务端发布、原子激活、恢复和公网检查工具 |
| `src/Services/PortKiller.UpdateNotifier/` | 公开的只读实时更新通知服务 |
| `src/Web/PortKiller.UpdateAdmin.Web/` | 更新管理后台前端 |
| `src/Services/PortKiller.UpdateAdmin.Api/` | 更新管理 API |
| `src/Services/PortKiller.UpdatePublisher.Worker/` | 发布验证、激活和下载检查 Worker |
| `tests/` | 业务、UI、更新、发布和 Native AOT 回归测试 |
| `scripts/` | 构建、发布、检查和诊断脚本 |
| `deploy/` | Linux、Nginx、systemd、Docker 和配置示例 |
| `docs/` | 面向维护者的架构、更新和发布文档 |

### 桌面端分层与扩展

桌面端按 MVVM 和用例分层，状态由对应功能持有，跨功能交互由 Shell 协调：

| 层级 | 位置与职责 |
| --- | --- |
| 视图 | `Features/*/Views`、`Shell/Views`：XAML、输入、布局与窗口显示 |
| 功能状态 | `Features/*/ViewModels`：端口列表与操作、进程详情、设置、内核诊断和更新各自维护状态 |
| Shell 协调 | `Shell/DesktopCoordinator`：导航请求、扫描摘要与徽章联动、更新入口、托盘及 HUD 操作；只借用功能模型 |
| 应用用例 | `Application`：工作区会话、操作流程、确认身份、操作互斥、任务排空和配置协调；通过能力接口访问外部环境 |
| 能力实现 | `Adapters`、`Presentation`、`Hosting`：系统操作、UI 调度、剪贴板、主题字体及窗口/托盘宿主 |
| 装配与生命周期 | `Bootstrap`：显式创建共享服务和页面，统一启动、取消、排空与释放 |

`PortsViewModel` 负责端口筛选、选择、操作状态和进程详情联动。`DesktopCoordinator` 处理跨功能的诊断、管理员重启和反馈请求，导航负责激活或停用页面。

内置页面由 `DesktopRuntime` 创建和释放，工具注册标记 `OwnsPage: false`，未访问的设置页、诊断页也会解绑。扩展工具通过 `ApplicationComposition.CreateToolCatalog` 注册稳定 ID 与显式 VM 工厂，并在 `ViewLocator.cs` 添加视图映射；默认由 Shell 释放已创建的扩展页面，离开页面时调用 `IToolPageLifecycle.Deactivate`。

工具使用静态注册、显式视图映射和编译绑定，兼容 Native AOT。回归入口覆盖桌面依赖方向、页面资源释放、请求路由和停止后的入口保护。 [架构检查](tests/PortKiller.Regression/ArchitectureChecks.cs) · [Shell 协调检查](tests/PortKiller.Regression/DesktopCoordinatorChecks.cs)

```powershell
dotnet run --project tests/PortKiller.Regression/PortKiller.Regression.csproj -- --mock-only

dotnet run --project tests/PortKiller.Regression/PortKiller.Regression.csproj -- --mock-ui-only .local/artifacts/mock-ui
```

### 桌面性能设计

- **启动与切页**在首帧前恢复主题、字号、列宽和窗口尺寸。设置页和内核诊断页的视图在首次访问时创建。
- **列表渲染**复用可见行容器，区分列宽变化与列布局变更。共享按钮主题与颜色资源减少高频样式匹配。
- **端口采集**在快照未变化时复用工作区数据，减少 UI 刷新和后台查询。进程路径查询复用缓冲区，常见回环和通配地址使用快速格式化路径。
- **字体枚举**通过 Skia 探测系统字体，探测完成后释放临时对象。

## 自动更新设计

桌面端使用内置的稳定更新源和公钥。客户端先验证签名清单，再校验包大小、SHA-256、文件集合和 PE 版本；下载和安装不会覆盖用户配置。更新流程具备以下保护：

- SSE 实时通知与定时轮询互为兜底，后台检查失败不会阻塞主界面。
- 下载支持暂停、续传、超时和失败恢复。
- 安装前保留必要的回滚材料，启动健康检查确认成功后再清理。
- 旧版文本回执和新版结构化回执均可识别，历史安装器可以连续升级。
- 下载包、临时目录、备份和 Worker 副本在成功后清理；占用文件会延迟到下一次启动处理。

完整协议、密钥准备、服务器部署、恢复和验收步骤见 [`docs/AUTO-UPDATE.md`](docs/AUTO-UPDATE.md)。

## 发布与验证

正式发布前应在 Windows 上完成完整验收，不能只修改版本号。常用入口如下：

```powershell
# 完整桌面更新、真实 AOT 安装/恢复和历史版本兼容验收
pwsh -File scripts/build/Test-UpdatePipeline.ps1 `
  -VcVarsAllPath 'C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvarsall.bat'

# 发布前检查源码范围、契约、部署模板和服务端包
pwsh -File scripts/checks/Test-ReleaseReadiness.ps1
```

制作签名 AOT 更新包时，签名私钥必须位于仓库之外的受控路径：

```powershell
pwsh -File scripts/release/Publish-Update.ps1 -PrepareOnly `
  -Version 0.1.3 `
  -PublicBaseUrl https://xiaoxiongupdate.duckdns.org/stable/ `
  -SigningKeyPath C:/private/update-private.pem `
  -PublicKeyPath C:/private/update-public.pem `
  -ReleaseNotesPath deploy/examples/release-notes.txt `
  -VcVarsAllPath 'C:/Program Files/Microsoft Visual Studio/2022/Professional/VC/Auxiliary/Build/vcvarsall.bat'
```

不要将签名私钥、服务器凭据、数据库、真实配置、发布 ZIP 或本地验证日志提交到 Git。GitHub Release 只发布经过校验的公开 ZIP 和对应说明。

## 文档

- [`docs/AUTO-UPDATE.md`](docs/AUTO-UPDATE.md)：更新协议、发布、恢复、服务器和验收流程。
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)：模块边界、数据流、UI 和 Native AOT 约束。
- [`docs/RELEASE-NOTES.txt`](docs/RELEASE-NOTES.txt)：当前发布说明源文件。
- [`deploy/`](deploy/)：Linux、Docker、Nginx、systemd 和公开配置示例。

## 隐私与安全

桌面端从 Windows 网络表读取端口和进程数据，并通过命名管道查询本机 Docker Engine。更新检查读取公开清单，端口列表、进程详情和用户配置保留在本机。

配置 `ClientReportUrl` 时，客户端通过 HTTPS 登记安装实例并上报软件版本、计算机名和更新结果。外部更新配置中将 `ClientReportUrl` 显式设为空即可关闭上报。 [更新与安装上报说明](docs/AUTO-UPDATE.md)

管理后台独立部署，生产环境使用 HTTPS、受限服务账号、MFA 和受控的签名密钥。

发现安全问题时，请不要在公开 Issue 中粘贴密钥、令牌、服务器地址或用户数据。请先通过 GitHub 私下联系维护者，并提供可复现步骤、受影响版本和必要的最小日志。

## 参与贡献

欢迎提交 Issue、改进文档和 Pull Request。提交前请：

1. 保持改动聚焦，并说明用户可观察到的行为变化。
2. 运行与改动相关的构建和回归脚本。
3. 不提交 `.local/`、发布包、私钥、数据库、日志和个人路径。
4. 涉及更新协议或安装器回执时，保留已有历史基线并补充兼容测试。

## 许可证

当前仓库未附带 `LICENSE` 文件，也未声明可自由再分发的开源许可证。代码的使用、分发和二次开发请先联系项目作者确认授权范围。
