namespace OpenAgent.Contracts.Runtime;

/// <summary>
/// 引擎级内存压力采样（#349）：整机或引擎可见的内存紧张时，准入层把新轮次留在排队
/// 等待而非执行（已在跑的轮次不受影响，也不终止），压力解除后自动放行排队请求。
/// 实现带短 TTL 缓存，避免每个请求都重复读 /proc 或 cgroup 文件。
/// </summary>
public interface IMemoryLoadSource
{
    /// <summary>
    /// 当前是否处于内存高压。采样失败（非 Linux、文件缺失、权限拒绝）一律返回 false：
    /// 压力准入是尽力而为的过载保护，不能因为探测失败而拒绝服务。
    /// </summary>
    bool IsUnderPressure();

    /// <summary>Reclaim idle workers before blocking admission.</summary>
    bool ShouldReclaimIdle() => IsUnderPressure();
}
