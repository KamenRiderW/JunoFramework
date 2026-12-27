# 贡献指南

欢迎为 JunoFramework 提交问题报告、文档修正、测试补充或代码改进。开始之前请先读根目录的 [README.md](README.md)、[docs/getting-started.md](docs/getting-started.md) 与 [docs/manual.md](docs/manual.md)，了解仓库结构、环境要求和日常开发流程。我们特别欢迎这几类贡献：让新读者更容易跑通工程的文档改进与错误表补充、为框架与示例功能补充真实入口的冒烟测试、修复已知问题并附上可复现步骤、以及在各平台上补齐验证并如实说明未验证范围。提出改动前，请先确认你的方案与现有设计方向一致；如果不确定，可以先开 issue 描述问题与想法，再一起确定范围，避免一次做太多或改动与目标无关的文件。

## 1. 开发环境

准备环境与首次导入的详细步骤见 [docs/getting-started.md](docs/getting-started.md)，各平台边界见 [docs/platforms.md](docs/platforms.md)。常用要求：

- Unity **2022.3.62f3**（URP 14.0.12），用 Unity Hub 打开 `client/` 目录（不要打开仓库根目录）；首次导入需要本机 git 并能访问 GitHub，以解析 `client/Packages/manifest.json` 里的 git URL 依赖。
- .NET 10 SDK（服务器与命令行构建工具）与 .NET 8 SDK 或运行时（`client/Tools/Luban` 表格转换）。
- Python 3；表格编辑脚本需要 `openpyxl`（用普通 Python 运行，不要加 `-I`），字体生成需要 `fonttools`。
- 发布签名需要 `openssl` 命令行；协议转换使用 `client/Tools/protoc`（当前只带 Windows 版）。
- 仓库不启用 Git LFS：图片、字体、DLL 等大文件都作为普通文件提交，单个文件请控制在 100 MiB 以下；更大或需要频繁更新的大资源不要直接提交。

## 2. 改动之前

- 先搜索已有的 issue 与改动记录，避免重复工作；较大的功能或框架改动建议先开 issue 说明目标、范围与验收方式，再开始写代码。
- 一次改动只做一件事：把功能、修复、重构、文档更新分开提交，便于审查与回退。
- 遵循仓库现有风格：C# 代码保持现有命名空间、分层与程序集引用约定；界面文字放进 `client/Tables/Datas/Text.xlsx` 并用文本 key 引用；不手改生成代码（`Generated/` 目录由转换工具生成）。
- 涉及协议、共用规则、表格或存档消息时：协议只加字段、不改已有字段编号与类型，删字段写 `reserved`；任何协议改动都要把 `client/Protocol/VERSION` 加一，并与服务器一起发布；表格版本与共用规则按现有约定同步。
- 不要提交私钥、口令、令牌、个人邮箱或本机绝对路径；不要改动第三方许可证原文与 `THIRD_PARTY_NOTICES.md` 中的版权行。
- 不要提交构建与缓存产物：`client/Library/`、`client/Temp/`、`client/Logs/`、`client/Builds/`、`client/ServerData/`、`client/ContentState/*/Default/`、`server/bin/`、`server/obj/`、`server/Logs/`、`server/src/JunoFramework.Server/Data/`、`TestOutput/` 等；`.gitignore` 已经忽略大部分，提交前仍请检查工作区。

## 3. 验证命令

仓库目前没有持续集成配置，请在本地按改动范围执行以下验证，并在合并请求里写明命令与结果：

```bash
# 客户端（在 Unity 里或 client/ 目录下）
# 1) 用 Unity 2022.3.62f3 打开 client/，确认 Console 没有编译错误
# 2) 改了表格/文字：菜单 JunoFramework/资源/转换表格
# 3) 改了协议：菜单 JunoFramework/服务器/转换协议，并执行 JunoFramework/检查/协议规矩
# 4) 从 Assets/Scenes/Boot.unity 按 Play 走通登录 → 主界面 → 成长 / 每日签到 → 打靶
# 5) DEV → Tests & Scenes → Run Smoke Tests，期望汇总为 Smoke tests: ALL OK
# 6) 菜单 JunoFramework/检查/正式包内容检查（先整理图集）以及对应的单项检查
# 7) 改了分析器（client/Tools/Roslyn/）：
python -I Tools/Roslyn/build.py build
python -I Tools/Roslyn/build.py check
# 8) 改了内容签名工具：
python -I Tools/content_sign.py selftest
```

