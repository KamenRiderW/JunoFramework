# Third-Party Notices

本仓库包含以下第三方组件与素材。各组件按其许可证分发；本文件汇总许可证名称、位置和需要随附的许可证原文。

## 1. Unity 包（通过 `client/Packages/manifest.json` 与 `client/Packages/packages-lock.json` 由 Unity Package Manager 下载或随 Unity 编辑器提供，不随仓库分发）

### 1.1 Unity Companion License

以下包使用 **Unity Companion License**（随 Unity 包分发或随 Unity 编辑器提供）：

- `com.unity.addressables` 1.22.3
- `com.unity.cinemachine` 3.1.7
- `com.unity.inputsystem` 1.19.0
- `com.unity.nuget.newtonsoft-json` 3.2.1
- `com.unity.render-pipelines.universal` 14.0.12（含传递依赖 `com.unity.render-pipelines.core` 14.0.12、`com.unity.render-pipelines.universal-config` 14.0.10、`com.unity.shadergraph` 14.0.12）
- `com.unity.test-framework` 1.1.33
- `com.unity.textmeshpro` 3.0.7
- `com.unity.timeline` 1.7.7
- `com.unity.ugui` 1.0.0
- `com.unity.burst` 1.8.21
- `com.unity.mathematics` 1.2.6
- `com.unity.scriptablebuildpipeline` 1.21.25
- `com.unity.searcher` 4.9.2
- `com.unity.settings-manager` 2.1.0
- `com.unity.splines` 2.8.0

Unity 内置模块（`com.unity.modules.*`，由 Unity 引擎自带，随 Unity Companion License）：`com.unity.modules.ai`、`com.unity.modules.androidjni`、`com.unity.modules.animation`、`com.unity.modules.assetbundle`、`com.unity.modules.audio`、`com.unity.modules.cloth`、`com.unity.modules.director`、`com.unity.modules.imageconversion`、`com.unity.modules.imgui`、`com.unity.modules.jsonserialize`、`com.unity.modules.particlesystem`、`com.unity.modules.physics`、`com.unity.modules.physics2d`、`com.unity.modules.screencapture`、`com.unity.modules.subsystems`、`com.unity.modules.terrain`、`com.unity.modules.terrainphysics`、`com.unity.modules.tilemap`、`com.unity.modules.ui`、`com.unity.modules.uielements`、`com.unity.modules.umbra`、`com.unity.modules.unityanalytics`、`com.unity.modules.unitywebrequest`、`com.unity.modules.unitywebrequestassetbundle`、`com.unity.modules.unitywebrequestaudio`、`com.unity.modules.unitywebrequesttexture`、`com.unity.modules.unitywebrequestwww`、`com.unity.modules.vehicles`、`com.unity.modules.video`、`com.unity.modules.vr`、`com.unity.modules.wind`、`com.unity.modules.xr`。

### 1.2 MIT License

以下 Unity 包使用 **MIT License**：

- `com.unity.ide.rider` 3.0.40（JetBrains Rider Editor；Copyright (c) 2019 Unity Technologies；Copyright (c) 2019 JetBrains s.r.o. All rights reserved.）
- `com.unity.ide.visualstudio` 2.0.22（Copyright (c) 2019 Unity Technologies；Copyright (c) 2019 Microsoft Corporation. All rights reserved.）
- `com.unity.ext.nunit` 1.0.6（Copyright (c) 2018 Charlie Poole, Rob Prouse）

## 2. 通过 `client/Packages/manifest.json` 引用的开源 git 包（MIT）

- `com.code-philosophy.hybridclr` v8.15.0（https://github.com/focus-creative-games/hybridclr_unity；Copyright (c) 2025 Code Philosophy Technology Ltd.）
- `com.code-philosophy.luban` v1.2.0（https://github.com/focus-creative-games/luban_unity；Copyright (c) 2023 Code Philosophy(代码哲学)）
- `com.cysharp.unitask` 2.5.10（https://github.com/Cysharp/UniTask）

## 3. 随仓库/随包分发的第三方文件

