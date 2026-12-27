# Luban 的 C# 运行时（读表用）

服务器读 Luban 转出来的表格数据（客户端仓库 `ServerExport/Tables/`，同步到 `shared/ServerExport/Tables/`）要用的三份源码，原样拷自 Unity 包 `com.code-philosophy.luban` **v1.2.0**（和客户端用的同一个版本，客户端仓库 `Packages/manifest.json` 固定的那个）的 `Runtime/`：`ByteBuf.cs`、`BeanBase.cs`、`StringUtil.cs`。许可证 MIT，见同目录 `LICENSE`。

客户端升级 Luban（`Tools/Luban/`、Unity 包）时这里一起换。
