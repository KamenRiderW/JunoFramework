using System;

namespace JunoFramework.Game.Localization
{
    /// <summary>
    /// 启动阶段文字的随包文件格式：表格读进来之前 Loading 上显示的那几句话，各种语言都在里面。
    /// 文件是 Assets/Data/Text/BootTexts.json，内容是文本表里 key 以 Boot. 开头的行。
    /// 转换表格时生成（不能手改，表格规矩会查），Bootstrap 直接引用：Addressables 初始化失败、表格还没下载时也能显示。
    /// </summary>
    [Serializable]
    public sealed class BootTextData
    {
        /// <summary>启动阶段用的文字的 key 前缀。</summary>
        public const string KeyPrefix = "Boot.";

        /// <summary>文本表的语言列（顺序和 rows 里的 texts 对应）。</summary>
        public string[] languages = Array.Empty<string>();

        public Row[] rows = Array.Empty<Row>();

        [Serializable]
        public sealed class Row
        {
            public string key;
            public string[] texts;
        }
    }
}
