# 许可说明（白话版）

这份文档用日常语言说明本仓库自有代码与第三方组件、素材的许可情况，帮助你判断能不能商用、要不要保留声明、再分发时要带哪些文件。它不是法律意见；遇到需要精确判断的场合，以仓库根目录的 [LICENSE](../LICENSE)、[THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md) 以及各组件随附的许可证原文为准。本文件不改动这些原文。

## 1. 本仓库自有代码：MIT 许可

仓库根目录的 `LICENSE` 是 MIT 许可证，版权行为 `Copyright (c) 2026 王琦`。简单说：

- **可以做的**：使用、复制、修改、合并、发布、分发、再许可、销售本软件及其副本；可以用于个人项目、商业项目、闭源项目，也可以把修改后的版本再发布。
- **需要做到的**：在所有副本或软件的重要部分里保留版权声明与许可声明（通常就是保留根目录的 `LICENSE` 文件或其全文）。
- **不提供的**：软件按“原样”提供，不附带任何明示或默示担保；作者或版权持有人不对使用本软件造成的损失负责。

这套许可只覆盖本仓库里由项目作者编写的代码与文档；第三方组件、素材、字体与工具遵循各自许可证（见下文），不能把 MIT 当成所有文件的统一许可。MIT 的文字比较短，核心就是两件事：保留版权与许可声明，以及接受“不提供担保”；它不限制你把框架用于商业项目、闭源项目或再发布修改版，也不会要求你把修改后的代码公开。需要特别注意的是，文档里引用的 Unity 包、第三方字体、素材与工具并不是项目作者的原创内容，它们各自的使用条件可能比 MIT 更具体，使用前请按对应条目核对。

## 2. 第三方组件与素材一览

各项的完整清单、版本、位置与许可证原文都在 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)，下面按类别概括：

| 类别 | 例子 | 许可证 | 要点 |
|---|---|---|---|
| Unity 包（由 Unity Package Manager 下载或随 Unity 编辑器提供，不随仓库分发） | Addressables、Cinemachine、Input System、URP、TextMeshPro、Timeline、UGUI、Test Framework、Burst、Mathematics、Splines 等 | Unity Companion License | 只能在符合 Unity 许可条款的 Unity 项目中使用；许可证随 Unity 包提供。`com.unity.ide.rider`、`com.unity.ide.visualstudio`、`com.unity.ext.nunit` 为 MIT |
| 通过 `client/Packages/manifest.json` 引用的开源 git 包 | HybridCLR v8.15.0、Luban v1.2.0、UniTask 2.5.10 | MIT | 首次导入时由 Unity 从各自的 GitHub 仓库下载；保留其版权与许可声明 |
| 随仓库/随包分发的第三方文件 | Google.Protobuf 运行时 DLL（BSD-3-Clause）、System.Runtime.CompilerServices.Unsafe DLL（MIT）、TextMeshPro Essential Resources（Unity Companion License） | 各自许可证 | 许可证原文见通知第 4 节与第 3 节；随项目分发时保留通知与原文 |
| 内置工具链 | Luban 表格转换工具（MIT）、protoc 36.2 协议编译器（BSD-3-Clause，仅 Windows 版可执行文件）、JSON/表格等依赖程序集 | MIT / BSD-3-Clause / Apache-2.0 等 | 详见通知第 3 节与第 6.2 节；工具链的第三方程序集随工具目录分发时保留对应许可文件与声明 |
| 字体 | 思源黑体 Source Han Sans SC 2.005（原始可变字体）与由 `client/Tools/make_font.py` 生成的 `JunoFrameworkSans-Boot/Main/CJK.ttf` | SIL Open Font License 1.1 | 生成字体是修改版：按 OFL 要求不称 "Source"（字体内部名改为 `JunoFramework Sans …`），原版权、商标、厂商、设计师与授权说明等记录原样保留；许可证原文在 `client/ArtSource/Fonts/OFL.txt` 与 `client/Assets/Fonts/OFL.txt` |
| 界面与音频素材 | Kenney UI 素材包（8 个）、MELLE FANTASY GUI、Wisedawn Scenes from Oriax、Kenney 声音包（4 个） | CC0 1.0 | 可以自由使用、修改与商用，不要求署名；各 `License.txt` 仍保留在 `client/ArtSource/` 下便于核对 |
| 服务器端 | Luban 读表辅助源码（MIT）；NuGet 还原的 Google.Protobuf（BSD-3-Clause）、Microsoft.Data.Sqlite（MIT）、SQLitePCLRaw 系列（Apache-2.0，内含 SQLite 属公有领域）、xUnit（Apache-2.0）等 | 各自许可证 | 构建时由 NuGet 还原，不随仓库分发；完整清单见通知第 5 节 |
| Roslyn 分析器构建依赖 | Microsoft.CodeAnalysis.*（MIT）、NETStandard.Library（MIT）、Microsoft.NETCore.Platforms（Microsoft .NET Library License）等 | 各自许可证 | 仅开发/构建期使用，不随包分发；清单见通知第 6.1 节 |
| 本机安装的 Python 库（不随仓库分发） | `fonttools`（MIT，字体生成）、`openpyxl`（MIT，文本表编辑） | MIT | 由使用者在本机安装，随附许可证以包内为准 |

