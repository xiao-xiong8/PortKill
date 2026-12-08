# 当前工程架构

更新日期：2026-10-25。桌面端与管理网站位于同一仓库，应用、构建及部署独立。

更新模块的使用和部署见 [自动更新操作说明](AUTO-UPDATE.md)。协议库、发布工具、通知服务及独立验证项目已落地，正式部署另行执行。实施计划与验证过程记录保存在本地 `.local/docs/`，不随源码分发。

## 项目依赖

```mermaid
flowchart TD
  Desktop[Desktop / Shell / Features] --> Ports[Modules.Ports]
  Desktop --> Windows[Infrastructure.Windows]
  Desktop --> Core
  Desktop --> Updates
  Updates --> UpdateProtocol
  UpdateTool --> UpdateProtocol
  UpdateNotifier --> UpdateProtocol
  UpdateAdminWeb --> UpdateAdminApi
  UpdateAdminApi --> UpdateManagement
  UpdatePublisherWorker --> UpdateManagement
  UpdateManagement --> UpdateProtocol
  UpdateAdminApi --> SQLite
  UpdatePublisherWorker --> SQLite
  UpdatePublisherWorker -->|独立工具进程| UpdateTool
  UpdateRegression --> Updates
  UpdateRegression --> UpdateTool
  UpdateRegression --> UpdateNotifier
  UpdateProbe --> Updates
  Ports --> Windows
  Ports --> Core
  Windows --> Core
  Regression --> Desktop
```

十一个生产项目，其中新增 UpdateManagement、UpdateAdmin.Api 和 UpdatePublisher.Worker。Core、Windows、Ports、Updates、UpdateProtocol、UpdateTool 和 UpdateNotifier 均不引用 Avalonia、CommunityToolkit 或桌面宿主。开发验证包括 Regression、UpdateRegression、UpdateAdmin.Tests 和不随正式版本分发的 UpdateProbe。保留既有公开类型命名空间，将程序集拆分与命名空间改名分开处理。

| 项目 | 当前职责 |
|---|---|
| Core | SystemProtection、ProcessSnapshotItem、ProcessIdentity、ProcessMetadata、名称服务契约、DiagnosticLog、OperationLog |
| Infrastructure.Windows | 公共 NativeMethods/NativeStructs、进程身份与应用名称缓存、权限、提权、单实例、开机启动、系统偏好 |
| Modules.Ports | 纯快照、报告、采集与重置接口、扫描队列、释放复检、进程操作及 HTTP.sys 诊断 |
| Updates | Configuration、Domain、Protocol、Serialization、Application、Persistence、Installation、Diagnostics；HTTP 策略和发布信任状态均封装在此模块 |
| UpdateProtocol | DTO、源生成 JSON、签名/同源/有效期验证和版本包结构验证；客户端与服务端共用 |
| UpdateTool | ZIP/EXE 自检、排他锁、CAS、不可变包、原子清单、回执恢复与公网复检 |
| UpdateNotifier | ASP.NET Core loopback 服务、有效清单监测、有界 SSE 广播及健康信息 |
| UpdateManagement | 管理契约、认证、持久任务、上传封存、发布及下载检查编排、当前版本聚合 |
| UpdateAdmin.Api | 受认证的管理 HTTP 接口、只读正式清单查询及离线运维入口 |
| UpdatePublisher.Worker | 独立领取验证、激活和下载检查任务，调用固定配置的 UpdateTool |
| Desktop | Bootstrap、Shell、Features、Configuration、Presentation、Diagnostics、Assets |

公共进程原生声明进入 Windows；仍与端口复检和连接操作关联的 ProcessManagerService 暂留 Ports。出现第二个实际消费者后再抽取通用操作接口，Windows 不反向依赖 Ports。

## 数据与装配

采集返回无 UI 通知的 PortConnection。Desktop 的 PortConnectionItem 增加勾选、焦点、通知和样式，归并时复用现有显示行，只为新增行转换快照。ProcessTreeNode 与 ProcessTreeNodeViewModel 分开承担数据和 Avalonia.Thickness。

快照暂保留原始 TCP 数值与状态字段，以维持 SetTcpEntry 参数兼容；它们不引用原生结构或 UI 框架，后续可在适配边界后继续隐藏。

