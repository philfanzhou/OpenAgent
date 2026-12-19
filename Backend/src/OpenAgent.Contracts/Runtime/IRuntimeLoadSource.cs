namespace OpenAgent.Contracts.Runtime;

/// <summary>
/// 单个已注册运行时的轮次占用、名额容量和空闲保活进程数。
/// Engine 使用已注册来源计算心跳负载并暴露指标，当前来源为 OpenCode。
/// Router 动态发现优先使用会话亲和结果，其余选择按心跳负载排序。
/// </summary>
public interface IRuntimeLoadSource
{
    /// <summary>已拿到名额、正在执行的轮次数。</summary>
    int ActiveTurns { get; }

    /// <summary>已到达、还在等待名额的轮次数。</summary>
    int QueuedTurns { get; }

    /// <summary>可同时执行的轮次上限。</summary>
    int TurnCapacity { get; }

    /// <summary>保活池中空闲的运行时进程数。它们不占名额，但每个仍驻留内存。</summary>
    int KeptProcesses { get; }
}

/// <summary>所有运行时共用的宿主准入负载（0–100），与单个驱动名额分别计算。</summary>
public delegate int AdmissionLoadPercent();
