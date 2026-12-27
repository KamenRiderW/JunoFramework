# 服务器生产部署边界与上线清单

`server/` 是本机开发与测包用的配套游戏服务器**参考实现**：它把账号、玩家数据、成长、每日签到、WebSocket 长连接、请求去重、SDK 账号接口与服务器单元测试跑在一套易读、易改的代码里，方便开发和联调，**不是已经加固好的生产服务器**。这份文档只说明当前实现的边界、上线前需要由部署方补齐的能力清单与可观测性扩展点，不在本仓库里实现生产化能力；接口与日常用法见 [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)，模块位置见 [server-implementation.md](modules/server-implementation.md)，协议与服务器取舍见 [protocol-tables-and-server.md](decisions/protocol-tables-and-server.md)。

## 1. 当前实现的边界

### 1.1 已经具备的

- 宿主 `server/src/JunoFramework.Server/`：基于 Kestrel 的 WebSocket 端点 `/ws`、健康检查 `/health`、SDK 账号接口 `/sdk/*`、连接管理、一个逻辑线程调度、配置、日志与 SQLite 存储。
- 业务核心 `server/src/JunoFramework.Server.Logic/`：会话、握手、令牌、心跳超时、断线恢复、请求去重与回复回放、玩家、登录、成长、每日签到与自带账号 SDK；纯 C#，不直接碰网络、线程与数据库。
- 共用代码 `server/src/JunoFramework.Shared/` 与 `server/shared/`：从客户端同步的协议生成代码、共用规则与表格导出；`JunoFramework.Shared` 编译时按 `server/shared/MANIFEST.txt` 核对，手改会编译失败。
- 存档消息：`server/src/JunoFramework.Server.Logic/` 下的 `.proto` 与生成的 C# 代码；`JunoFramework.Server.Logic` 编译时按 `server/src/JunoFramework.Server.Logic/SAVES_MANIFEST.txt` 核对，手改会编译失败。
- 业务时间与换天：`DayTimeZoneMinutes` 与 `DayStartHour` 可配，到点由服务器给在线玩家推全量，不在到期时改存档；开发指令只在开发模式生效。
- 外部结果等待：SDK 登录等需要外部验证的请求用两段式 `RequestContext.ReplyAfter` 处理，不阻塞逻辑线程；等待有超时。
- 单元测试：`server/tests/JunoFramework.Server.Tests/` 用假连接、手动时钟、内存存储与临时 SQLite 文件覆盖握手、令牌、去重、模块、存档迁移、SDK 账号、外部等待与业务时间。

### 1.2 没有具备的（生产前必须补齐或明确接受）

| 方面 | 当前情况 | 生产风险 |
|---|---|---|
| 传输加密 | 默认监听 `http://127.0.0.1:59339`，客户端用明文 `ws://` 连接；没有内置 TLS 终端 | 直接暴露到公网会明文传输会话与数据；必须由反向代理或负载均衡终止 HTTPS/WSS |
| 认证与暴力破解防护 | 账号密码登录与 `/sdk/*` 没有登录限流、失败锁定或验证码；`/sdk/register` 的 `name_taken` 可试探账号名是否存在 | 可被爆破、撞库与账号枚举 |
| 令牌与账号安全 | SDK 长期令牌明文保存在设备上；刷新时旧令牌立即作废、没有宽限期；令牌/票据在数据库里只存 SHA-256 哈希；正式配置必须显式配置令牌签名密钥 | 设备被攻破时令牌可被读取；刷新丢包时需要重新登录 |
| 存储 | 使用 SQLite 文件（`players.db`、`sdk_accounts.db`）；单进程，逻辑线程上同步读写数据库与日志 | 无法支撑多实例写入、高并发与容灾；需要换成生产数据库并做事务、迁移、备份与恢复 |
| 限流与防滥用 | 业务协议消息上限 1 MB；每会话未回复请求数受 `ReplyCacheSize` 限制；没有入口限流、IP 限流、连接数配额、WAF 或 DDoS 防护 | 恶意连接或请求可耗尽资源 |
| 备份与恢复 | 代码没有自动备份（只有旧库结构升级前的本地备份）；`Data/` 与 `Logs/` 不进版本库 | 误删、磁盘故障或升级失败会丢数据 |
| 高可用与发布 | 单个逻辑线程、单实例、没有共享会话存储、没有不停服更新或滚动发布；停服时给在线玩家发维护踢下线 | 无法无缝扩容与无停机发布 |
| 监控与告警 | 只有控制台与按天文件日志、逻辑线程/存储/写日志卡顿警告；没有指标采集、分布式追踪、告警与日志集中收集 | 故障不可见、定位慢 |
| 生产发布工具 | 没有真实 CDN 上传工具、生产数据库、发布合并自动化；补丁合并与签名审计需要部署方按流程执行 | 容易漏文件、错序发布或漏签 |
| 安全与合规 | 没有账号删除/导出线上流程、隐私政策、数据保留策略、商店合规清单；防作弊只有成绩范围检查与对局编号去重；场景玩法逻辑不在本仓库范围 | 合规与安全责任由部署方承担 |