Bootstrap/ApplicationComposition 显式装配依赖。PortToolServices 保证刷新和释放复检使用同一 ScanCoordinator；协调器依赖 IPortScanner，释放依赖 ITcpConnectionResetter，现有测试派生类仍可注入。

应用名称与真实进程名独立保存。WindowsProcessMetadataProvider 按 PID + 创建时间关联进程实例，两个后台消费者通过有界通道读取文件描述/产品名称，并按文件路径及时间/大小缓存；进程查询在扫描线程执行，输入和布局不读取进程或文件。每个消费者拥有独立 Session，退出时释放自己的需求；Bootstrap 可注入共享服务，供未来任务管理器复用。名称快照不可变，变化通知按小批次合并，网络指纹不变时也能更新界面。

Desktop/Features/Ports/Services 承担名称关联和筛选排序。生产搜索由单一后台消费者处理，只保留最新请求并校验版本，UI 线程归并显示行；交互期间的后台结构调整继续经过静默闸口。ConnectionRowCache 复用当前网络快照中暂被过滤的显示行，连接退出或创建时间变化时清理；隐藏行解除事件订阅并清除选择，恢复搜索不带回旧选择。

Docker 能力位于 Ports 模块的 `PortKiller.Docker` 命名空间，由 PortToolServices 装配。`DockerEngineClient` 使用本机 Named Pipe 和源生成 JSON，协商 API 1.41—1.51；只读取实际 `NetworkSettings.Ports`，不把 EXPOSE 或进程名称当作容器归属。Engine 身份、完整容器 ID、启动时间、重启次数和映射共同参与操作前复检。连接按请求持有租约，context 切换和查询故障可触发重新发现，不中断已有无限等待的停止请求，也不自动重试修改请求。

`DockerInventoryCoordinator` 独立轮询并发布不可变容器快照，成功后约 2 秒、故障后约 10 秒重查；当前未接入 Engine events。`EndpointOwnershipResolver` 按协议、地址族、地址/作用域及端口匹配，通配覆盖与相等分开处理。原生进程证据冲突、多候选、host/共享网络及 Swarm 等拓扑阻止自动操作。Windows 快照不变时，Docker 变化仍触发名称、详情、过滤、HUD 和动作更新。Docker 发布行有独立来源标记，不伪造 Windows 监听状态或 PID，也不计入宿主网络计数。

`EndpointOwnershipIndex` 为一次关联/计划/核验共享地址索引，按协议、地址族及端口分桶，再匹配完整 IP（保留 IPv6 scope）与通配地址；同容器重叠发布按完整身份去重，同宿主端点复用归属计算。没有发布候选时，原生与平台行仍分别分类。生产快照关联由 `DockerEnrichmentCoordinator` 的单一后台消费者处理，有界通道只保留最新请求，新请求取消旧计算；后台及 UI 提交分别核对版本。原始 Windows 快照保持独立，关联期间保留筛选和强制刷新的意图，列表提交继续遵守交互闸口。

`ContainerStopCoordinator` 冻结整容器范围，复检后调用 `/stop?t=-1`；30 秒为前台提醒时限，不触发 Engine 自动强杀。配置 SIGKILL/KILL 或十进制值为 9 的信号（包括 09、+9、0009）的容器直接进入单独强制确认；所有 kill 请求都要求显式确认并再次核验。默认保留重启策略；可选禁用前由 `RestartPolicyJournal` 原子保存恢复记录，遇到不同旧策略记录会拒绝覆盖。恢复再次校验 Engine、完整 ID 及当前策略。平台进程名仅用于 SystemProtection 的原生终止保护，不能用于证明端口归属。

停止后的核验结合容器退出、Engine 发布、Windows 网络表和对应端点的短暂独占绑定，连续三个稳定样本才报告 Released。其他容器接管、原生端点残留、查询故障分别报告，未自动追杀新持有者。未观察到原 Windows 绑定的 NAT 发布目前缺少 HNS/WinNAT 消失证据，即使绑定探测通过也只报告 Unknown；已确认容器停止的这类结果结束当前容器操作，避免长期阻塞后续目标。桌面适配包含精确端点过滤、容器详情、策略记录选择、整容器影响确认及强制确认，业务停止与匹配保留在 Ports 模块。

桌面批量操作逐项更新累计报告，包含已完成、当前待确认及未执行的容器和混选原生记录。建立停止会话前核验失败会结束当前批次，保留失败原因与完整身份，清除失效确认队列；后续目标需重新选择。已建立会话的观察异常保留继续观察入口，不撤回已发请求或自动重发。策略恢复错误保留独立恢复确认流程。

