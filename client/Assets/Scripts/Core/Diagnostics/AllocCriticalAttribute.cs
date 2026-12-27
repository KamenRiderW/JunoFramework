using System;

namespace JunoFramework.Core.Diagnostics
{
    /// <summary>
    /// 标记分配敏感的方法、属性或类型：编译期分析器会检查标注范围内有没有值类型装箱（PQ600）和
    /// lambda/匿名方法（PQ601）。
    /// </summary>
    /// <remarks>
    /// 方法级、属性级（属性/索引器访问器 get/set/init）、类型级都可标；直接标在访问器上不生效，
    /// 要标在属性或类型上；事件访问器 add/remove 不在检查范围。
    /// 类型级覆盖该类型声明的方法、构造函数、析构函数、属性/索引器访问器（get/set/init）、运算符，
    /// 嵌套类型不自动覆盖；泛型类型参数导致的装箱跳过；只查标注范围，未标注代码不受影响。
    ///
    /// 规则只保证标注方法体里没有这两类写法，**不保证零分配**：不追被调方法，也不查字符串插值、
    /// <c>params</c>、LINQ、<c>foreach</c> 值类型枚举器、字段/属性初始化器等。日常编译是 Warning，
    /// Player 构建升级为 Error；确实需要一次分配时用 <c>#pragma warning disable PQ600</c>（或 PQ601）
    /// 加理由和复查日期。
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
    public sealed class AllocCriticalAttribute : Attribute
    {
    }
}
