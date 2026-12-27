using JunoFramework.Server.Logic.Login.Sdk;

namespace JunoFramework.Server.Hosting;

/// <summary>
/// SDK 账号的 HTTP 接口：客户端里的 SDK（安卓 Java）直接调，不经过游戏的 WebSocket。都是 POST + JSON：
/// - /sdk/register、/sdk/login：{"account","password"} → 成功 {"ok":true,"userId","token","expiresAtMs","ticket"}
///   token 是长期令牌（SDK 自己存着，自动登录用，expiresAtMs 是它的过期时间）；ticket 是给游戏登录的一次性票据（SDK 交给游戏，
///   游戏登录时放在 SdkLogin.token 里，游戏服务器验证一次就作废，没用的 GameServer:SdkTicketSeconds 秒后过期）。
/// - /sdk/refresh：{"token"} → 同上（新令牌和新票据，旧令牌作废）
/// - /sdk/logout：{"token"} → {"ok":true}
/// 业务上的失败也回 200：{"ok":false,"error":"invalid_input | name_taken | wrong_password | token_invalid","message"}；
/// 请求体不是 JSON 回 400（ASP.NET 自己回），服务器出错回 500 {"ok":false,"error":"server_error"}。
/// 在请求线程上直接处理，不排进逻辑线程（SdkAccounts 线程安全，密码哈希不拖慢游戏消息）。
/// </summary>
public static class SdkEndpoints
{
    public sealed record AccountBody(string? Account, string? Password);

    public sealed record TokenBody(string? Token);

    public sealed record Reply(bool Ok, string? UserId, string? Token, long ExpiresAtMs, string? Ticket, string? Error, string? Message);

    public static void MapSdkEndpoints(this WebApplication app, SdkAccounts sdk)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JunoFramework.Server.Sdk");
        var group = app.MapGroup("/sdk");
        group.MapPost("/register", (AccountBody body) => Run(logger, "register", () => sdk.Register(body.Account, body.Password)));
        group.MapPost("/login", (AccountBody body) => Run(logger, "login", () => sdk.Login(body.Account, body.Password)));
        group.MapPost("/refresh", (TokenBody body) => Run(logger, "refresh", () => sdk.Refresh(body.Token)));
        group.MapPost("/logout", (TokenBody body) => Run(logger, "logout", () => sdk.Logout(body.Token)));
    }

    static IResult Run(ILogger logger, string what, Func<SdkAuthResult> work)
    {
        try
        {
            var result = work();
            return Results.Json(result.Ok
                ? new Reply(true, result.UserId, result.Token, result.ExpiresAtMs, result.Ticket, null, null)
                : new Reply(false, null, null, 0, null, ErrorCode(result.Error), result.Message));
        }
        catch (Exception e)
        {
            logger.LogError(e, "[Sdk] {What} failed", what);
            return Results.Json(new Reply(false, null, null, 0, null, "server_error", null), statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    static string ErrorCode(SdkError error) => error switch
    {
        SdkError.InvalidInput => "invalid_input",
        SdkError.NameTaken => "name_taken",
        SdkError.WrongPassword => "wrong_password",
        SdkError.TokenInvalid => "token_invalid",
        _ => "server_error",
    };
}
