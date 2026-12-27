### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
PQ0001  | JunoFramework.Analyzers | Warning | 分析器自检；类型名以 AnalyzerSmoke 开头时报警告
PQ1001  | JunoFramework.Analyzers | Warning | 业务代码里的 static 可变字段/属性；包含类型必须登记在 StaticStateRegistry
PQ1002  | JunoFramework.Analyzers | Warning | 业务代码禁 async void、Task/ValueTask 的 Result/Wait、Task.Run/Task.Delay/ThreadPool；例外在 AsyncRuleRegistry
PQ1003  | JunoFramework.Analyzers | Warning | 所有手写 Assets/Scripts 代码的 namespace 必须等于 JunoFramework + 文件夹路径；例外文件夹在 NamespaceRuleRegistry
PQ600   | JunoFramework.Analyzers | Warning | [AllocCritical] 标注的方法体/属性访问器/类型内成员出现值类型装箱到 object、接口、System.ValueType 或 System.Enum；泛型类型参数跳过；Player 构建升级为 Error
PQ601   | JunoFramework.Analyzers | Warning | [AllocCritical] 标注的方法体/属性访问器/类型内成员出现 lambda/匿名方法；局部函数声明本身不算，方法组不算；Player 构建升级为 Error
