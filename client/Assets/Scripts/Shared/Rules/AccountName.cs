namespace JunoFramework.Shared
{
    /// <summary>
    /// 账号密码登录时账号名的规则：只能用字母、数字和下划线，1–32 个字符。
    /// 用户决定账号名只用 ASCII。
    /// 客户端、服务器共用这一份（从 JunoFramework.Game.Login 挪到共用的规则里）：登录界面的输入框按它过滤输入的字符；
    /// 登录前本地检查一遍（给玩家提示、不发请求）；游戏服务器再检查一遍，以服务器为准。
    /// SDK 账号（"渠道:用户 ID"）由服务器生成，不走这个规则。
    /// </summary>
    public static class AccountName
    {
        public const int MaxLength = 32;

        /// <summary>字母、数字以外允许的符号。</summary>
        public const string AllowedSymbols = "_";

        public static bool IsAllowedChar(char c) =>
            c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || AllowedSymbols.IndexOf(c) >= 0;

        /// <summary>长度 1–MaxLength，每个字符都允许。</summary>
        public static bool IsValid(string account)
        {
            if (string.IsNullOrEmpty(account) || account.Length > MaxLength) return false;
            foreach (char c in account)
                if (!IsAllowedChar(c)) return false;
            return true;
        }
    }
}
