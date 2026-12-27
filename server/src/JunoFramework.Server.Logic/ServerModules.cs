using System;
using System.Collections.Generic;
using System.IO;
using Luban;
using JunoFramework.Server.Logic.DailyReward;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Login;
using JunoFramework.Server.Logic.Login.Sdk;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Server.Tables;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 把业务模块装到业务核心上（宿主、测试、以后的单机版都用它）：玩家、登录、成长、每日签到。表格用 tables() 取（以后热更表格时换掉）。
    /// SDK 登录的验证器（一个渠道一个，ISdkTokenVerifier）：sdk 是本项目自己的 SDK 账号服务（渠道 junoframework；
    /// 传了就自动装上它的验证，还有开发指令 delete-sdk-account），sdkVerifiers 是别的渠道的（接真渠道时传）。都没有时只认开发模式的假 SDK。
    /// </summary>
    public sealed class ServerModules
    {
        public ServerModules(GameLogic logic, IPlayerStore store, Func<ConfigTables> tables, ILogicLog log, int passwordIterations = PasswordHasher.DefaultIterations,
            SdkAccounts sdk = null, IEnumerable<ISdkTokenVerifier> sdkVerifiers = null)
        {
            var verifiers = new List<ISdkTokenVerifier>();
            if (sdk != null) verifiers.Add(sdk);
            if (sdkVerifiers != null) verifiers.AddRange(sdkVerifiers);
            Players = new PlayerModule(logic, store, log);
            Growth = new GrowthModule(logic, Players, tables, log);
            DailyReward = new DailyRewardModule(logic, Players, Growth, tables, log);
            Login = new LoginModule(logic, Players, () => tables().TbVersion.Version, log, verifiers, sdk, passwordIterations);
            Sdk = sdk;
        }

        /// <summary>SDK 账号服务（没有时为 null）。</summary>
        public SdkAccounts Sdk { get; }

        public PlayerModule Players { get; }

        public LoginModule Login { get; }

        public GrowthModule Growth { get; }

        public DailyRewardModule DailyReward { get; }

        /// <summary>读服务器的表格（目录里是 Luban 转出来的 .bytes，客户端仓库 ServerExport/Tables/Data/ 同步来的）。读不了时抛异常（服务器不启动）。</summary>
        public static ConfigTables LoadTables(string folder) =>
            new ConfigTables(file => new ByteBuf(File.ReadAllBytes(Path.Combine(folder, file + ".bytes"))));
    }
}
