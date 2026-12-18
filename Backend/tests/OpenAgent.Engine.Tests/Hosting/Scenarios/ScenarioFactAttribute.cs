using OpenAgent.Runtime.Tests;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 场景用例标记。用例另行以 [Trait("TestCategory", …)] 与 [Trait("Scenario", …)] 标注分类和编号：
/// 分类用于 scripts/test-scenarios.sh 的过滤，编号用于覆盖矩阵与汇总核对。
/// 设置 OPENAGENT_REQUIRE_SCENARIOS=1（CI 门禁）后，缺少真实运行时时不再跳过而是失败：
/// 必测用例“零执行/被跳过”无法静默通过。
/// </summary>
internal class ScenarioFactAttribute : OpenCodeFactAttribute
{
    internal const string RequireVariable = "OPENAGENT_REQUIRE_SCENARIOS";

    /// <summary>分类特征：使用标准的 TestCategory 名称，dotnet test --filter TestCategory=&lt;分类&gt; 可直接过滤。</summary>
    internal const string CategoryTrait = "TestCategory";

    internal const string IdTrait = "Scenario";

    internal static bool Required => Environment.GetEnvironmentVariable(RequireVariable) == "1";

    /// <summary>必测模式下缺失的前置条件（非必测模式下由调用方决定是否跳过）。</summary>
    internal static string? MissingPrerequisite(params string[] variables) =>
        variables.FirstOrDefault(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)));

    /// <summary>普通模式缺少前置条件时返回跳过原因；必测模式返回 null，交由用例体明确失败。</summary>
    internal static string? SkipUnlessRequired(string variable, string reason) =>
        MissingPrerequisite(variable) is null || Required ? null : reason;

    /// <summary>必测模式下前置条件缺失时抛出：把“会被跳过”变成可读的失败。</summary>
    internal static void RequirePrerequisite(string variable)
    {
        if (Required && MissingPrerequisite(variable) is not null)
        {
            throw new InvalidOperationException($"Required scenario prerequisite is missing: {variable}");
        }
    }

    public ScenarioFactAttribute()
    {
        if (Required)
        {
            Skip = null;
        }
    }
}

/// <summary>参数化场景用例；必测语义同 <see cref="ScenarioFactAttribute"/>。</summary>
internal sealed class ScenarioTheoryAttribute : global::Xunit.TheoryAttribute
{
    public ScenarioTheoryAttribute()
    {
        Skip = ScenarioFactAttribute.SkipUnlessRequired("OPENAGENT_TEST_OPENCODE",
            "Set OPENAGENT_TEST_OPENCODE to the OpenCode executable for real harness tests.");
    }
}

/// <summary>同时需要真实 OpenCode 与 Pi ACP 的场景用例。</summary>
internal sealed class PiScenarioFactAttribute : ScenarioFactAttribute
{
    public PiScenarioFactAttribute()
    {
        Skip = ScenarioFactAttribute.SkipUnlessRequired("OPENAGENT_TEST_PI_ACP",
            "Set OPENAGENT_TEST_PI_ACP to the pinned Pi ACP executable.");
    }
}

/// <summary>需要 Python 3（Skill 附属脚本真实执行）的 POSIX 场景用例。</summary>
internal sealed class PythonScenarioFactAttribute : ScenarioFactAttribute
{
    internal const string Variable = "OPENAGENT_TEST_PYTHON";

    public PythonScenarioFactAttribute()
    {
        Skip = OperatingSystem.IsWindows()
            ? "Requires a POSIX shell and Python 3 for real script execution."
            : ScenarioFactAttribute.SkipUnlessRequired(Variable, $"Set {Variable} to a Python 3 executable.");
    }
}
