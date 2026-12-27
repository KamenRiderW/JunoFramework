using System;
using UnityEngine;

namespace JunoFramework.Game.Localization
{
    /// <summary>
    /// 文本 key：文本表里一条文字的名字，比如 "Login.WrongPassword"，代码和界面用它取文字。
    /// 文本表是 Tables/Datas/Text.xlsx，表 Text.TbText（见 docs/modules/tables-text-and-localization.md）。
    /// - 代码里：写成静态只读字段 <c>static readonly TextKey WrongPassword = new TextKey("Login.WrongPassword");</c>，再 GameText.Get(WrongPassword)。
    ///   出包前的文本 key 检查用反射找出所有这种字段，查它们都在文本表里；业务代码里别的地方不能 new TextKey（代码规矩第 7 条）。
    /// - 预制体、配置里：用这个类型的字段（Inspector 里下拉搜索），出包前同样检查。
    /// 从表格、服务器来的 key 是普通字符串，用 GameText.GetByKey。
    /// </summary>
    [Serializable]
    public struct TextKey : IEquatable<TextKey>
    {
        [SerializeField] string _key;

        public TextKey(string key) => _key = key ?? "";

        /// <summary>key 本身（没填时是空字符串）。</summary>
        public string Key => _key ?? "";

        public bool IsEmpty => string.IsNullOrEmpty(_key);

        public bool Equals(TextKey other) => Key == other.Key;
        public override bool Equals(object obj) => obj is TextKey other && Equals(other);
        public override int GetHashCode() => Key.GetHashCode();
        public override string ToString() => Key;
    }
}
