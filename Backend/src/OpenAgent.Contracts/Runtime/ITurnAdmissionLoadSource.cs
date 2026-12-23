namespace OpenAgent.Contracts.Runtime;

/// <summary>平台准入器同一时刻的占用，覆盖所有运行时。</summary>
public readonly record struct TurnAdmissionLoad(int Active, int Queued, int Capacity, bool UnderPressure = false);

/// <summary>独立于驱动名额，避免同一轮在两层相加。</summary>
public interface ITurnAdmissionLoadSource
{
    TurnAdmissionLoad GetLoad();
}
