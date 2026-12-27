using System;
using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>CodeTestData、CodeTestBehaviour 里序列化的结构体（定义在热更程序集里）。</summary>
    [Serializable]
    public struct CodeTestPair
    {
        public string Name;
        public int Value;
    }

    /// <summary>
    /// 冒烟测试 Code 组用的数据资源类型：定义在热更代码里，看资源管理能不能照样按类型加载它、字段读不读得回来。
    /// 热更程序集（测试程序集）里定义的 ScriptableObject，资源 Test/CodeTest/Data（Test 组）。
    /// catalog 在加载热更代码之前就读了，这个类型那时认不出来（记成 System.Object），IAssetManager 要能照样按类型加载它；
    /// 结构体数组字段要能读回来（Mono 上从资源里加载的程序集读不回来，所以 Windows 的代码随包）。
    /// </summary>
    public sealed class CodeTestData : ScriptableObject
    {
        [SerializeField] string _label = "";
        [SerializeField] CodeTestPair[] _pairs = new CodeTestPair[0];

        public string Describe()
        {
            var pairs = new List<string>();
            foreach (var pair in _pairs) pairs.Add($"{pair.Name}={pair.Value}");
            return $"label '{_label}', pairs [{string.Join(",", pairs)}]";
        }
    }
}
