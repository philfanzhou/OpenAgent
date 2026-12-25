namespace OpenAgent.Engine.Hosting.Authentication;

/// <summary>
/// Tracks consecutive login failures per username and applies a temporary
/// lockout once the configured threshold is reached. Implementations must be
/// thread safe so Basic requests within one host share the same counters.
/// </summary>
public interface ILoginThrottle
{
    /// <summary>
    /// Checks whether the username is currently locked out. Expired lockouts
    /// are cleared (resetting the failure count) by this call.
    /// </summary>
    /// <param name="username">Username from the incoming credential.</param>
    /// <param name="retryAfter">Remaining lockout duration; zero when not locked out.</param>
    /// <returns>True while the lockout is active.</returns>
    bool IsLockedOut(string username, out TimeSpan retryAfter);

    /// <summary>Records a failed login attempt for the username.</summary>
    void RecordFailure(string username);

    /// <summary>Clears the failure count after a successful login.</summary>
    void RecordSuccess(string username);
}

/// <summary>
/// In-memory <see cref="ILoginThrottle"/> implementation. Suitable for a
/// single-process deployment; swap the DI registration for a distributed
/// implementation (e.g. Redis) when running multiple replicas.
/// </summary>
public sealed class MemoryLoginThrottle : ILoginThrottle
{
    private readonly AgentAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private readonly Dictionary<string, FailureEntry> _failures =
        new(StringComparer.OrdinalIgnoreCase);

    public MemoryLoginThrottle(AgentAuthenticationOptions options, TimeProvider? timeProvider = null)
    {
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsLockedOut(string username, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        string key = username.Trim();
        lock (_sync)
        {
            if (!_failures.TryGetValue(key, out FailureEntry? entry))
            {
                return false;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            // MinValue means the account has never been locked: the failure
            // count is still accumulating. Reset only an expired lockout.
            if (entry.LockedUntil > DateTimeOffset.MinValue && now >= entry.LockedUntil)
            {
                _failures.Remove(key);
                return false;
            }

            if (entry.LockedUntil == DateTimeOffset.MinValue)
            {
                return false;
            }

            retryAfter = entry.LockedUntil - now;
            return true;
        }
    }

    public void RecordFailure(string username)
    {
        // Only the built-in accounts can authenticate. Never allocate counters for arbitrary input.
        if (string.IsNullOrWhiteSpace(username) || !BasicCredentials.IsKnownAccount(username))
        {
            return;
        }

        string key = username.Trim();
        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            // MinValue means the account has never been locked: keep counting.
            // Reset only when a previous lockout has expired.
            if (!_failures.TryGetValue(key, out FailureEntry? entry)
                || (entry.LockedUntil > DateTimeOffset.MinValue && now >= entry.LockedUntil))
            {
                entry = new FailureEntry();
            }

            entry.FailureCount++;
            if (entry.FailureCount >= MaxFailures)
            {
                entry.LockedUntil = now + LockoutDuration;
            }

            _failures[key] = entry;
        }
    }

    public void RecordSuccess(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return;
        }

        lock (_sync)
        {
            _failures.Remove(username.Trim());
        }
    }

    private int MaxFailures => _options.LoginMaxFailures <= 0 ? 3 : _options.LoginMaxFailures;

    private TimeSpan LockoutDuration => TimeSpan.FromSeconds(
        _options.LoginLockoutSeconds <= 0 ? 300 : _options.LoginLockoutSeconds);

    private sealed class FailureEntry
    {
        public int FailureCount { get; set; }

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
