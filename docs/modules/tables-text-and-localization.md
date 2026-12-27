# 表格、文字与多语言

表格、文字与多语言模块把数值配置、界面文字与字体收在同一条转换管线上：策划与文案只改源文件，转换工具生成客户端与服务器共用的代码和数据，运行时由统一入口读取。它与协议、服务器模块共享同一份规则代码，避免客户端与服务器对同一个公式各算一套。整体结构见 [architecture.md](../architecture.md) 第 6 节，取舍见 [protocol-tables-and-server.md](../decisions/protocol-tables-and-server.md)，操作步骤见 [manual.md](../manual.md) 第 3 节。

## 职责

- 用表格描述成批的业务数值与配置，由固定版本的转换工具生成读表代码、客户端数据与服务器导出。
- 统一文本表、文字 key、运行时取字与界面绑定，支持多语言切换、启动阶段文字与字体子集。
- 规定客户端与服务器必须算出一致结果时的整数运算规则，并提供两边共用的测试数据。
- 提供表格、文字与字体相关的出包前检查与正反例工具，避免缺表、缺字、排版溢出与版本不同步。

## 程序集与代码位置

以下路径均相对 `client/`：

| 路径 | 主要内容 |
|---|---|
| `Tables/Datas/` | 表格源文件：`*.xlsx`，包括版本表、文本表与各业务表；`__tables__.xlsx`、`__enums__.xlsx` 为登记表 |
| `Tools/Luban/` | 固定版本的 Luban 转换器，需要 .NET 8 |
| `Tools/edit_text.py` | 文本表命令行编辑工具，依赖 openpyxl，用普通 Python 运行 |
| `Tools/make_font.py` 与 `Tools/font_ui_chars.txt`、`font_extra_chars.txt` | 从思源黑体生成固定字重字体子集与额外字表 |
| `Assets/Scripts/Game/Generated/Tables/` | 生成的读表类型 |
| `Assets/Data/Tables/` | 转换后的客户端表数据 |
| `Assets/Data/Text/BootTexts.json` | 启动阶段使用的文字 |
| `ServerExport/Tables/` | 给服务器使用的读表代码与数据 |
| `Assets/Scripts/Game/Tables/` | `GameTables`、`TableData`、`TableLoad`、`TableLog`、`TableSchema` |
| `Assets/Scripts/Game/Localization/` | `GameText`、`TextKey`、`ITextTable`、`BootTextData` |
| `Assets/Scripts/Shared/Rules/` | `IntMath`、`GrowthMath`、`SharedRuleCases` 等两边共用的规则 |
| `Assets/Scripts/Editor/Pipelines/` | `TableConverter`、`TablePipeline`、`TextTableCache`、`TextTableRules` |
| `Assets/Scripts/Editor/Rules/` | `TableRules`、`UiTextRules` |

## 表格

- 表格源文件放在 `client/Tables/Datas/*.xlsx`，一张表一个工作表；在登记表里登记后，执行菜单 `JunoFramework/资源/转换表格` 即可生成客户端代码、客户端数据与服务器导出。转换前先检查，只写有变化的文件并删除多余的文件；生成物随版本库提交，不要手改。
- 客户端与服务器读同一份表的源文件：客户端读 `Assets/Data/Tables/`，服务器读 `ServerExport/Tables/` 的导出；只给服务器使用的表和字段在表格里标 `s` 分组，这些列或表不会进入客户端包。表格数据在 `Config` 分组，可以随资源热更；表格结构变化会改变生成的读表代码，代码不热更的平台需要出新安装包。
- 数据文件带固定格式的文件头，运行时读表前先比对结构哈希；每张表单独读取，坏一张只影响那一张，找不到条目时打一次日志并返回空值，不抛出异常。转换的机器设置固定，数字解析不跟随系统区域设置。
- 表格版本写在 `Tables/Datas/Version.xlsx`，发新版本时更新。登录请求与回复各带一份版本号，对不上时客户端与服务器各打一条警告，但仍然允许登录，用于提醒两边没有一起发布。
- 客户端与服务器要算出一致结果的数值一律使用整数：小数用万分比或千分比表示，浮点数只用于表现层；有除法的运算先乘后除、中间结果使用 64 位，除法的舍入方向按业务明确选择（向下、向上、向零、四舍五入远离零），统一调用共用规则里的 `IntMath` 与 `GrowthMath`。两边共用的用例写在 `SharedRuleCases` 里，客户端冒烟与服务器单元测试都会跑同一组数据。
- 表格检查入口是 `JunoFramework/检查/表格规矩`，覆盖表结构、字段类型、服务器专用字段、版本表与生成物一致性等问题；转换依赖 .NET 8 与固定版本的 Luban。

## 文字与多语言