| 组件 | 位置 | 许可证 |
|---|---|---|
| Google.Protobuf（C# 运行时 DLL）3.36.2 | `client/Assets/ThirdParty/Protobuf/Google.Protobuf.dll` | BSD-3-Clause（全文见 4.1） |
| System.Runtime.CompilerServices.Unsafe 4.5.3 | `client/Assets/ThirdParty/Protobuf/System.Runtime.CompilerServices.Unsafe.dll` | MIT（全文见 4.2） |
| TextMeshPro Essential Resources | `client/Assets/TextMesh Pro/` | Unity Companion License |
| Luban 5.1.0（表格转换工具） | `client/Tools/Luban/`（`LICENSE`、`README.md`、程序与依赖 DLL） | MIT，见 `client/Tools/Luban/LICENSE`；随附依赖见 6.2 |
| protoc 36.2（协议编译器，Windows 版） | `client/Tools/protoc/`（`LICENSE`、`README.md`、`bin/protoc.exe`、`include/`） | BSD-3-Clause，见 `client/Tools/protoc/LICENSE` |
| 思源黑体 Source Han Sans SC 2.005 | 源文件 `client/ArtSource/Fonts/SourceHanSansSC-VF.ttf`；生成的 `client/Assets/Fonts/JunoFrameworkSans-Main.ttf`、`client/Assets/Fonts/JunoFrameworkSans-CJK.ttf`、`client/Assets/Fonts/JunoFrameworkSans-Boot.ttf` | SIL Open Font License 1.1，见 `client/ArtSource/Fonts/OFL.txt` 与 `client/Assets/Fonts/OFL.txt`（保留字体名 "Source"；生成字体改名，不称 Source） |
| Kenney UI 素材包（UI Pack、Game Icons、Board Game Icons、Input Prompts、Tiny Dungeon、Roguelike/RPG pack、UI Pack Adventure、UI Pack RPG Expansion） | `client/Assets/Textures/UI/`；许可证 `client/ArtSource/UI/Kenney-*/License.txt`（8 个文件） | CC0 1.0 |
| MELLE FANTASY GUI | `client/Assets/Textures/UI/`；许可证 `client/ArtSource/UI/MELLE-Fantasy-GUI/License.txt` | CC0 1.0 |
| Wisedawn Scenes from Oriax | `client/Assets/Textures/UI/`；许可证 `client/ArtSource/UI/Wisedawn-ScenesFromOriax/License.txt` | CC0 1.0 |
| Kenney 声音包（Interface Sounds、Impact Sounds、RPG Audio、Sci-fi Sounds） | `client/Assets/Audio/`；许可证 `client/ArtSource/Audio/Kenney-*-License.txt`（4 个文件） | CC0 1.0 |
| Luban 读表辅助源码（服务器） | `server/src/JunoFramework.Server.Logic/ThirdParty/Luban/`（`LICENSE`、`README.md`、`BeanBase.cs`、`ByteBuf.cs`、`StringUtil.cs`） | MIT，见 `server/src/JunoFramework.Server.Logic/ThirdParty/Luban/LICENSE` |

字体生成说明：`client/Assets/Fonts/JunoFrameworkSans-Main.ttf`、`client/Assets/Fonts/JunoFrameworkSans-CJK.ttf`、`client/Assets/Fonts/JunoFrameworkSans-Boot.ttf` 由 `client/Tools/make_font.py` 从 `client/ArtSource/Fonts/SourceHanSansSC-VF.ttf` 生成（固定 Bold 字重的子集字体；输出取决于源文件、字表与脚本参数，可重复生成）。生成的是修改版字体，按 OFL 要求不称 "Source"：字体内部名改为 `JunoFramework Sans ...`，版权、商标、厂商、设计师、网址和授权说明等 name 记录原样保留（许可原文见 `client/ArtSource/Fonts/OFL.txt` 与 `client/Assets/Fonts/OFL.txt`）。

`client/Tools/Roslyn/` 是项目自己的 Roslyn 分析器工程（第一方；不随包分发到 Player）；构建时通过 NuGet 还原的编译期依赖见 6.1。`client/Assets/Scripts/Analyzers/JunoFramework.Analyzers.dll` 为该项目源码构建的产物；Unity 编辑器提供 `Microsoft.CodeAnalysis` 4.3.1 运行时。

## 4. 许可证原文

### 4.1 Google.Protobuf（BSD-3-Clause）

