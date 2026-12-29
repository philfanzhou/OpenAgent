namespace OpenAgent.Runtime.OpenCode;

/// <summary>仅由宿主配置的 OpenCode 启动参数，聊天请求不能指定可执行文件或工作目录。</summary>
public sealed class OpenCodeOptions
{
    public const string SectionName = "OpenCode";
    /// <summary>命令名或绝对路径。默认 "opencode"，按 PATH、npm 安装布局解析，Windows 最后经 cmd shim 兜底。</summary>
    public string Executable { get; set; } = "opencode";
    public string[] Arguments { get; set; } = [];
    public string WorkspaceRoot { get; set; } = Path.Combine(Path.GetTempPath(), "openagent-acp");
    /// <summary>Durable native sessions; use a persistent volume. Local to an engine unless this directory is shared.</summary>
    public string SessionStateRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openagent", "sessions");
    /// <summary>
    /// 已提交原生会话状态的保留天数：自最后一次成功提交起算，超期且没有进程在用的归属目录
    /// （原生数据库与工作区）被回收，该会话下一轮回放平台历史。默认 14 天，0 表示不按时间回收。
    /// </summary>
    public int SessionStateRetentionDays { get; set; } = 14;
    public int RequestTimeoutSeconds { get; set; } = 30;
    /// <summary>
    /// 并发闸门排队等待秒数；0（默认）表示沿用 <see cref="RequestTimeoutSeconds"/>。
    /// 与 ACP 启动/请求超时解耦，避免为缩短排队超时而误伤冷启动。
    /// </summary>
    public int QueueTimeoutSeconds { get; set; }
    public int TurnTimeoutSeconds { get; set; } = 1800;
    public int MaxConcurrentTurns { get; set; } = 8;
    public int MaxPromptCharacters { get; set; } = 2 * 1024 * 1024;

    /// <summary>诊断开关：把每轮 usage_update（上下文占用 used/size）写入日志。默认关闭。</summary>
    public bool LogUsageUpdates { get; set; }

    /// <summary>
    /// 空闲进程保活秒数：相同会话归属与启动身份的进程在窗口内复用，追问轮次免付冷启动。
    /// 默认保留 300 秒，最多保留 16 个空闲会话；设为 0 可关闭并在每轮结束时回收全部状态。
    /// </summary>
    public int KeepAliveSeconds { get; set; } = 300;

    /// <summary>空闲会话上限；池满时淘汰最久未使用的会话。</summary>
    public int MaxKeptProcesses { get; set; } = 16;

    /// <summary>Concurrent conversations per shared process. One keeps the exclusive process model.</summary>
    public int SharedSessionsPerProcess { get; set; } = 1;

    /// <summary>Maximum running, starting or idle shared processes on this Engine.</summary>
    public int MaxSharedProcesses { get; set; } = 4;

    /// <summary>单个进程最多服务的 ACP 会话数；超过即销毁重建，约束 harness 侧会话/内存累积。</summary>
    public int MaxSessionsPerProcess { get; set; } = 64;

    /// <summary>
    /// 额外放行的 OpenCode 原生工具名（如 read/edit/write，可带参数模式如 bash[npm *]）。
    /// 默认空：原生工具保持 "*": "deny"，仅平台桥 openagent_* 与透传 MCP/skill 可用。
    /// 放行即把对应主机读写/执行面直接交给 harness 进程（应用层授权，非 OS 沙箱），
    /// 由宿主配置自担；条目参与进程复用身份，改动后不会复用旧权限进程。
    /// </summary>
    public string[] AllowedNativeTools { get; set; } = [];

    /// <summary>
    /// 每个执行进程（含其子进程树）的 CPU 配额核数（#349）：超额先被 cgroup 限速，任务在
    /// 额度内继续执行；达到轮次时限时由既有超时路径停止。0（默认）= 关闭。
    /// 仅 Linux cgroup v2 委托可写时生效，探测失败降级关闭并告警一次。
    /// </summary>
    public double CpuQuotaCores { get; set; }

    /// <summary>
    /// 每个执行进程树的内存上限（MB，#349）：超限的进程组被终止并归因到该轮，用户收到
    /// "本次任务使用的内存超过上限，已停止"。0（默认）= 关闭。大于 0 时共享进程池对该租户
    /// 禁用（进程级限额无法归因到单任务，避免甲超限连坐乙）。仅 Linux cgroup v2 可写时生效。
    /// </summary>
    public int MemoryLimitMegabytes { get; set; }

    /// <summary>
    /// 可选的 cgroup v2 委托根目录（绝对路径）；未设置时按 /proc/self/cgroup 自动定位引擎
    /// 所在 cgroup。运维必须确保该目录对服务账户可写（cgroup 委托），否则限额降级关闭。
    /// </summary>
    public string? CgroupRoot { get; set; }
}