- 文本表 `Tables/Datas/Text.xlsx` 按模块分工作表，一种语言占一列；启动阶段要显示的文字随后另存到 `Assets/Data/Text/BootTexts.json` 并随包携带，保证第一次启动和加载界面也能显示中文。其他文字与表格数据一起经转换管线生成并随资源热更。
- 运行时由 `GameText` 与 `TextKey` 取字，界面通过 `UiLocalizedText` 绑定显示；带玩家名、数量等参数的文字使用文本 key 加命名参数，服务端返回给玩家看的提示同样发文本 key 与参数，失败原因发枚举，由客户端换算成文字。开发者面板、日志与调试弹窗不翻译。
- 文本表包含用途列与最大长度列：最大长度按半角字符计算，汉字与全角标点算两个字符，占位符按固定宽度计算；超出最大长度只提醒，排版放不下或被截断则由出包前检查中止构建。界面上的文字一律用文字控件显示，特殊效果通过字体与材质实现，不把字画进图片里；确实需要按语言换图的场景（例如标志、手绘标题）再单独约定目录与命名。
- 首发支持简体中文与英文：第一次启动按系统语言选择，玩家选择过的语言存档。切换语言立即刷新界面文字，不等到下次切场景。新增语言需要给文本表加列、补足字体字形并在语言配置里登记，同时可能需要新的安装包才能覆盖启动阶段文字与随包字体。
- 文本表可以在不打开表格软件的情况下用 `python Tools/edit_text.py Tables/Datas/Text.xlsx ...` 编辑；它依赖 openpyxl，必须用普通 Python 运行，不要加隔离参数。工具整份读写工作簿，遇到公式、图片或图表时会拒绝修改；写入时先写临时文件再替换，中途失败不会破坏原文件。
- 字体由 `python Tools/make_font.py --target main|boot|cjk` 生成，依赖 fonttools：`boot` 为随包启动字体，`main` 为主字体，`cjk` 为中文补充字体（覆盖常用汉字）。新增界面文字后，先执行 `JunoFramework/资源/收集界面用到的字` 更新字表，再生成字体；字体生成只取决于源字体、字表与脚本参数，重复运行结果一致。检查入口是 `JunoFramework/检查/界面文字规矩` 与出包前检查。

## 扩展步骤

1. **改表数据**：编辑 `Tables/Datas/*.xlsx`，执行 `JunoFramework/资源/转换表格`；如果服务器导出有变化，同步服务器并重启服务器；在编辑器里重新运行或重新进入 Play 后验证。未转换时运行时日志会提示表格改过但尚未转换。
2. **加一张表**：新增表格文件，按现有表与模板写表头、字段类型、枚举与检查规则，在登记表中登记；转换后在代码里通过 `GameTables` 读取生成类型，最后跑 `JunoFramework/检查/表格规矩`。新增的只给服务器使用的字段标 `s` 分组。
3. **加或改文字**：编辑文本表或使用 `edit_text.py`，执行表格转换；用菜单收集界面用到的字；按需生成主字体、启动字体或中文补充字体；跑 `JunoFramework/检查/界面文字规矩`。
4. **加一种语言**：给各模块工作表加语言列并填写翻译，补足字形并生成字体，在语言配置中登记；如果有带字的图片需要按语言切换，再增加对应的换图资源；最后在编辑器与目标平台检查排版与溢出。

## 测试与验证

- 冒烟测试中的 Tables、Text、Growth、GrowthLogic、DailyReward、DailyRewardLogic 等组覆盖读表、缺失 key、缺参数、排版溢出、语言切换与服务器计算的业务数值；服务器单元测试包含共用规则与签到、成长模块的数据一致性用例。
- 编辑器检查项包括 `JunoFramework/检查/表格规矩`、`界面文字规矩`、`界面适配规矩` 与 `正式包内容检查（先整理图集）`；对应正反例工具在 `JunoFramework/自检工具/` 下。改动表格、文字或字体后，至少重跑相关检查与冒烟测试。
- 表格与协议、服务器模块的联动验证见 [protocol-tables-and-server.md](../decisions/protocol-tables-and-server.md) 的可复现步骤。

## 性能与限制

- 表格适合放成批的同类数据与数值；引用 Unity 资源或启动前就要使用的配置继续使用 ScriptableObject。表格数据随 `Config` 分组一起加载，改一个数只换这一组的小包。
- 转换工具版本固定、不追新；表格转换与协议转换各自独立，不合并成一套流程。出包时不会自动转换表格或协议，忘记转换会导致检查失败或运行时提示。
- 排版检查只按确定的问题中止构建，看起来是否美观仍需要人工检查；字体只包含字表收集到的字，动态输入的文字依赖中文补充字体与系统字体覆盖范围。新增语言或新字可能改变随包字体与启动场景，需要发新安装包。
- 平台边界与 iOS 未验证等说明见 [platforms.md](../platforms.md)；服务器使用的导出与同步见 [server-implementation.md](server-implementation.md)。
