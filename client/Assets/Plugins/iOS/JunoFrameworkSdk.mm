// JunoFramework 的 iOS 原生 SDK 存根（C# 那边是 Assets/Scripts/Game/Native/IosNativeSdk.cs，约定见 NativeProtocol.cs）。
// 现在只是形状：JunoFrameworkSdk_IsAvailable 回 0，游戏在 iOS 上用自己的账号登录；其余函数回一条 "not_available" 的消息。
// 接真 SDK 时：实现这些函数（拉起 SDK 的界面、等它的回调），结果用 UnitySendMessage 回给 [NativeBridge]，再让 JunoFrameworkSdk_IsAvailable 回 1。
// 本机（Windows）装不了 iOS 模块、编不了 Xcode 工程，这个文件没有编译过。
// 内存：开不开 ARC 都对（.meta 里没有 -fobjc-arc，Unity 默认不开）——只用自动释放的对象，不 alloc。
// 参数里的 const char* 只在函数返回前有效：以后做成异步（等 SDK 回调）时，先拷成 NSString（[NSString stringWithUTF8String:]）再用。

#import <Foundation/Foundation.h>

extern "C" void UnitySendMessage(const char* obj, const char* method, const char* msg);

// 回消息找的物体名，和 C# 的 NativeBridge.ObjectName 一样（约定）。
static const char* JunoFrameworkSdk_Bridge = "[NativeBridge]";

static void JunoFrameworkSdk_Reply(NSString* kind, int requestId, NSString* result, NSString* error)
{
    NSDictionary* message = @{ @"kind": kind, @"id": @(requestId), @"result": result, @"error": error ?: @"" };
    NSData* data = [NSJSONSerialization dataWithJSONObject:message options:0 error:nil];
    if (data == nil) return;
    NSMutableData* json = [NSMutableData dataWithData:data]; // 自动释放的，不漏
    [json appendBytes:"" length:1]; // 补上 C 字符串结尾的 0
    UnitySendMessage(JunoFrameworkSdk_Bridge, "OnNativeMessage", (const char*)[json bytes]);
}

extern "C"
{
    int JunoFrameworkSdk_IsAvailable()
    {
        return 0;
    }

    void JunoFrameworkSdk_Init(int requestId, const char* configJson)
    {
        JunoFrameworkSdk_Reply(@"login.init", requestId, @"not_available", @"iOS SDK is a stub");
    }

    void JunoFrameworkSdk_Login(int requestId)
    {
        JunoFrameworkSdk_Reply(@"login.login", requestId, @"not_available", @"iOS SDK is a stub");
    }

    void JunoFrameworkSdk_Register(int requestId)
    {
        JunoFrameworkSdk_Reply(@"login.register", requestId, @"not_available", @"iOS SDK is a stub");
    }

    void JunoFrameworkSdk_AutoLogin(int requestId)
    {
        JunoFrameworkSdk_Reply(@"login.autoLogin", requestId, @"not_available", @"iOS SDK is a stub");
    }

    void JunoFrameworkSdk_Logout(int requestId)
    {
        JunoFrameworkSdk_Reply(@"login.logout", requestId, @"not_available", @"iOS SDK is a stub");
    }

    void JunoFrameworkSdk_SetTestOutcome(const char* action, const char* outcome, const char* account, const char* password)
    {
    }

    // 上报角色信息（reportJson 是 C# 的 NativeRoleReport）。
    void JunoFrameworkSdk_ReportRole(int requestId, const char* reportJson)
    {
        JunoFrameworkSdk_Reply(@"login.reportRole", requestId, @"not_available", @"iOS SDK is a stub");
    }
}
