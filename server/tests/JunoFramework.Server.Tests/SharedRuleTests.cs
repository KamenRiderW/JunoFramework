using JunoFramework.Shared;

namespace JunoFramework.Server.Tests;

/// <summary>共用规则的测试数据（SharedRuleCases，和客户端冒烟测试跑的是同一份）在 .NET 上跑一遍。</summary>
public class SharedRuleTests
{
    [Fact]
    public void SharedRuleCasesPassOnTheServerRuntime()
    {
        var failures = SharedRuleCases.Run();
        Assert.True(failures.Count == 0, $"{failures.Count} of {SharedRuleCases.Count} shared rule cases failed:\n" + string.Join("\n", failures));
    }
}
