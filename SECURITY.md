# 安全说明

如果你发现了本仓库中的安全问题，请按本文的私密渠道报告，不要在公开 issue 里披露可利用细节、账号数据或未修复的漏洞。本文也说明当前支持范围、开发服务器的安全边界与已知限制。

## 1. 私密报告渠道

- 首选通过代码托管平台提供的私密漏洞报告功能联系维护者（例如 GitHub 的 Private vulnerability reporting / Security Advisories）。如果当前仓库尚未托管在支持该功能的平台上，请通过你获取仓库时维护者给出的私下联系方式联系，不要公开发布。
- 报告中请尽量包含：受影响的组件或文件（例如 `client/` 框架、`server/`、某个内置工具）、版本或提交标识、运行环境（操作系统、Unity 版本、.NET 版本）、复现步骤、影响说明与可能的修复建议；如有必要可附最小复现或日志片段。
- **不要**在报告中发送真实的用户密码、访问令牌、私钥或个人数据；不要访问或修改不属于你的账号与数据；不要对线上服务做拒绝服务或大范围扫描。
- 维护者会在能力范围内确认收到报告、评估影响并准备修复；修复与披露的节奏会与报告者协商，在修复发布前请勿公开细节。维护者不提供固定的响应时限或漏洞赏金。

## 2. 支持范围

| 项 | 当前支持情况 |
|---|---|
| 版本 | 当前公开版本为 `0.1.x`（版本记录见 [CHANGELOG.md](CHANGELOG.md)；仓库不使用单独的 VERSION 文件）。旧版本不提供长期支持或回补承诺 |
| 客户端框架与工具 | `client/Assets/Scripts/` 下的框架代码、`client/Tools/` 下的内置工具与文档 |
| 服务器参考实现 | `server/` 下的本机开发与测包参考实现（见下方边界说明） |
| 不在支持范围 | 第三方 Unity 包、NuGet 包、字体与素材、CDN/域名/证书、商店上架流程、iOS 存根与未验证的平台行为；这些问题请同时报告给对应上游 |
| 平台状态 | Windows、Android、WebGL 的开发与测包有验证记录；iOS 仅有存根、未验证；详见 [docs/platforms.md](docs/platforms.md) |

## 3. 开发服务器没有做生产加固

**请把 `server/` 当作本机开发与测包用的参考实现**，不要在没有加固的情况下直接暴露到公网或当作生产服务：

- 默认只监听本机 `http://127.0.0.1:59339`，客户端使用明文 `ws://` 连接；没有内置 TLS 终端、证书管理与跨域策略。
- 开发模式（`--environment Development`）会开启一组开发指令（拨动业务时间、删除测试账号、加金币、模拟断线、踢下线等），开发模式未配置令牌密钥时会自动生成开发密钥；正式配置不会启动（要求显式配置令牌签名密钥），但仍未实现生产加固。
- 使用 SQLite 文件作为开发存储（`players.db`、`sdk_accounts.db`），单进程、单个逻辑线程，没有自动备份、恢复演练、高可用或多实例能力。
- 账号密码登录与 `/sdk/*` 接口没有限流、失败锁定或防暴力破解；`/sdk/register` 的 `name_taken` 可被用来试探账号名是否存在。
- 自带账号 SDK 的令牌明文保存在设备上；刷新时旧令牌立即作废，没有宽限期；数据库只保存令牌与票据的哈希。
- 没有内置指标、分布式追踪、告警、监控与日志集中收集；日志文件按天写在本机磁盘。
- 防作弊只有成绩范围检查与对局编号去重；场景玩法逻辑不在本仓库范围内。

正式部署前需要补齐的清单见 [docs/server-production.md](docs/server-production.md)。

## 4. 其他已知边界与使用注意

- **测试账号与口令**：冒烟测试使用的账号与口令是测试代码中 `PublicTestAccounts` 等公开合成常量，只用于本机开发服务器，不是任何线上服务的默认凭据。不要把这些值用到真实账号或公网服务器；正式构建不包含开发者面板与测试程序集。
- **内容签名**：仓库只带测试公钥（`testOnly: true`），`productionKeyId` 为空；正式发布前必须生成自己的生产密钥对并把私钥放在仓库外安全位置。私钥不要提交到仓库，不要放进发布根或报告；签名只解决远程内容的来源与完整性，不加密内容、不混淆代码，也不阻止客户端被修改。做法见 [docs/release-signing.md](docs/release-signing.md)。
- **账号 SDK 与渠道**：`client/Assets/Plugins/Android/JunoFrameworkSdk.androidlib/` 与 `server/` 的 `/sdk/*` 是自带渠道的示例实现；接入真实渠道时需要在宿主实现验证器并自行做好渠道侧的鉴权、超时、重试与幂等。iOS 的 `Assets/Plugins/iOS/JunoFrameworkSdk.mm` 只是存根，未编译、未验证。
- **输入与本地存储**：开发者面板、性能工具与测试只在编辑器与开发包中可用；正式包应检查没有把开发入口打进包。游戏内最高分等示例数据保存在本机，不随账号同步。
- **第三方组件**：第三方包、字体与素材的安全问题由其上游负责；本仓库只汇总许可与版本信息（见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 [docs/license.md](docs/license.md)），发现依赖漏洞请及时升级并通知维护者。
- **未验证范围**：iOS、非 Windows 主机、真手柄、部分移动浏览器触屏与 Android 部分返回键路径未验证；这些环境下发现的问题不保证修复时限。

## 5. 加固与部署建议

- 生产环境使用 HTTPS/WSS，由反向代理或负载均衡终止 TLS；只在内网监听服务器端口，限制 `/health` 与 `/sdk/*` 的访问来源。
- 在网关与应用层增加限流、失败锁定、验证码/风控、WAF 与 DDoS 防护；管理正式环境的令牌签名密钥与数据库凭据，使用密钥管理服务而不是把密钥写进配置文件。
- 换用生产数据库并实现备份、恢复演练、迁移与版本检查；多实例部署前先解决会话、逻辑线程与存储一致性。
- 接入结构化日志、指标、追踪与告警；日志中不记录密码、令牌、票据与个人敏感信息。
- 发布前按 [docs/server-production.md](docs/server-production.md) 与 [docs/release-signing.md](docs/release-signing.md) 做一次安全配置复核与发布审计。

## 6. 相关文档

- [docs/server-production.md](docs/server-production.md)：服务器生产部署边界与上线清单。
- [docs/release-signing.md](docs/release-signing.md)：密钥、签名、审计与轮换。
- [docs/platforms.md](docs/platforms.md)：平台与原生插件边界。
- [docs/license.md](docs/license.md) 与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)：许可与第三方组件。
- [CONTRIBUTING.md](CONTRIBUTING.md)：贡献与使用说明、问题反馈与安全渠道。
- [CHANGELOG.md](CHANGELOG.md)：版本变更记录。