## 2. 上线前检查清单

下面按主题列出上线前至少要做完的事项。每项都应结合部署环境的实际架构落地并做一次演练；本仓库不提供这些能力的实现。

### 2.1 网络与 TLS

- 在反向代理/负载均衡层终止 HTTPS 与 WSS，后端只在内网监听，不要把 `GameServer` 端口暴露到公网。
- 配置并自动续期证书；为 WSS 保留 WebSocket 升级所需的头与足够长的空闲超时（客户端每十秒发一次心跳，心跳超时默认 30 秒）。
- 限制 `/health` 只给内部健康检查访问，或至少不要暴露内部细节；对 `/sdk/*` 与 `/ws` 分开做访问控制与限流。
- 接入 WAF/DDoS 防护、防火墙安全组与最小权限网络；如果服务器与客户端分域，确认跨域/CORS 需求（当前 `/sdk/*` 与 `/ws` 未内置 CORS 策略）。
- 为 `serve_webgl.py` 这类开发期资源服务器划定边界；生产内容由 CDN 提供（见 [release-signing.md](release-signing.md)）。

### 2.2 认证、密钥与配置

- 正式配置必须设置 `GameServer:TokenKey`（base64，至少 32 字节），从密钥管理服务或环境变量注入，不写进仓库与镜像；轮换时评估在线会话的影响。
- 确认 `GameServer:DevMode` 为 `false`（正式配置默认就是 `false`，生产环境不要使用 `appsettings.Development.json`）；开发指令在正式配置下不生效。
- 不要在生产启用假 SDK 渠道（`fake`）；使用真实渠道时实现 `ISdkTokenVerifier`，把渠道服务器地址、密钥放在宿主配置或密钥管理里，不写死、不写进日志。
- 为登录与控制面补充限流、账号锁定、验证码/风控、登录审计与异常报警；对 `/sdk/register`、`/sdk/login`、`/sdk/refresh`、`/sdk/logout` 做同样防护。
- 评估 SDK 令牌在设备上的存储（当前是明文）与刷新无宽限期的问题；必要时在渠道 SDK 或服务端协议层补充刷新宽限或设备绑定。
- 不打印密码、令牌、票据或渠道凭证到日志；现有代码对登录失败只打原因，不打印凭证，部署后继续核对日志收集体。
- 服务器、客户端协议与表格版本一起发布；协议版本不一致会拒绝握手，表格版本不一致只警告但应避免长期漂移。

### 2.3 数据与存储

- 选用生产数据库（例如 PostgreSQL 或 MySQL 等），实现 `IPlayerStore` 与 `ISdkAccountStore` 的对应适配，替换 `SqlitePlayerStore` 与 `SqliteSdkAccountStore`，并保留事务、回滚与只写变化模块的语义。
- 制定数据库迁移方案与版本核对：当前 `players.db` 与 `sdk_accounts.db` 用 `PRAGMA user_version` 管理结构版本（当前为 2），旧版本会先备份再迁移；生产数据库要有自己的迁移工具与回滚预案。
- 确定连接池、超时、重试与慢查询告警；不要把数据库操作放到逻辑线程之外绕过业务核心的顺序保证（业务核心通过存储接口同步调用，换存储实现时保持事务语义）。
- 备份与恢复：自动备份玩家库与 SDK 账号库、异地保存、加密与访问控制，定期做恢复演练，明确 RPO/RTO；清库、清账号的操作必须有审批与二次确认。
- 账号生命周期：按隐私与合规要求提供账号删除/导出与数据保留策略；当前只有开发指令 `delete-account`、`delete-sdk-account`，不是面向用户的生产流程。
- 评估数据隔离与租户/分区需求；数据库升级、备份文件与日志目录不要提交到版本库。