```
Copyright 2008 Google Inc.  All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

    * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
    * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
    * Neither the name of Google Inc. nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

Code generated by the Protocol Buffer compiler is owned by the owner
of the input file used when generating it.  This code is not
standalone and requires a support library to be linked with it.  This
support library is itself covered by the above license.
```

### 4.2 System.Runtime.CompilerServices.Unsafe（MIT）

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### 4.3 其它许可证文件位置

- SIL Open Font License 1.1：`client/ArtSource/Fonts/OFL.txt`、`client/Assets/Fonts/OFL.txt`
- Luban：`client/Tools/Luban/LICENSE`、`server/src/JunoFramework.Server.Logic/ThirdParty/Luban/LICENSE`
- protoc / Protocol Buffers：`client/Tools/protoc/LICENSE`
- Kenney / MELLE / Wisedawn（CC0）：`client/ArtSource/UI/*/License.txt`、`client/ArtSource/Audio/Kenney-*-License.txt`

## 5. 服务器 NuGet 依赖（直接与传递；构建时由 NuGet 还原，不随仓库分发）

以下依赖由服务器 4 个项目（`JunoFramework.Server`、`JunoFramework.Server.Logic`、`JunoFramework.Shared`、`JunoFramework.Server.Tests`）通过 `PackageReference` 声明或传递引入；版本由 `dotnet list <csproj> package --include-transitive` 枚举。许可证与版权行取自各包 nuspec，许可证全文见对应链接。

| 包 | 版本 | 关系（项目） | 许可证 | 版权行 / 许可证链接 |
|---|---|---|---|---|
| Google.Protobuf | 3.36.2 | 直接（Shared）；传递（Server、Server.Logic、Server.Tests） | BSD-3-Clause | Copyright 2015, Google Inc.；https://licenses.nuget.org/BSD-3-Clause（全文见 4.1） |
| Microsoft.Data.Sqlite | 10.0.12 | 直接（Server）；传递（Server.Tests） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.Data.Sqlite.Core | 10.0.12 | 传递 | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.12 | 传递 | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC；https://licenses.nuget.org/Apache-2.0 |
| SQLitePCLRaw.core | 2.1.12 | 传递 | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC；https://licenses.nuget.org/Apache-2.0 |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.12 | 传递 | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC；https://licenses.nuget.org/Apache-2.0（内含 SQLite，SQLite 本身为公有领域） |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.12 | 传递 | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC；https://licenses.nuget.org/Apache-2.0 |
| Microsoft.NET.Test.Sdk | 17.14.1 | 直接（Server.Tests） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| xunit | 2.9.3 | 直接（Server.Tests） | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| xunit.runner.visualstudio | 3.1.4 | 直接（Server.Tests） | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| Microsoft.CodeCoverage | 17.14.1 | 传递 | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.TestPlatform.ObjectModel | 17.14.1 | 传递 | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.TestPlatform.TestHost | 17.14.1 | 传递 | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Newtonsoft.Json | 13.0.3 | 传递 | MIT | Copyright © James Newton-King 2008；https://licenses.nuget.org/MIT |
| System.Buffers | 4.4.0 | 传递 | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Memory | 4.5.3 | 传递 | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Numerics.Vectors | 4.4.0 | 传递 | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Runtime.CompilerServices.Unsafe | 4.5.2 | 传递 | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| xunit.abstractions | 2.0.3 | 传递 | Apache-2.0 | https://raw.githubusercontent.com/xunit/xunit/master/license.txt |
| xunit.analyzers | 1.18.0 | 传递 | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| xunit.assert | 2.9.3 | 传递 | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| xunit.core | 2.9.3 | 传递 | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| xunit.extensibility.core | 2.9.3 | 传递 | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |
| xunit.extensibility.execution | 2.9.3 | 传递 | Apache-2.0 | Copyright (C) .NET Foundation；https://licenses.nuget.org/Apache-2.0 |

## 6. 开发期构建与工具依赖

### 6.1 Roslyn 分析器构建依赖（NuGet 还原，不随包分发）

`client/Tools/Roslyn/JunoFramework.Analyzers/` 与 `client/Tools/Roslyn/JunoFramework.Analyzers.Verify/` 构建时还原以下 NuGet 包（仅开发/构建期使用）：

