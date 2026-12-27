using System;
using System.Security.Cryptography;

namespace JunoFramework.Server.Logic.Players
{
    /// <summary>
    /// 密码只存加盐的 PBKDF2-SHA256 哈希："pbkdf2-sha256$迭代次数$盐(base64)$哈希(base64)"。迭代次数存在里面，以后加大也能验旧的。
    /// </summary>
    public sealed class PasswordHasher
    {
        public const int DefaultIterations = 100_000;
        const string Prefix = "pbkdf2-sha256";
        const int SaltBytes = 16;
        const int HashBytes = 32;

        readonly int _iterations;

        public PasswordHasher(int iterations = DefaultIterations)
        {
            if (iterations < 1) throw new ArgumentOutOfRangeException(nameof(iterations));
            _iterations = iterations;
        }

        public string Hash(string password)
        {
            var salt = new byte[SaltBytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(salt);
            return $"{Prefix}${_iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Derive(password, salt, _iterations))}";
        }

        public static bool Verify(string password, string stored)
        {
            if (password == null || string.IsNullOrEmpty(stored)) return false;
            var parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != Prefix || !int.TryParse(parts[1], out int iterations) || iterations < 1) return false;
            byte[] salt, expected;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                expected = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }
            byte[] actual = Derive(password, salt, iterations);
            if (actual.Length != expected.Length) return false;
            int diff = 0;
            for (int i = 0; i < actual.Length; i++) diff |= actual[i] ^ expected[i];
            return diff == 0;
        }

        static byte[] Derive(string password, byte[] salt, int iterations)
        {
            using (var pbkdf2 = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
                return pbkdf2.GetBytes(HashBytes);
        }
    }
}