```bash
# 服务器（在 server/ 目录下）
dotnet run tools/sync-from-client.cs              # 同步协议、共用规则与表格导出
dotnet run tools/sync-from-client.cs -- --check   # 只检查是否一致
dotnet test tests/JunoFramework.Server.Tests      # 服务器单元测试
```

说明：冒烟测试会故意触发错误与警告日志，Console 里出现红黄字是正常的，判断通过只看汇总弹框或 `[SmokeTestRunner] SUMMARY` 行；每日签到组默认跳过（需要专用开发服务器并显式开启），具体见 [docs/manual.md](docs/manual.md) 第 2.3 节。改了 UI 请附上编辑器或开发包的截图；改了协议、表格或配置请说明版本是否同步。

## 4. 合并请求范围

- 一个合并请求聚焦一个问题或一个小功能，描述清楚：改了什么、为什么改、怎么验证、有哪些未覆盖或需要人工确认的地方。
- 关联相关 issue；涉及界面或交互时附截图或短录屏；涉及性能时写清测量环境、对比方法与结果（参考 [docs/decisions/performance-and-memory.md](docs/decisions/performance-and-memory.md)）。
- 文档与代码一起更新：新增或修改公开行为时，同步更新 `docs/` 下的对应文档；遵循文档中已有的中文风格与链接规范。
- 不顺手重排无关文件、不修改与本次改动无关的第三方文件、不为了通过检查而关闭规则或删除测试；发现检查本身有问题请单独报告。
- 维护者可能要求拆分较大的合并请求或补充测试与复现步骤；未通过验证或范围过大的改动不会合并。对于只改文档的合并请求，也请确认文档里的路径、菜单名、命令与配置键和当前代码一致，并在本地跑一遍受影响的检查；只改示例内容时说明你已经在编辑器里按文档步骤验证过哪些检查点，遇到无法验证的平台或步骤请明确写出来，不要写成已经通过。

## 5. 贡献许可

除非你明确另行声明，你向本仓库提交的贡献（代码、文档、素材等）都按与本仓库自有代码相同的 MIT 许可证授权，供本项目及使用者按 MIT 条款使用、修改与再分发。提交即表示你确认自己有权按此许可提交该内容；如果你代表雇主或团队提交，请确认已获得相应授权。

如果你要引入第三方代码、素材、字体或工具，请确认其许可证兼容本仓库的 MIT 许可，并在提交里说明来源、版本与许可证；需要时同步更新 `THIRD_PARTY_NOTICES.md` 与对应的许可证文件。不要把没有授权的专有内容、他人的私密信息或与项目无关的生成文件提交进来。

## 6. 报告问题与安全披露

- 普通问题请通过仓库的 issue 跟踪提交，附上：环境（操作系统、Unity 版本、.NET 版本、Python 版本）、复现步骤、期望与实际结果、完整错误文本或日志片段、必要的截图。提交前先查 [docs/getting-started.md](docs/getting-started.md) 的首次导入错误表与 [docs/manual.md](docs/manual.md) 第 9 节。
- 安全相关问题请不要公开开 issue，按 [SECURITY.md](SECURITY.md) 的私密渠道报告。
- 行为与沟通：保持尊重、就事论事；维护者按能力处理，不承诺固定的响应时间或版本支持期限。

## 7. 相关文档

- [README.md](README.md)：仓库简介、环境要求与快速开始。
- [docs/architecture.md](docs/architecture.md)：分层、模块、配置与设计说明。
- [docs/manual.md](docs/manual.md)：日常开发、出包、热更与常见问题。
- [docs/modules/](docs/modules/) 与 [docs/decisions/](docs/decisions/)：各模块说明与关键决策。
- [docs/license.md](docs/license.md)：许可白话说明。
- [SECURITY.md](SECURITY.md)：安全披露渠道与限制。
- [CHANGELOG.md](CHANGELOG.md)：版本变更记录。
