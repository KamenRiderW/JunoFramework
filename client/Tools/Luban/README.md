# Luban（表格转换工具）

（表格配置）用的配表工具，固定版本，不跟着上游升级。用法和规矩见 `docs/modules/tables-text-and-localization.md`；平时用 Unity 菜单 `JunoFramework/资源/转换表格`，不直接跑它。

- 版本：**Luban 5.1.0**（2026-09-10 发布）。来源：<https://github.com/focus-creative-games/luban/releases/tag/v5.1.0> 的 `Luban.7z`（SHA-256 `bac9a1b8d69cfeaa7ef1d8c67b34a007324d1cd158e0b14294521b3879ba5213`），解开后去掉了 `.pdb`（`.gitignore` 本来就不收）。许可证 MIT，见同目录 `LICENSE`。
- 运行要 **.NET 8**（SDK 或运行时；本机装的是 SDK 8.0.425，`winget install Microsoft.DotNet.SDK.8`）。
- 和它配套的 Unity 运行时包 `com.code-philosophy.luban` 固定 v1.2.0（`Packages/manifest.json`）。
- **升级 Luban** = 这个目录、运行时包、`Tables/Templates/`（我们改过的三个生成模板，对照新版的 `Templates/cs-bin/` 重新改）、生成的代码和数据一起换。运行时库和生成的代码在安装包里，所以升级要发新版本。