| 包 | 版本 | 关系（项目） | 许可证 | 版权行 / 许可证链接 |
|---|---|---|---|---|
| Microsoft.CodeAnalysis.Analyzers | 3.3.4 | 直接（Analyzers） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.CodeAnalysis.Analyzers | 3.3.3 | 传递（Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.CodeAnalysis.CSharp | 4.3.0 | 直接（Analyzers、Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| Microsoft.CodeAnalysis.Common | 4.3.0 | 传递（Analyzers、Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| NETStandard.Library | 2.0.3 | 自动引用（Analyzers） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| Microsoft.NETCore.Platforms | 1.1.0 | 传递（Analyzers） | Microsoft .NET Library License（包内 `dotnet_library_license.txt`） | © Microsoft Corporation. All rights reserved.；包内 `dotnet_library_license.txt` |
| System.Buffers | 4.5.1 | 传递（Analyzers） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Collections.Immutable | 6.0.0 | 传递（Analyzers、Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| System.Memory | 4.5.4 | 传递（Analyzers、Verify） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Numerics.Vectors | 4.4.0 | 传递（Analyzers） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Reflection.Metadata | 5.0.0 | 传递（Analyzers、Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| System.Runtime.CompilerServices.Unsafe | 6.0.0 | 传递（Analyzers、Verify） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |
| System.Text.Encoding.CodePages | 6.0.0 | 传递（Analyzers、Verify） | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| System.Threading.Tasks.Extensions | 4.5.4 | 传递（Analyzers、Verify） | MIT | Copyright (c) .NET Foundation and Contributors（包内 `LICENSE.TXT`） |

### 6.2 内置工具链依赖

- 本机安装的 Python 库（不随仓库分发）：`fonttools`（MIT，供 `client/Tools/make_font.py` 生成界面字体）、`openpyxl`（MIT，供 `client/Tools/edit_text.py` 编辑表格）。
- 随 Luban 5.1.0 发布包放在 `client/Tools/Luban/` 的第三方程序集（版本取自该目录的 `*.deps.json`；MIT 条目适用 4.2 的 MIT 许可正文）：

| 组件 | 版本 | 许可证 | 版权行 / 许可证链接 |
|---|---|---|---|
| CommandLineParser | 2.9.1 | MIT | Copyright (c) 2005 - 2020 Giacomo Stelluti Scala & Contributors；包内 `License.md` |
| ExcelDataReader | 3.7.0 | MIT | https://licenses.nuget.org/MIT |
| Google.Protobuf | 3.29.0 | BSD-3-Clause | Copyright 2015, Google Inc.；https://licenses.nuget.org/BSD-3-Clause（全文见 4.1） |
| MessagePack | 3.1.7 | MIT | © Yoshifumi Kawai and contributors；https://licenses.nuget.org/MIT |
| MessagePack.Annotations | 3.1.7 | MIT | © Yoshifumi Kawai and contributors；https://licenses.nuget.org/MIT |
| Microsoft.NET.StringTools | 17.11.4 | MIT | © Microsoft Corporation. All rights reserved.；https://licenses.nuget.org/MIT |
| NLog | 5.3.4 | BSD-3-Clause | Copyright (c) 2004-2024 NLog Project - https://nlog-project.org/；https://licenses.nuget.org/BSD-3-Clause |
| NeoLua | 1.3.14 | Apache-2.0 | Copyright © 2013-2021；https://github.com/neolithos/neolua/blob/master/LICENSE.md |
| Newtonsoft.Json | 13.0.1 | MIT | Copyright © James Newton-King 2008；https://licenses.nuget.org/MIT |
| Newtonsoft.Json.Bson | 1.0.3 | MIT | Copyright © James Newton-King 2017；https://licenses.nuget.org/MIT |
| Scriban | 7.2.5 | BSD-2-Clause | Alexandre Mutel；https://licenses.nuget.org/BSD-2-Clause |
| Ude.NetStandard | 1.2.0 | MPL-1.1（另可选 GPL-2.0+ / LGPL-2.1+，上游三选一声明） | 上游 README（Mozilla Universal Charset Detector 的 C# 移植）与 `license/MPL-1.1.txt`；AUTHORS 见上游 |
| YamlDotNet.NetCore | 1.0.0 | MIT | Copyright © Antoine Aubry and contributors 2008, 2009, 2010, 2011, 2012, 2013, 2014（程序集内） |
