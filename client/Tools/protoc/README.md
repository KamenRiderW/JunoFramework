# protoc（协议转换工具）

Protocol Buffers 编译器，固定版本，不跟着上游升级。把 `Protocol/` 下的 `.proto` 转成 C#；客户端、服务器都用这里转出来的代码（服务器仓库不自己转协议，从客户端仓库同步）。服务器自己的存档消息（各模块存进玩家库的那份）也用它生成：服务器仓库的同步工具调这里的 `bin/protoc.exe`（服务器仓库 `SERVER_GUIDE.md` 第 5 节）。

- 版本：**protoc 36.2**（2026-09-17 发布）。来源：<https://github.com/protocolbuffers/protobuf/releases/tag/v36.2> 的 `protoc-36.2-win64.zip`（SHA-256 `f0c128dc0d8492eceece83bb459a4c0e316764b929ffbf1aa416357fd644edd3`），原样解开（`bin/protoc.exe`、`include/` 里的标准类型定义）。许可证 BSD-3-Clause，见同目录 `LICENSE`（取自同一版本的仓库）。
- 只有 Windows 版。换成 macOS / Linux 开发时，从同一个发布页下对应平台的包放进来。
- 和它配套的运行时库 **Google.Protobuf 3.36.2**（版本号要和 protoc 对上：protoc 36.2 ↔ C# 运行时 3.36.2）：Unity 里是 `Assets/ThirdParty/Protobuf/`（netstandard2.0 版，另带它要的 `System.Runtime.CompilerServices.Unsafe` 4.5.3），服务器是 NuGet 包。
- **升级 protoc** = 这个目录、两边的运行时库、生成的代码（含服务器的存档消息：在服务器仓库跑一次同步工具）一起换。运行时库和生成的代码在安装包里，所以升级要发新版本。
