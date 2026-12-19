namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>场景宿主的组合开关；未列出的部分一律与生产装配一致。</summary>
internal sealed class ScenarioOptions
{
    /// <summary>为 tenant-a 启用 Pi 运行时（需 OPENAGENT_TEST_PI_ACP）。</summary>
    internal bool EnablePi { get; init; }

    /// <summary>开启文件能力（上传、工具读写、导出与下载）。</summary>
    internal bool EnableFiles { get; init; }

    /// <summary>宿主显式放行的 OpenCode 原生工具（默认全拒绝）。</summary>
    internal IReadOnlyList<string> NativeTools { get; init; } = [];

    /// <summary>轮次时限（秒）；超时场景使用较短时限。</summary>
    internal int TurnTimeoutSeconds { get; init; } = 120;

    /// <summary>关闭进程保活：每轮结束即回收 OpenCode 进程。</summary>
    internal bool NoKeepAlive { get; init; }

    /// <summary>平台授权模式（Authorization:Mode）：默认 Claims。</summary>
    internal string AuthorizationMode { get; init; } = nameof(OpenAgent.Capabilities.Security.AgentAuthorizationMode.Claims);

    /// <summary>追加或覆盖任意配置项。</summary>
    internal Dictionary<string, string?> Settings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
