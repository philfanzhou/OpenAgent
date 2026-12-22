using OpenAgent.Runtime.Tests;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>必测模式取消自动跳过，由宿主在启动时报告缺失的运行时。</summary>
internal sealed class ScenarioFactAttribute : OpenCodeFactAttribute
{
    internal static bool Required => Environment.GetEnvironmentVariable("OPENAGENT_REQUIRE_SCENARIOS") == "1";

    internal static string? Executable(string variable)
    {
        string? path = Environment.GetEnvironmentVariable(variable);
        if (Required && string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"Required scenario prerequisite is missing: {variable}");
        }
        return path;
    }

    public ScenarioFactAttribute(bool requiresPi = false)
    {
        if (Required)
        {
            Skip = null;
        }
        else if (requiresPi && string.IsNullOrWhiteSpace(Executable("OPENAGENT_TEST_PI_ACP")))
        {
            Skip = "Set OPENAGENT_TEST_PI_ACP to the pinned Pi ACP executable.";
        }
    }
}

/// <summary>参数化场景用例；必测语义同 <see cref="ScenarioFactAttribute"/>。</summary>
internal sealed class ScenarioTheoryAttribute : OpenCodeTheoryAttribute
{
    public ScenarioTheoryAttribute()
    {
        if (ScenarioFactAttribute.Required)
        {
            Skip = null;
        }
    }
}
