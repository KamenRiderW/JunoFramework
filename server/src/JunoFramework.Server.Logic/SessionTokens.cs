using System;
using System.Security.Cryptography;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 会话令牌：[格式版本 1 字节][会话号 16 字节][玩家号 8 字节][过期时间 8 字节，Unix 毫秒] + 前面这些的 HMAC-SHA256，整体 base64url。
    /// 服务器签名，客户端拿着它断线后恢复会话；不用存（服务器重启后签名照样能验，第 3 步按里面的玩家号恢复）。玩家号 0 = 还没登录。
    /// </summary>
    public sealed class SessionTokens
    {
        const byte FormatVersion = 1;
        const int SessionIdBytes = 16;
        const int PayloadBytes = 1 + SessionIdBytes + 8 + 8;
        const int MacBytes = 32;

        readonly byte[] _key;
        readonly long _lifetimeMs;

        public SessionTokens(byte[] key, int lifetimeHours)
        {
            if (key == null || key.Length < 32) throw new ArgumentException("token key must be at least 32 bytes", nameof(key));
            if (lifetimeHours <= 0) throw new ArgumentOutOfRangeException(nameof(lifetimeHours));
            _key = (byte[])key.Clone();
            _lifetimeMs = lifetimeHours * 3600_000L;
        }

        /// <summary>新的会话号（16 个随机字节的十六进制）。</summary>
        public static string NewSessionId()
        {
            var bytes = new byte[SessionIdBytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return Hex(bytes);
        }

        public string Create(string sessionId, long playerId, long nowMs)
        {
            byte[] id = FromHex(sessionId);
            if (id == null || id.Length != SessionIdBytes) throw new ArgumentException("bad session id", nameof(sessionId));
            var token = new byte[PayloadBytes + MacBytes];
            token[0] = FormatVersion;
            Buffer.BlockCopy(id, 0, token, 1, SessionIdBytes);
            WriteInt64(token, 1 + SessionIdBytes, playerId);
            WriteInt64(token, 1 + SessionIdBytes + 8, nowMs + _lifetimeMs);
            using (var hmac = new HMACSHA256(_key))
                Buffer.BlockCopy(hmac.ComputeHash(token, 0, PayloadBytes), 0, token, PayloadBytes, MacBytes);
            return Convert.ToBase64String(token).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>验令牌：格式、签名、没过期。不对时返回 false（不说为什么，日志里也只记"不对"）。</summary>
        public bool TryRead(string text, long nowMs, out string sessionId, out long playerId)
        {
            sessionId = null;
            playerId = 0;
            if (string.IsNullOrEmpty(text) || text.Length > 200) return false;
            byte[] token;
            try
            {
                string base64 = text.Replace('-', '+').Replace('_', '/');
                token = Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
            }
            catch (FormatException)
            {
                return false;
            }
            if (token.Length != PayloadBytes + MacBytes || token[0] != FormatVersion) return false;
            byte[] expected;
            using (var hmac = new HMACSHA256(_key)) expected = hmac.ComputeHash(token, 0, PayloadBytes);
            int diff = 0;
            for (int i = 0; i < MacBytes; i++) diff |= expected[i] ^ token[PayloadBytes + i];
            if (diff != 0) return false;
            if (ReadInt64(token, 1 + SessionIdBytes + 8) < nowMs) return false;
            var id = new byte[SessionIdBytes];
            Buffer.BlockCopy(token, 1, id, 0, SessionIdBytes);
            sessionId = Hex(id);
            playerId = ReadInt64(token, 1 + SessionIdBytes);
            return true;
        }

        static void WriteInt64(byte[] buffer, int offset, long value)
        {
            for (int i = 0; i < 8; i++) buffer[offset + i] = (byte)(value >> (56 - 8 * i));
        }

        static long ReadInt64(byte[] buffer, int offset)
        {
            long value = 0;
            for (int i = 0; i < 8; i++) value = (value << 8) | buffer[offset + i];
            return value;
        }

        static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        static byte[] FromHex(string hex)
        {
            if (hex == null || hex.Length % 2 != 0) return null;
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int high = Digit(hex[2 * i]), low = Digit(hex[2 * i + 1]);
                if (high < 0 || low < 0) return null;
                bytes[i] = (byte)(high * 16 + low);
            }
            return bytes;
        }

        static int Digit(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
    }
}
