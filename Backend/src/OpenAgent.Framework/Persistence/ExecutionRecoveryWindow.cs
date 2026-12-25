namespace OpenAgent.Framework;

internal static class ExecutionRecoveryWindow
{
    // 最长排队 1 小时，执行 24 小时，另留 1 小时清理余量。
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);
}
