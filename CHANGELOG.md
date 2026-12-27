# 变更记录

本文件记录公开版本的主要变化。当前公开版本为 `0.1.0`；示例工程 `client/ProjectSettings/ProjectSettings.asset` 里的 `bundleVersion` 为 `0.1.1`（Unity 工程的版本号，用于安装包与内容签名基线），两个号分别标识公开文档版本与示例工程本身，不是两次发布。仓库不使用单独的 `VERSION` 文件，版本记录以本文件的首条为准。后续版本按实际变化在此追加条目，并保持倒序排列。版本号只是公开文档与示例工程的标识，不代表对所有平台、第三方依赖或生产部署作出长期支持承诺；升级前请阅读对应条目的变更说明与相关文档，涉及协议、表格版本与签名配置的变化需要客户端、服务器与发布内容一起处理。

## 0.1.0

首个公开版本：JunoFramework 客户端框架、公共示例层与配套游戏服务器参考实现。

### 框架与功能

- **启动与场景**：固定启动顺序、场景流程与场景入口基类、Loading 与进场景前下载/预加载、更新检查与补丁准备、登录生命周期与退出确认。
- **资源管理与热更**：Addressables 封装、分组与 key/label 约定、对象池、预加载与按需下载、三种分发方式、补丁构建与回退、内容签名与密钥轮换、图集整理与检查。
- **界面系统**：窗口栈、模态与阻塞规则、返回键与暂停键路由、确认框与提示、屏幕适配与安全区、复用列表、本地化文字与字体。
- **网络与登录**：WebSocket + Protobuf、断线重连与请求去重、会话令牌与玩家数据分发、账号密码登录与账号 SDK 接入、共用规则。
- **表格、文字与多语言**：Luban 表格转换与读表代码生成、文本 key 与多语言、文本表命令行编辑工具。
- **输入、相机、渲染与画质**：输入动作与触屏控件、相机适配、画质分档与渲染设置、屏幕模式。
- **音频**：界面音效、三维玩法音效、环境声与音乐的统一入口与导入规则。
- **模块化与构建**：`JunoFrameworkModules.json` 模块/产品配置与解析器、确定性构建计划、产品构建入口、构建前检查、包内容审计、配置夹具与内容预算配置。
- **公共示例层**：登录、主界面、成长、每日签到、TargetPractice（打靶演示）、PlayScene 公共玩法基座与公共玩法窗口。
- **测试与开发工具**：开发者面板、性能观察与测量工具、冒烟测试体系与运行器、编辑器检查与正反例、Roslyn 编译期分析器。
- **服务器参考实现**：.NET 10 游戏服务器（`server/`）：WebSocket `/ws`、健康检查 `/health`、SDK 账号接口 `/sdk/*`、登录、玩家数据、成长、每日签到、开发指令、SQLite 开发存储与单元测试。面向本机开发与测包，不是生产加固版本（见 `docs/server-production.md`）。

### 内置工具链

- `client/Tools/Luban/` 表格转换（需要 .NET 8）。
- `client/Tools/protoc/` 协议转换（36.2，仅 Windows 版可执行文件）。
- `client/Tools/serve_webgl.py`、`perf_log.py`、`content_sign.py`、`make_font.py`、`edit_text.py`、`Roslyn/`。

### 文档

- 根目录：`README.md`、`LICENSE`、`THIRD_PARTY_NOTICES.md`、`CONTRIBUTING.md`、`SECURITY.md`、`CHANGELOG.md`。
- 核心文档：`docs/getting-started.md`、`docs/architecture.md`、`docs/manual.md`、`docs/highlights.md`、`docs/glossary.md`。
- 模块与决策：`docs/modules/` 11 篇、`docs/decisions/` 9 篇。
- 配方与专题：`docs/recipes/replacing-demo.md`、`docs/recipes/adding-smoke-test.md`、`docs/release-signing.md`、`docs/platforms.md`、`docs/server-production.md`、`docs/license.md`。
- 学习手册：`docs/resource-loading-handbook/`（6 节短课、综合复习与速查表）。
- 服务器文档：`server/README.md`、`server/SERVER_GUIDE.md`。

### 已知边界

- 固定使用 Unity 2022.3.62f3 与 URP 14.0.12；不承诺其它 Unity 版本兼容。
- Windows、Android、WebGL 有开发与测包验证记录；iOS 仅有存根、未验证，需要 Mac、Xcode 与真机自行接入。
- `client/Tools/protoc` 只带 Windows 版；其它系统需自行替换为同版本程序。
- `server/` 只面向本机开发与测包，正式部署所需的 TLS、限流、备份、监控、生产数据库与多实例不在本仓库范围内。
- 仓库没有持续集成配置；所有检查与测试需要在本机运行。
- 初始版本只提供中文文档与中文示例文字为主的内容，不提供英文摘要或其它语言翻译。
- 首次导入需要本机 git 与访问 GitHub 的网络；导入完成后可以离线运行。遇到问题先查起步指引的错误表与操作手册常见问题。