### 2.4 限流、容量与稳定性

- 在网关或应用层按 IP、账号、会话设置连接数、请求速率、消息大小（协议已有 1 MB 上限）与并发请求上限；配置超时与队列上限。
- 关注 `ReplyCacheSize`（默认 64）与外部等待时限（默认 5 秒，应小于客户端请求时限与登录时限）：同一会话未回复请求过多时行为要可接受。
- 逻辑线程模型是单线程顺序处理；宿主已把网络、线程、存储留在接口后面。要做多实例时，必须解决会话归属、逻辑线程的全局顺序、共享存储与在线状态同步，不能简单地把同一个 SQLite 文件挂到多个实例上。
- 做容量评估与压力测试：登录风暴、心跳与重连风暴、全服换天推送、外部验证慢/超时、大榜单或批量推送（当前换天全量推送不分批）。
- 准备故障演练：数据库不可用、逻辑线程卡顿（慢操作警告阈值默认 500 毫秒）、网络中断、进程崩溃重启、外部渠道超时与重试、磁盘写满。

### 2.5 部署与发布

- 使用进程守护/容器编排与健康检查（`/health` 返回 `ok` 可作为基础探针，生产可增加更细的就绪检查）；配置资源限制与日志轮转。
- 配置环境分离（开发/测试/预发/生产）、独立数据库与密钥；生产环境关闭开发入口与诊断细节。
- 规划滚动/蓝绿发布与回滚：当前服务器停服时会先给在线客户端发“服务器维护”踢下线；不能做到零停机时，至少准备好维护窗口、公告与回滚方案。
- 发布流程：客户端与服务器协议、表格、内容版本一起发布；远程内容按 [release-signing.md](release-signing.md) 的顺序签名、审计、上传（索引与 `.sig` 在前、`release.json` 指针最后）；`signing-ledger.jsonl` 与构建清单不上传 CDN。
- 规划真实 CDN、域名、证书、对象存储与上传流水线；本仓库没有生产 CDN 上传工具，补丁合并需要部署方按流程完成并重新 `audit`。

### 2.6 可观测性

- 日志：现有日志分控制台与按天的 `Logs/server-*.log`，常见标签有 `[Server]`、`[Net]`、`[Login]`、`[Growth]`、`[DailyReward]`、`[Dev]`、`[Time]`、`[Logic]`、`[Store]`、`[Log]`、`[Sdk]`；部署后把日志集中收集，设置保留期、脱敏与检索，不要把日志目录放在本地磁盘就结束。
- 指标：至少采集活跃连接数、会话数、握手/登录成功与失败数、按类型请求延迟与队列长度、逻辑线程延迟/卡顿警告次数、数据库操作耗时与错误率、外部等待超时数、进程内存/CPU/磁盘/句柄、换天推送耗时与失败数。
- 链路与关联：为每条请求/连接分配可关联的请求编号与会话编号（协议里已有请求编号），在日志与指标里保留；外部调用记录耗时与结果分类，不记录凭证。
- 告警：对错误率、登录失败突增、逻辑线程卡顿、数据库不可用、磁盘空间不足、证书到期、备份失败设置告警与值班方式；准备故障排查手册与升级/回滚步骤。
- 隐私：监控与日志收集遵守最小必要原则，不采集密码、令牌、票据、渠道凭证与不必要的个人信息。

### 2.7 上线前验证

- 冒烟：服务器单元测试全部通过（`dotnet test tests/JunoFramework.Server.Tests`），客户端在开发模式服务器上跑通登录、网络、成长、每日签到与 SDK 组。
- 安全验证：至少做一次授权范围内的渗透/配置复核，确认 TLS、访问控制、限流、错误信息不泄露敏感信息、秘钥不在仓库与日志中。
- 故障演练与恢复：备份恢复、数据库故障、慢外部依赖、网络抖动、重连与去重、维护踢下线；记录结果并修正监控与手册。
- 容量验证：按预估在线人数做压测与换天推送测试，核对数据库与逻辑线程余量；准备扩容与降级方案。

## 3. 可观测性与生产化扩展点

当前代码为扩展留出了位置，下面的修改属于部署方或后续任务，不在本仓库实现：

