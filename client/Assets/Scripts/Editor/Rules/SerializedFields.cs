using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 检查用的小工具：逐个走一遍对象上 Inspector 里能填的字段，连列表和嵌套的也走到。
    /// 编辑器检查用：递归走一个对象的序列化字段（public 的或标了 [SerializeField] 的，含列表、数组和嵌套的可序列化类里的），每个叶子值调一次 visit。
    /// Key 校验（[AddressableKey]）和界面文字规矩（[UiText]、TextKey 字段）用它在配置和界面脚本里找字段。
    /// </summary>
    internal static class SerializedFields
    {
        const int MaxDepth = 8;

        /// <summary>
        /// visit(字段, 值, 位置)：位置是 "where .字段名"，列表里的元素是 "where .字段名[i]"、字段是那个列表字段（特性标在列表字段上）。
        /// 往上走到 ScriptableObject / MonoBehaviour 这一层为止，往里最多嵌套 8 层。
        /// visitList(字段, 列表, 位置) 可选：每次遇到列表字段都调一次（空列表也调；元素仍逐个走 visit）。不需要列表容器时传 null。
        /// </summary>
        public static void Walk(object obj, string where, Action<FieldInfo, object, string> visit,
            Action<FieldInfo, IList, string> visitList = null) => Walk(obj, where, visit, visitList, 0);

        static void Walk(object obj, string where, Action<FieldInfo, object, string> visit,
            Action<FieldInfo, IList, string> visitList, int depth)
        {
            if (obj == null || depth > MaxDepth) return;
            for (var type = obj.GetType(); type != null && type != typeof(object) && type != typeof(ScriptableObject) && type != typeof(MonoBehaviour); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsNotSerialized || !field.IsPublic && field.GetCustomAttribute<SerializeField>() == null) continue;
                var value = field.GetValue(obj);
                string at = $"{where} .{field.Name}";
                if (value is IList list)
                {
                    visitList?.Invoke(field, list, at);
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (IsSerializableClass(list[i]?.GetType())) Walk(list[i], $"{at}[{i}]", visit, visitList, depth + 1);
                        else visit(field, list[i], $"{at}[{i}]");
                    }
                }
                else if (IsSerializableClass(value?.GetType())) Walk(value, at, visit, visitList, depth + 1);
                else visit(field, value, at);
            }
        }

        /// <summary>自己写的可序列化类（[Serializable] 的 class；string 和 UnityEngine.Object 不算）：往里走，别的值交给 visit。</summary>
        public static bool IsSerializableClass(Type type) =>
            type != null && type.IsClass && type != typeof(string) && !typeof(Object).IsAssignableFrom(type) && type.IsDefined(typeof(SerializableAttribute), false);
    }
}
