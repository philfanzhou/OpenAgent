namespace OpenAgent.Contracts.Configuration;

/// <summary>The authorized resource changed before the update could be applied.</summary>
public sealed class ResourceConflictException() : Exception("资源已发生变化，请刷新后重试。");