## 3. 再分发时要保留什么

如果你把本仓库（或修改后的版本）发给别人、发布到应用商店或作为项目基础继续分发，建议至少做到：

1. 保留根目录的 `LICENSE` 与 `THIRD_PARTY_NOTICES.md`（其中的版权行、许可名称与原文不要删改）。
2. 保留第三方许可证文件：`client/ArtSource/Fonts/OFL.txt`、`client/Assets/Fonts/OFL.txt`、`client/ArtSource/UI/*/License.txt`、`client/ArtSource/Audio/Kenney-*-License.txt`、`client/Tools/Luban/LICENSE`、`client/Tools/protoc/LICENSE`、`server/src/JunoFramework.Server.Logic/ThirdParty/Luban/LICENSE` 等。
3. 不把生成字体改回或命名为保留字体名 "Source"；修改字体时遵守 OFL 对版权、商标与授权说明保留的要求。
4. 不删除或改写第三方文件里的版权与许可声明；CC0 素材不强制署名，但保留原许可文件便于核对来源是好习惯。
5. 新增第三方代码、素材或字体时，记录来源与许可证，并按需要更新 `THIRD_PARTY_NOTICES.md` 与对应许可文件；不要引入与当前许可不兼容的内容。
6. 服务器端 NuGet 包与 Roslyn 构建依赖由 NuGet 在构建时还原，不随仓库分发；发布服务器程序时按各包要求保留其许可证通知（通知已汇总清单与链接）。
7. 如果你把仓库放进自己的项目并改了名称、图标或界面文字，仍然要在发行材料的合适位置保留本仓库与第三方组件的版权与许可声明；使用第三方素材或字体时，不要把别人的作品说成自己的原创，也不要用原作者的名称或商标为自己的产品背书。

如果你只使用本仓库的一部分，例如只取客户端框架或只取服务器参考实现，同样保留该部分用到的许可以及第三方声明；删掉未使用的第三方文件时，也请确认剩余内容不依赖它们、并且没有遗漏仍在分发的第三方组件声明。企业或团队内部使用时，建议把 `LICENSE`、`THIRD_PARTY_NOTICES.md` 与相关许可文件纳入发布检查清单，并在每次升级 Unity、引入新包或更换素材时重新核对一遍，避免随着版本变化出现声明与实物不一致的情况。

## 4. 常见问题

**可以把仓库用在商业项目里吗？** 自有代码是 MIT，可以；第三方组件按各自的许可证执行，例如 Unity 包要遵守 Unity 许可，OFL 字体要遵守 OFL，CC0 素材可以自由使用。

**可以闭源发布自己的游戏或产品吗？** 可以；MIT 不要求开源你的项目，只要求保留版权与许可声明。

**必须把自己的修改贡献回来吗？** 不需要；MIT 不要求回馈，本仓库也不接受外部提交与合并请求（Pull Request）；使用说明与问题反馈见 [CONTRIBUTING.md](../CONTRIBUTING.md)。

**可以改名字或换品牌吗？** 可以；改名或改文案时不要删除第三方版权/商标声明，也不要使用第三方作者的名字做背书。仓库名、公告与产品名的商标权不随代码许可授予。

**可以单独卖字体或素材吗？** 请不要把第三方字体、素材或工具单独拿去售卖；把它们作为项目的一部分使用即可。思源黑体遵循 OFL，修改版不能使用保留字体名 "Source"；CC0 素材可以自由使用，但不要把别人的授权当成自己的原创。

**仓库里的测试账号与口令能用到线上吗？** 不能。冒烟测试使用的账号与口令（`PublicTestAccounts` 等）是公开合成常量，只用于本机开发服务器，不是任何线上服务的默认凭据；上线前必须使用自己的账号体系与密钥。

**内容签名的私钥在仓库里吗？** 不在。仓库只放公钥配置，且模板只有测试公钥；正式发布前配置自己的 `productionKeyId` 并把私钥放在仓库外安全位置，详见 [release-signing.md](release-signing.md)。

**文档里的第三方链接或版本要跟着改吗？** 以 `THIRD_PARTY_NOTICES.md` 与各许可证原文为准；升级依赖时同步更新通知与许可证记录。

## 5. 去哪里看原文

- [LICENSE](../LICENSE)：本仓库自有代码的 MIT 许可原文。
- [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)：全部第三方组件、素材、工具与依赖的许可证名称、位置、原文与链接。
- [CONTRIBUTING.md](../CONTRIBUTING.md)：贡献与使用说明（不接受外部提交）及许可说明。
- [server-production.md](server-production.md) 与 [release-signing.md](release-signing.md)：上线与密钥管理边界。
- [README.md](../README.md) 与 [glossary.md](glossary.md)：仓库结构与术语说明。
