using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Hosting;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Login.Sdk;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Server.Net;

// 游戏服务器：/ws 是 WebSocket（所有平台的客户端都连它），/health 给启动脚本、编辑器菜单检查用，
// sdk/* 是本项目自己的 SDK 的账号接口（HTTP + JSON，SdkEndpoints）。
// 业务模块（玩家、登录、成长）装在 GameLogic 上；玩家数据在 SQLite（GameServer:DataFolder/players.db），SDK 账号在另一个文件（sdk_accounts.db）；
// 表格在输出目录的 Tables/ 下。
// 地址在 appsettings.json 的 Urls；开发时用 --environment Development 启动（appsettings.Development.json：开发模式）。
// 日志只写控制台和文件（默认还有 Windows 的事件日志——每条警告同步写进系统的应用日志——和 Debug、EventSource，都去掉）。
var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("GameServer").Get<GameServerOptions>() ?? new GameServerOptions();
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, options.LogFolder), options.SlowWarnMs));

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(options.ToLogicOptions(builder.Environment.ContentRootPath));
builder.Services.AddSingleton<ConnectionHub>();
builder.Services.AddSingleton<IConnectionSink>(sp => sp.GetRequiredService<ConnectionHub>());
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ILogicLog, LogicLog>();
builder.Services.AddSingleton<GameLogic>();
builder.Services.AddSingleton<LogicLoop>();
builder.Services.AddSingleton<IPlayerStore>(sp => new SqlitePlayerStore(Path.Combine(builder.Environment.ContentRootPath, options.DataFolder, "players.db"),
    sp.GetRequiredService<ILogicLog>(), options.SlowWarnMs));
builder.Services.AddSingleton<ISdkAccountStore>(sp => new SqliteSdkAccountStore(Path.Combine(builder.Environment.ContentRootPath, options.DataFolder, "sdk_accounts.db"),
    sp.GetRequiredService<ILogicLog>()));

var app = builder.Build();
var hub = app.Services.GetRequiredService<ConnectionHub>();
var logic = app.Services.GetRequiredService<GameLogic>();
var tables = ServerModules.LoadTables(Path.Combine(AppContext.BaseDirectory, "Tables"));
var sdk = new SdkAccounts(app.Services.GetRequiredService<ISdkAccountStore>(), app.Services.GetRequiredService<IClock>(), app.Services.GetRequiredService<ILogicLog>(),
    options.SdkTokenDays, options.SdkTicketSeconds);
var modules = new ServerModules(logic, app.Services.GetRequiredService<IPlayerStore>(), () => tables, app.Services.GetRequiredService<ILogicLog>(), sdk: sdk);

// 开发指令 freeze 毫秒（开发模式才认）：让逻辑线程停这么久，所有会话的消息都排着（测卡顿的警告、客户端在服务器整个卡住时的表现；
// stall 只对一个会话、而且是当没收到）。只在宿主里：业务核心以后还要跑在客户端的主线程上，不在那边睡。
logic.HandleDev("freeze", (_, args) =>
{
    if (args.Count != 1 || !int.TryParse(args[0], out int ms) || ms < 1 || ms > 30000)
        return new DevCommandReply { Ok = false, Message = "usage: freeze <milliseconds 1-30000>" };
    Thread.Sleep(ms);
    return new DevCommandReply { Ok = true, Message = $"the logic thread was frozen for {ms} ms" };
});
var loop = app.Services.GetRequiredService<LogicLoop>(); // 逻辑线程最后启动：模块装好以后才开始处理消息

// 心跳由协议自己做（Heartbeat 消息），不用 WebSocket 的 ping 帧。
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.Zero });

app.MapGet("/health", () => Results.Text("ok"));
app.MapSdkEndpoints(sdk);

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await hub.RunAsync(socket, $"{context.Connection.RemoteIpAddress}:{context.Connection.RemotePort}", loop, context.RequestAborted);
});

// 正常关闭（Ctrl+C、系统要求停止）时先踢掉所有人（原因"维护"），让客户端显示提示、不再重连。
app.Lifetime.ApplicationStopping.Register(() =>
{
    loop.InvokeAsync(l => l.KickAll(KickReason.ServerMaintenance, "server stopping")).Wait(TimeSpan.FromSeconds(2));
    Thread.Sleep(300);
});

app.Logger.LogInformation("[Server] dev mode {DevMode}, protocol {Protocol} (only this version is accepted), heartbeat timeout {Heartbeat} s, session keep {Keep} s, external wait {ExternalWait} s, slow warnings from {SlowWarn} ms, SDK token {SdkDays} d, SDK ticket {SdkTicket} s, day starts at {DayHour:00}:00 UTC{DayZone}; tables: version {TablesVersion}, start level {Start}, max level {Max}",
    options.DevMode, ProtocolFiles.Version, options.HeartbeatTimeoutSeconds, options.SessionKeepSeconds, options.ExternalWaitSeconds, options.SlowWarnMs, options.SdkTokenDays, options.SdkTicketSeconds,
    logic.Time.DayStartHour, TimeSpan.FromMinutes(logic.Time.DayTimeZoneMinutes).ToString((logic.Time.DayTimeZoneMinutes < 0 ? "\\-" : "\\+") + "hh\\:mm"), tables.TbVersion.Version, modules.Growth.StartLevel, modules.Growth.MaxLevel);
app.Run();