Program 设置 Core.DiagnosticLog 和 Updates.UpdateLog 的日志出口，底层不再调用 App.WriteLog。更新安装/恢复仍先于 UI、单实例及提权初始化；健康确认仍在原有工作区初始化成功后，未提前到空 Shell 出现时。

## 页面与扩展

PortsView、KernelDiagnosticsView、SettingsView 已提取为独立 UserControl。Shell 保留标题栏、导航、详情、确认弹窗和托盘。部分复杂列表事件仍由页面显式桥接到宿主，以保持现有行为。

Shell 内的系统保护拦截、家族终止、退出确认弹窗共用 `Presentation/Styles/ConfirmationDialogs.axaml`：圆角卡片、主题化描边与阴影、独立标题/正文/操作区和等宽按钮。Shell 负责模态焦点、键盘循环及快捷键隔离；原有 MainViewModel 命令与终止服务继续执行风险、保护进程和重复操作校验。增加同类确认界面时可复用呈现样式，不将业务操作塞进通用弹窗服务。应用更新仍按独立原型采用 `Features/Updates` 下的窗口、ViewModel 和局部主题，重启确认在该窗口内完成。

Updates 功能的 UI 状态来自更新模块的 UpdateSnapshot，不通过中文状态字符串推断阶段。Shell 仅管理窗口生命周期、主操作保护与保存设置后调用安装器；新状态和界面逻辑不扩张 MainViewModel。配置新增 AutoCheckForUpdates，旧配置默认开启。详见 UPDATE-UI-DESIGN.md。

ShellViewModel 根据静态 ToolRegistration 生成导航。现有入口保留 LegacyIndex 兼容映射；新工具用唯一 ID 和显式 ViewFactory，首次选择时创建页面并复用。独立 VM 可通过 IToolPageLifecycle 和 IDisposable 管理资源。

导航选中标题和主图标使用 AccentFg 动态主题资源，数量徽标保留辅助色。端口表新增应用名称列（逻辑 ID 7），原列 ID 0～6 不变；应用名称和进程名分别显示与排序。表头和数据行共享列定义并同步水平偏移，纵向继续使用固定 48px 行高的视口虚拟化。

MainViewModel.* 位于 Shell/Compatibility，仍是已有功能的兼容协调层，尚未全部拆成独立设置、更新和端口 VM。新增工具不得扩张它。没有预建空的未来模块，也未引入动态插件框架。

## 配置及验证

### 管理后台契约边界

管理 API、Publisher Worker 和 UpdateManagement 是独立于桌面的宿主与业务模块；Vue 位于 `src/Web/PortKiller.UpdateAdmin.Web`。管理侧上传、校验和发布状态不复用客户端 UpdateSnapshot。

部署按一台现有服务器设计：Nginx 提供管理网页和更新静态文件，API、Worker 与只读 Notifier 作为独立本机进程运行，SQLite 保存在本机磁盘。Windows 本机执行桌面 AOT 构建和自有 RSA 签名，私钥留在 Windows；本地备份可另存 Windows 机器。软件和发布流程使用免费、自托管组件，费用边界为已有服务器、带宽及域名；商业代码签名证书不是更新验签链的依赖，自有更新签名也不代表 Windows 已信任首装发布者。

服务端交付使用 `scripts/build/Publish-UpdateServer.ps1`，按 `api/`、`worker/`、`notifier/`、`tool/` 和 `web/` 分目录生成 Linux self-contained CoreCLR 产物及静态前端。服务端发布明确关闭 Native AOT；桌面 Native AOT 仍由 Windows 独立入口负责。输出的 `bundle.json` 记录管理后台版本、契约版本、运行时、Git 状态、外部配置要求和文件 SHA-256。DataRoot、Data Protection 密钥、验签配置及发布存储不进入交付包，签名私钥也不进入 Linux。`scripts/checks/Test-AdminBundle.ps1` 在复制到服务器前检查组件、静态入口、私钥/本地配置和 `node_modules` 隔离；实际 Linux 启动、权限和 Nginx 路径由后续 P7 验收。

