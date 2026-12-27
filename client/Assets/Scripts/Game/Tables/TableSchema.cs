using System;
using JunoFramework.Generated;

namespace JunoFramework.Game.Tables
{
    /// <summary>
    /// 一张表的约定：全名、数据文件名、key、结构 hash 这些，转换表格时生成。
    /// 具体是 Luban 的全名、数据文件名、Addressables key、结构 hash、模式、行数，由转换工具生成在 TableSchemas 里。
    /// </summary>
    public sealed class TableSchema
    {
        public TableSchema(string fullName, string file, string key, uint hash, string mode, Func<ConfigTables, int> countRows)
        {
            FullName = fullName;
            File = file;
            Key = key;
            Hash = hash;
            Mode = mode;
            _countRows = countRows;
        }

        readonly Func<ConfigTables, int> _countRows;

        /// <summary>Luban 里的全名，如 Growth.TbLevelExp。</summary>
        public string FullName { get; }

        /// <summary>数据文件名（不带扩展名），如 growth_tblevelexp；生成的读表代码按它要数据。</summary>
        public string File { get; }

        /// <summary>Addressables key，如 Config/Table/Growth/TbLevelExp。</summary>
        public string Key { get; }

        /// <summary>这张表的结构 hash（字段名、类型、顺序，用到的结构体和枚举，模式和主键）：数据文件头里的要和它一样。</summary>
        public uint Hash { get; }

        /// <summary>map / list / one。</summary>
        public string Mode { get; }

        public int CountRows(ConfigTables tables) => _countRows(tables);
    }
}
