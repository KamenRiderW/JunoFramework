using System;

namespace JunoFramework.Game.Tables
{

    /// <summary>
    /// 表格数据文件的格式：一个 8 字节的文件头加上 Luban 转出的二进制，读之前先核对结构对不对。
    /// 细节见 docs/modules/tables-text-and-localization.md。文件头是标记 "PWTB" + 结构 hash，小端。
    /// 文件头是转换工具加的：Luban 的数据不带结构信息，旧代码读新结构的数据会读错且不一定报错，所以读之前先比结构 hash。
    /// </summary>
    public static class TableData
    {
        public const int HeaderSize = 8;

        static readonly byte[] Magic = { (byte)'P', (byte)'W', (byte)'T', (byte)'B' };

        public static byte[] WithHeader(uint hash, byte[] payload)
        {
            var bytes = new byte[HeaderSize + payload.Length];
            Array.Copy(Magic, bytes, Magic.Length);
            bytes[4] = (byte)hash;
            bytes[5] = (byte)(hash >> 8);
            bytes[6] = (byte)(hash >> 16);
            bytes[7] = (byte)(hash >> 24);
            Array.Copy(payload, 0, bytes, HeaderSize, payload.Length);
            return bytes;
        }

        /// <summary>读文件头里的结构 hash。不是表格数据（太短、标记不对）时返回 false。</summary>
        public static bool TryReadHash(byte[] bytes, out uint hash)
        {
            hash = 0;
            if (bytes == null || bytes.Length < HeaderSize) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (bytes[i] != Magic[i]) return false;
            hash = bytes[4] | ((uint)bytes[5] << 8) | ((uint)bytes[6] << 16) | ((uint)bytes[7] << 24);
            return true;
        }
    }
}