| 扩展点 | 位置 | 说明 |
|---|---|---|
| 配置覆盖 | `server/src/JunoFramework.Server/appsettings.json`、`appsettings.Development.json` 与 `server/src/JunoFramework.Server/Hosting/GameServerOptions.cs` | 所有 `GameServer:*` 配置项可用环境变量或命令行覆盖；上线新增配置应放入独立配置文件或密钥管理，不提交敏感值 |
| 业务日志 | `ILogicLog`、`LogicLog`、`FileLoggerProvider` | 业务核心只依赖日志接口；可以替换为结构化日志并接入集中收集，保留标签与慢操作警告 |
| 宿主日志与指标 | `server/src/JunoFramework.Server/Program.cs`（ASP.NET Core 管道） | 可接入 OpenTelemetry、健康检查中间件、指标导出与追踪；注意不要把业务逻辑移出逻辑线程 |
| 健康检查 | `Program.cs` 的 `/health` 与 `appsettings.json` 的 `Urls` | 可扩展为就绪/存活探针，检查数据库连通性与关键依赖，但不要把内部细节暴露给公网 |
| 存储替换 | `IPlayerStore`、`ISdkAccountStore` 与 `Hosting/SqlitePlayerStore.cs`、`SqliteSdkAccountStore.cs` | 生产数据库实现这两个接口并保持事务、回滚、只写变化模块、迁移保护与版本检查语义 |
| 外部验证器 | `ISdkTokenVerifier`、`ServerModules` 的 `sdkVerifiers`、`RequestContext.ReplyAfter` | 真实渠道验证器放宿主，异步调用不阻塞逻辑线程；注意超时、重试与幂等（按订单号去重） |
| 业务模块 | `server/src/JunoFramework.Server.Logic/` 各模块目录与 `ServerModules.cs` | 新模块在构造函数登记 `logic.Handle<T>`、开发指令与存档消息；生产模块同样要补单元测试与容量检查 |
| 开发指令 | `logic.HandleDev(...)`（只在开发模式生效） | 不得把开发/调试指令当作生产管理接口；生产运维操作另做受控工具与审计 |
| 客户端同步 | `server/tools/sync-from-client.cs`、`server/shared/MANIFEST.txt`、`server/src/JunoFramework.Server.Logic/SAVES_MANIFEST.txt` | 协议、共用规则、表格与存档消息的单一来源是客户端工程；生产发布前确认同步检查通过（`JunoFramework.Shared` 与 `JunoFramework.Server.Logic` 分别核对各自清单） |
| 日志与数据目录 | `GameServer:LogFolder`、`GameServer:DataFolder`、`GameServer:SlowWarnMs` | 指向持久卷或集中存储；日志按天滚动，需配置外部轮转与保留策略 |
| 域名/证书/CDN | 不包含在仓库内 | 由反向代理、负载均衡、对象存储与 CDN 负责；内容签名与上传顺序见 [release-signing.md](release-signing.md) |

## 4. 明确不在本仓库范围的事项

- 在 `server/` 里实现 TLS、限流、备份、监控、告警、生产数据库与多实例：不在本仓库实现，只保留边界与扩展点。
- 搭持续集成、发布流水线与真实 CDN 上传工具：不在本仓库实现。
- 商店合规（AAB、隐私政策、账号删除线上流程、渠道 SDK 上架审核）与 iOS 支持：不在本仓库范围，见 [platforms.md](platforms.md)。
- 场景玩法逻辑与完整防作弊：服务器只提供账号与在线数据，防作弊只有成绩范围检查与对局编号去重。

## 5. 相关文档

- [server/README.md](../server/README.md) 与 [server/SERVER_GUIDE.md](../server/SERVER_GUIDE.md)：服务器结构、配置、日志、开发指令与 SDK 账号接口。
- [server-implementation.md](modules/server-implementation.md)：服务器模块职责、目录与扩展步骤。
- [protocol-tables-and-server.md](decisions/protocol-tables-and-server.md)：协议、表格与服务器的取舍及可复现步骤。
- [release-signing.md](release-signing.md)：生产密钥、签名、审计与上传顺序。
- [platforms.md](platforms.md)：平台与原生插件边界。
- [SECURITY.md](../SECURITY.md)：漏洞私密报告渠道与安全限制说明。