Ubuntu 安装入口 `deploy/ubuntu/install-update-server.sh` 创建 `portkiller-update-api`、`portkiller-update-worker`、`portkiller-update-notifier` 和 `portkiller-update-monitor` 四个 `nologin` 服务账号。API 与 Worker 通过 `portkiller-admin` 组共享 SQLite、WAL/SHM 和上传暂存区；封存区由 Worker 所有，正式目录由 Worker 和受控旧 SSH 发布组写入，API 和 Notifier 只读，Monitor 只读健康接口和目录容量。`deploy/systemd/` 中的服务单元启用 `ProtectSystem=strict`、`NoNewPrivileges`、固定回环监听及受限读写路径。安装或升级不会自动迁移数据库，需停止 API/Worker 后以 API 服务账号执行 `db migrate`；真实 Linux、权限、Nginx、TLS 和公网路径仍需专用服务器验收。

Nginx 的管理和下载 TLS 模板分别位于 `deploy/nginx/portkiller-admin.conf.example` 与 `deploy/nginx/portkiller-download-tls.conf.example`。管理站点代理 `/api/v1/`、流式上传和受认证管理 SSE，API 错误不回退到 SPA；下载站点只提供签名清单、不可变 ZIP、Range 和只读 UpdateNotifier SSE。旧 HTTP 下载入口继续保留，避免用客户端不接受的重定向破坏已有更新源。模板中的域名、证书和私钥路径必须在服务器上替换，不能提交真实值。

P7-04 的 `deploy/ubuntu/backup-update-server.sh`、`upgrade-update-server.sh` 和 `restore-update-server.sh` 以停机锁协调 API/Worker/Notifier，并暂停 monitor timer，数据库使用 SQLite Online Backup API，文件区使用固定目录清单和 SHA-256 清单。备份包含认证密钥、封存/暂存、正式清单/包、UpdateTool 回执状态及运行配置；恢复先验证摘要，再保留旧目录、恢复数据库并以 Worker 身份 `inspect` 当前发布。服务程序和 systemd 单元通过已验证 bundle 重新部署，不能用数据备份回退程序版本。

P7-05 的 `portkiller-update-monitor.service`/`.timer` 使用独立只读账号和系统 Python，通过回环就绪接口、只读 Notifier、旧下载入口、systemd 状态和有限磁盘信息生成脱敏健康快照。API、Worker、Notifier 和监测器使用 JSON 结构化日志输出到 journald；告警只包含有界 code、severity、component 和固定消息，并另写 `/run/portkiller-update-monitor/status.json`，不记录 Cookie、密码、MFA、认证密钥、签名私钥或响应正文。管理 API/Worker 可独立停机，Nginx 静态分发和只读通知仍保持独立可用；恢复/备份会暂停 timer，防止中间状态被采样。

管理 API 使用 `/api/v1`、camelCase JSON 和字符串枚举；分页统一为 page/pageSize/total/items。错误使用 Problem Details，并附稳定 code 和 correlationId，不返回堆栈或运行目录。`/health/live` 仅提供存活信息，管理接口默认需要认证。

`deploy/contracts/admin-api.v1.json` 由实际 API 导出；前端类型通过 openapi-typescript 生成，构建检查需比较实际契约及已生成类型。新增业务入口随对应功能任务加入契约，不将规划中的接口伪装为已经实现。

管理数据位于独立 DataRoot 中的 SQLite，使用 EF Core 10 迁移、WAL、外键、短写事务和应用并发版本；认证由 ASP.NET Core Identity、持久 Data Protection 和数据库会话共同实现。密码仅进入受限认证阶段，完成 TOTP 及恢复码确认后才获得业务权限。每次请求重新核对账号、安全版本、会话撤销和期限，长连接可调用无跟踪的新鲜会话检查。Viewer/Uploader/Publisher/Administrator 的权限由服务端生成；敏感操作在短写事务内再次验证有效会话、管理员角色及近期强认证。

安全变更与成功审计在同一事务提交；失败和拒绝请求在响应头发出前独立记录。审计只接受有界操作标识、资源 ID、账号 ID、结果、UTC 时间、可信远端地址和关联 ID，不接受请求体、查询串或异常正文。读取要求 audit.read 权限并有分页上限；默认保留 90 天且最多 100000 条，单次清理不超过 500 条。预期认证失败及内部异常均由统一处理器返回安全错误，日志只记录关联 ID 和异常类型。

