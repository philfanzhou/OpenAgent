using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Requests;
using OpenAgent.Runtime.OpenCode;

namespace OpenAgent.Runtime;

/// <summary>Atomic receipt snapshots on the Engine session volume. The OS releases the writer lease on process exit.</summary>
internal sealed class ConversationTurnJournal(IOptions<OpenCodeOptions> options) : IConversationTurnJournal
{
    private const string RunningState = "running";

    private readonly string _sessionStateRoot = options.Value.SessionStateRoot;

    private string DirectoryFor(string tenant, string user, string conversation)
    {
        byte[] key = JsonSerializer.SerializeToUtf8Bytes(new[] { tenant, user, conversation });
        return Path.Combine(_sessionStateRoot, "turn-receipts", Convert.ToHexStringLower(SHA256.HashData(key)));
    }

    public IConversationTurnWriter Begin(TurnContext turn, string input) => Begin(turn, Guid.NewGuid(), input);

    public IConversationTurnWriter Begin(TurnContext turn, Guid turnId, string input)
    {
        // The journal can write before the runtime first initializes the state root.
        OpenCodeWorkspace.CreatePrivateDirectory(_sessionStateRoot);
        string directory = DirectoryFor(turn.TenantId, turn.UserId, turn.ConversationId!);
        OpenCodeWorkspace.CreatePrivateDirectory(directory);
        var snapshot = new ConversationTurn(turnId.ToString("N"), turn.TraceId, input,
            DateTimeOffset.UtcNow, RunningState, []);
        return new Writer(directory, snapshot);
    }

    public IReadOnlyList<ConversationTurn> Read(string tenantId, string userId, string conversationId)
    {
        string directory = DirectoryFor(tenantId, userId, conversationId);
        if (!Directory.Exists(directory)) return [];
        List<ConversationTurn> turns = [];
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ConversationTurn turn = Load(path);
            if (turn.State == RunningState && !WriterIsLive(Path.ChangeExtension(path, ".lock")))
            {
                // A normal finish may have raced the first read and released its lease.
                turn = Load(path);
                if (turn.State == RunningState) turn = turn with { State = "interrupted" };
            }
            if (turn.State == RunningState && turn.Steps.Any(step => step.State == "waiting"))
                turn = turn with { State = "waiting_approval" };
            if (turn.State is not (RunningState or "waiting_approval"))
            {
                turn = turn with
                {
                    // A dispatched operation can have succeeded externally even if its receipt was lost.
                    Operations = turn.Operations.Select(op => op.State == "pending"
                        ? op with { State = "unknown" } : op).ToArray(),
                    Steps = turn.Steps.Select(step => step.State is "running" or "waiting"
                        ? step with { State = "unknown" } : step).ToArray()
                };
            }
            turns.Add(turn);
        }
        return turns.OrderBy(turn => turn.StartedAt).ThenBy(turn => turn.Id).ToArray();
    }

    private static ConversationTurn Load(string path)
    {
        using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<ConversationTurn>(input) ?? throw new InvalidDataException("Invalid turn receipt.");
    }

    private static bool WriterIsLive(string path)
    {
        try
        {
            using FileStream probe = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException error) when (OpenCodeOwnerLease.IsLockContention(error)) { return true; }
    }

    private sealed class Writer : IConversationTurnWriter
    {
        private readonly object _gate = new();
        private readonly string _path;
        private readonly FileStream _lease;
        private readonly Dictionary<int, long> _started = [];
        private ConversationTurn _turn;
        public string TurnId => _turn.Id;

        internal Writer(string directory, ConversationTurn turn)
        {
            _turn = turn;
            _path = Path.Combine(directory, turn.Id + ".json");
            _lease = new FileStream(Path.ChangeExtension(_path, ".lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try { Save(turn); }
            catch { _lease.Dispose(); throw; }
        }

        public TurnStep? Observe(AgentStreamEvent item)
        {
            lock (_gate)
            {
                if (_turn.State != RunningState) return null;
                if (item.Type == AgentStreamEventType.ExecutionStatus)
                {
                    Save(_turn with { QueueMilliseconds = item.QueueMilliseconds });
                    return null;
                }
                // Sequence is unique within this writer. A duplicate start must not reset its clock.
                long observed = Stopwatch.GetTimestamp();
                var step = TurnStepProjection.Project(_turn.Steps, item);
                if (step != null && !_turn.Steps.Contains(step))
                {
                    if (step.State is "running" or "waiting")
                    {
                        if (!item.IsTerminalToolSnapshot) _started.TryAdd(step.Sequence, observed);
                    }
                    else if (step.State != "unknown" && _started.TryGetValue(step.Sequence, out long start))
                        step = step with { DurationMilliseconds = (long)Stopwatch.GetElapsedTime(start, observed).TotalMilliseconds };

                    List<TurnStep> steps = new(_turn.Steps.Count + 1);
                    steps.AddRange(_turn.Steps);
                    if (step.Sequence > steps.Count) steps.Add(step);
                    else steps[step.Sequence - 1] = step;
                    Save(_turn with { Steps = steps });
                }
                return step;
            }
        }

        public void Fail(string code)
        {
            lock (_gate)
            {
                if (_turn.State == RunningState)
                    Save(_turn with { State = "failed", ErrorCode = code, EndedAt = DateTimeOffset.UtcNow });
            }
        }

        public string Dispatch(string name)
        {
            string id = Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                if (_turn.State != RunningState) throw new InvalidOperationException("Turn already ended.");
                Save(_turn with { Operations = [.. _turn.Operations, new(id, name, "pending", null)] });
            }
            return id;
        }

        public void Acknowledge(string operationId, string result, bool isError)
        {
            lock (_gate)
            {
                Save(_turn with { Operations = _turn.Operations.Select(op => op.Id == operationId
                    ? op with { Result = result, State = isError ? "error" : "completed" } : op).ToArray() });
            }
        }

        public void Finish(string state)
        {
            lock (_gate)
            {
                if (_turn.State == RunningState) Save(_turn with { State = state, EndedAt = DateTimeOffset.UtcNow });
            }
        }

        private void Save(ConversationTurn next)
        {
            string temporary = Path.ChangeExtension(_path, ".tmp");
            using (FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, next);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _turn = next;
        }

        public void Dispose()
        {
            try { Finish("cancelled"); }
            finally
            {
                _lease.Dispose();
                File.Delete(Path.ChangeExtension(_path, ".lock"));
            }
        }
    }
}
