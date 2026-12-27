using System.Security.Cryptography;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Hosting;

/// <summary>
/// 配置文件里的 "GameServer" 一节（appsettings.json；开发时 appsettings.Development.json 覆盖）。
/// 令牌密钥：配置里的 TokenKey（base64，至少 32 字节）；没配时只有开发模式能跑，密钥自动生成并存在 Data/dev-token-key（不进 git，
/// 存下来是为了服务器重启后旧令牌照样能验）。正式环境不配密钥就不启动。
/// </summary>
public sealed class GameServerOptions
{
    public int HeartbeatTimeoutSeconds { get; set; } = 30;
    public int SessionKeepSeconds { get; set; } = 300;
    public int TokenLifetimeHours { get; set; } = 24;
    public int ReplyCacheSize { get; set; } = 64;

    /// <summary>
    /// 等外部结果（渠道验证等）最多多少秒。要小于客户端的请求时限（10 秒）和登录时限（15 秒）；
    /// 排在一个在等的请求后面、自己也要等的请求最多要两倍（客户端可能先超时、重连重发，照样拿到结果）。
    /// </summary>
    public int ExternalWaitSeconds { get; set; } = 5;
    public bool DevMode { get; set; }

    /// <summary>
    /// 换天（业务核心的 ServerTime）：按哪个时区（和 UTC 差多少分钟，−720 到 840；480 = 北京时间）、那个时区的几点（0 到 23）。
    /// 固定的时差，不管夏令时。出界时服务器不启动。
    /// </summary>
    public int DayTimeZoneMinutes { get; set; } = 480;

    public int DayStartHour { get; set; } = 0;

    /// <summary>
    /// 找卡顿：逻辑线程上一件事、玩家库的一次操作、写一行日志超过这么多毫秒时打警告（[Logic]、[Store]、[Log]）。≤ 0 = 不查。
    /// </summary>
    public int SlowWarnMs { get; set; } = 500;

    public string? TokenKey { get; set; }
    public string LogFolder { get; set; } = "Logs";
    public string DataFolder { get; set; } = "Data";

    /// <summary>SDK 账号令牌的有效期（天）。自动登录时换新令牌、有效期重新算。</summary>
    public int SdkTokenDays { get; set; } = 30;

    /// <summary>SDK 发给游戏登录用的票据的有效期（秒）。票据用一次就作废，这个时限只管发了没用的那些。</summary>
    public int SdkTicketSeconds { get; set; } = 300;

    public LogicOptions ToLogicOptions(string contentRoot)
    {
        if (ExternalWaitSeconds < 1) throw new InvalidOperationException("GameServer:ExternalWaitSeconds must be at least 1.");
        return new LogicOptions
        {
            HeartbeatTimeoutSeconds = HeartbeatTimeoutSeconds,
            SessionKeepSeconds = SessionKeepSeconds,
            TokenLifetimeHours = TokenLifetimeHours,
            ReplyCacheSize = ReplyCacheSize,
            ExternalWaitSeconds = ExternalWaitSeconds,
            DayTimeZoneMinutes = DayTimeZoneMinutes,
            DayStartHour = DayStartHour,
            DevMode = DevMode,
            TokenKey = ResolveTokenKey(contentRoot),
        };
    }

    byte[] ResolveTokenKey(string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(TokenKey))
        {
            byte[] key = Convert.FromBase64String(TokenKey);
            if (key.Length < 32) throw new InvalidOperationException("GameServer:TokenKey must be at least 32 bytes (base64).");
            return key;
        }
        if (!DevMode) throw new InvalidOperationException("GameServer:TokenKey is not set. Only dev mode may run without it (a key is generated in Data/dev-token-key).");
        string path = Path.Combine(contentRoot, DataFolder, "dev-token-key");
        if (File.Exists(path)) return Convert.FromBase64String(File.ReadAllText(path).Trim());
        byte[] generated = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Convert.ToBase64String(generated));
        return generated;
    }
}