API/Worker 在运行期持有同一数据根的共享维护锁并检查迁移版本；维护命令持有排他锁，锁探测不生效时拒绝继续。在线备份通过 SQLite BackupDatabase 捕获包含 WAL 已提交写入的一致快照，同时保存认证密钥及摘要。恢复必须停机，先验证暂存副本，再撤销恢复出的全部会话并原子替换数据库，保留替换前的数据库和已有认证密钥。管理数据库恢复不替代公开清单、不可变包及发布回执的一致性核对，完整发布恢复由后续阶段完成。

上传 API 只接受 `application/octet-stream` 的清单包络和 ZIP 两个流，服务端分配随机 StorageId，客户端不可指定文件名或磁盘路径。活动会话按账号及服务总量预留容量；Kestrel 请求体限制依据该会话预留值设置，应用另以固定 64 KiB 缓冲读取实际字节、增量计算 SHA-256 和精确核对长度。单会话文件锁串行接收、完成与取消，失败会删除临时文件；文件和摘要均核对后会话才转成 Uploaded。Worker 领取持久验证任务，将文件封存到自身控制的 archive 目录，严格验签和验包成功后记录 ReadyForApproval。API 不静态公开这些私有文件。

UpdateTool 通过固定路径及 ArgumentList 调用，支持可选 `--json-errors`、schema=1 的 code/message 错误封套。单次确认绑定产物摘要和正式清单基线，Worker 激活前再次核对摘要，工具在原有提交锁内执行 CAS 和原子清单切换。API 只读取正式签名清单，私钥留在 Windows 制作环境。

Windows `Publish-Update.ps1 -PrepareOnly` 在任何服务端查询或交付前返回，只产生独立 ReleaseId 下的签名清单、四文件 ZIP 和制作记录。记录绑定实际 EXE 的文件版本、摘要和 Native AOT PE 特征；网站不接收制作记录代替验签，也不接收签名私钥。旧 SSH/LocalRoot 入口继续可用；Resume 先核对服务端提交事实，已生效时只补下载检查，被网站或其他 CLI 的更新版本取代时拒绝恢复。`Test-ReleaseP5.ps1` 使用真实桌面 AOT、认证 HTTPS API、生产 Worker/工具子进程和客户端更新模块验证闭环，SSH 使用本机真实 OpenSSH 客户端和隔离回环服务；实际 Linux 部署另行验收。

发布执行同时受本地执行锁和数据库租约保护，心跳使用独立 DbContext；租约丢失时取消并终止工具。工具通过可选父进程 PID、启动时间和运行时限防止孤儿进程继续提交，并在服务端提交锁内再次检查。恢复先验证当前清单和实际包、修复回执，再修复数据库；匹配已确认摘要时恢复 ManifestActivated，较新的可信发布使旧任务变为 Superseded，无法核对时保留 Publishing。实际激活才消耗尝试次数，耗尽后仍先核对是否已经提交。原 CLI 不带父进程参数时继续使用原流程和同一提交锁。

下载检查使用独立领取器、执行器、尝试次数和结果字段。状态从 ManifestActivated 进入 PublicVerifying，再进入 Completed 或 ActiveUnverified；检查取消或租约过期后只重新检查，较新正式版本使旧任务成为 Superseded。60 秒租约由独立 DbContext 每 20 秒续租，共用本地发布执行锁。检查前后均通过只读 inspect 核对清单及实际包，检查结果绑定确认时的清单和包摘要，避免长下载期间版本切换导致误报。

`public-check` 只使用部署验签配置中的清单 URL 和签名清单中的同源包 URL，拒绝重定向，限制清单及包大小，严格验签、验包并核对单字节 Range。独立的 1–600 秒总超时默认 300 秒，取消令牌覆盖响应头、响应体及写入；外层进程时限和父进程监视负责终止遗留工具。原任务的检查重试要求发布权限、资源归属、近期 MFA、CSRF 和审计，重复请求幂等，不能传 URL 或转回激活状态。

`GET /api/v1/releases/current` 仅从正式签名清单和管理数据库聚合版本、签名到期状态、历史激活回执摘要及最近下载检查。清单观察时间、回执记录时间和检查完成时间分别返回；查询不联网、不读取或修复 Worker 私有回执文件，历史成功不表示当前公网健康。外部 CLI 发布没有匹配后台任务时，回执和检查均为空。14/7/0 天阈值分别用于到期预警、严重预警和已过期提示；签名结构有效但已过期的清单仍可查询，损坏或无法核对的源返回 503。当前验收使用 Windows 本机 HTTP 服务和隔离签名产物，真实 Linux、Nginx、HTTPS 和公网路径留到 P7–P8。

