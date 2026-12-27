using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 Code 组用的脚本：写在热更代码里、挂在测试预制体上，看资源包里的预制体认不认得它、字段读不读得回来。
    /// 热更程序集（测试程序集）里的 MonoBehaviour，挂在 Test 组的预制体 Test/CodeTest/Prefab 上，
    /// 看资源包里的预制体能不能找到热更程序集里的脚本、序列化的字段（含结构体数组）能不能读回来。
    /// </summary>
    public sealed class CodeTestBehaviour : MonoBehaviour
    {
        [SerializeField] string _label = "";
        [SerializeField] int _number;
        [SerializeField] List<string> _items = new List<string>();
        [SerializeField] CodeTestPair[] _pairs = new CodeTestPair[0];

        public static int AwakeCount;

        void Awake() => AwakeCount++;

        public string Describe()
        {
            var pairs = new List<string>();
            foreach (var pair in _pairs) pairs.Add($"{pair.Name}={pair.Value}");
            return $"label '{_label}', number {_number}, items [{string.Join(",", _items)}], pairs [{string.Join(",", pairs)}]";
        }
    }
}