任务事件统一由 JobEventJournal 在状态变更的同一事务内追加。ReleaseJob.LastEventSequence 独立于保留行，升级迁移从已有 JobEvents 回填；事件号为每任务单调递增的 64 位整数，对外使用含任务 ID 的字符串。事件只接受有界阶段和结果标识，写入失败使状态、事件号和事件一起回滚。按时间索引清理，默认每任务 500 条、全库 100000 条、30 天保留；追加及每小时维护执行清理，读取同时检查逻辑保留期限及连续性。

Worker 发现的产物篡改、发布冲突、失败、激活、下载检查结果及被取代状态同时记录安全审计，使用原发布请求者、任务 ID、有界结果代码和 `job:<任务ID>` 关联 ID。审计与状态及任务事件同事务提交；审计写入失败时保留可恢复任务，已经提交的清单按事实恢复。审计使用独立保留规则，短期任务事件清理不会删除它。`Test-AdminP4.ps1` 将故障覆盖矩阵与实际 TRX 测试结果核对，并执行原有更新回归；独立生产 Worker 进程、真实回环 HTTPS API 与测试工具覆盖进程终止、数据库故障和输出边界。提交点故障只通过测试程序调用正式 ReleaseStore 注入。

`/api/v1/jobs/{id}` 返回 validate/publish 的一致快照，`/events` 使用游标分批补读，`/events/stream` 提供受同源 Cookie 保护的管理 SSE。JobEventQuery 在 SQLite WAL 的短暂延迟读事务内检查新鲜会话、当前角色及任务归属，读取状态、事件水位和至多 100 条事件。无游标或历史缺失时重置到最新快照，SSE 每批至多 32 条。阶段事件携带 SSE ID，普通快照不推进 SSE ID，首次或 reset 快照才把游标定位到当前水位；Last-Event-ID 优先于 URL 的初始游标。快照表示当前状态，历史事件仅供阶段展示。

JobEventStream 每批读取使用独立作用域，网络写入前释放 DbContext 和读事务，以有界数据库补读替代无限广播队列。默认每 500ms 重新检查会话、角色、归属及状态，10s 心跳、5s 批次写时限、600s 连接轮换；每 API 进程最多 100 连接、每账号 5 连接，账号限额覆盖其全部会话。慢写、客户端断开及宿主停止均释放配额；过期、撤销或权限失效发送 closed 并关闭。心跳不刷新 LastSeen；管理 SSE 与独立的公开 UpdateNotifier SSE 分开授权和部署。本阶段可在 Windows 本机 Kestrel 的临时自签名 HTTPS 下验证，真实 Linux/Nginx/生产证书路径留待 P7–P8。

用户 config.json、更新信任配置、注册表键、互斥体、EXE 名称与版本保持兼容。SettingsJsonContext 和 UpdateJsonContext 继续用于 AOT 序列化。

ColumnSettingsMigrator 在读取规范化阶段将 7 项列配置幂等迁移到 8 项，逐字段保留合法列宽、列序和可见性，补入默认显示的应用名称列。异常列宽和重复/越界 ID 分别修复，现有原子保存流程负责持久化。

应用名称独立回归入口支持 `--application-name-ui` 和 `--application-name-probe 秒数 输出路径`；后者不启动托盘、不修改用户设置、不结束用户进程。修改方案和验证记录分别归档在本地 `.local/docs/plans/` 和 `.local/docs/reports/`。

构建与验证入口见根 [README](../README.md)。源码、测试、脚本和部署示例保留原目录；公开文档仅维护本架构说明、自动更新操作说明和发布说明。本地文档、缓存、构建产物、配置和临时文件集中在 `.local/` 并分类存放，整个目录忽略提交。SDK/IDE 管理的 `bin/obj`、`.vs` 等保留默认位置。

构建和验证产物默认写入 `.local/artifacts/`；本地发布配置位于 `.local/config/publisher.local.json`，非敏感示例位于 `deploy/examples/`。历史调查、迁移和验证过程统一归档在 `.local/docs/reports/`，历史结果不代替当前验证。
