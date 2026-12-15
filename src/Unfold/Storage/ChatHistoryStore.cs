using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class ChatHistoryStore
{
    private const int MaxThreads = 80;

    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private readonly string _filePath;
    private List<SavedChatThread> _threads;
    private long _saveVersion;
    private long _flushedVersion;
    private bool _flushScheduled;

    public event Action? Changed;

    public ChatHistoryStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(JsonFileStore.AppDataDirectory, "chat-history.json")
            : filePath;

        List<SavedChatThread> loaded = JsonFileStore.LoadOrDefault(
            _filePath,
            static () => new List<SavedChatThread>());

        _threads = SanitizeLoaded(loaded);
    }

    public static string BuildKey(string term, string topic) =>
        $"{Normalize(term)}|{Normalize(topic)}";

    public bool TryGet(string term, string topic, out SavedChatThread? thread)
    {
        string normTerm = Normalize(term);
        if (normTerm.Length == 0)
        {
            thread = null;
            return false;
        }

        string normTopic = Normalize(topic);
        string key = $"{normTerm}|{normTopic}";

        lock (_gate)
        {
            foreach (SavedChatThread item in _threads)
            {
                if (string.Equals(item.ChatKey, key, StringComparison.Ordinal))
                {
                    thread = item;
                    return true;
                }
            }

            if (normTopic.Length == 0)
            {
                foreach (SavedChatThread item in _threads)
                {
                    if (string.Equals(Normalize(item.Context.Term), normTerm, StringComparison.Ordinal))
                    {
                        thread = item;
                        return true;
                    }
                }
            }
        }

        thread = null;
        return false;
    }

    public bool HasChat(string term, string topic) => TryGet(term, topic, out _);

    public ChatPresenceSnapshot GetChatPresenceSnapshot()
    {
        lock (_gate)
        {
            var keys = new HashSet<string>(_threads.Count, StringComparer.Ordinal);
            var terms = new HashSet<string>(_threads.Count, StringComparer.Ordinal);
            foreach (SavedChatThread item in _threads)
            {
                keys.Add(item.ChatKey);
                terms.Add(Normalize(item.Context.Term));
            }

            return new ChatPresenceSnapshot(keys, terms);
        }
    }

    public void Save(DeepChatContext context, IReadOnlyList<DeepChatTurn> turns)
    {
        if (context is null || turns is null || Normalize(context.Term).Length == 0 || turns.Count == 0)
        {
            return;
        }

        List<DeepChatTurn> turnsCopy = CopyValidTurns(turns);
        if (turnsCopy.Count == 0)
        {
            return;
        }

        string key = BuildKey(context.Term, context.Topic);
        SavedChatThread entry = new(key, context, turnsCopy, DateTimeOffset.UtcNow);

        bool startFlush;
        lock (_gate)
        {
            var next = new List<SavedChatThread>(Math.Min(_threads.Count + 1, MaxThreads)) { entry };
            foreach (SavedChatThread existing in _threads)
            {
                if (next.Count >= MaxThreads)
                {
                    break;
                }

                if (!string.Equals(existing.ChatKey, key, StringComparison.Ordinal))
                {
                    next.Add(existing);
                }
            }

            _threads = next;
            _saveVersion++;
            startFlush = !_flushScheduled;
            _flushScheduled = true;
        }

        if (startFlush) ScheduleFlush();
        Changed?.Invoke();
    }

    public void ClearAll()
    {
        bool startFlush;
        lock (_gate)
        {
            _threads = new List<SavedChatThread>();
            _saveVersion++;
            startFlush = !_flushScheduled;
            _flushScheduled = true;
        }

        if (startFlush) ScheduleFlush();
        Changed?.Invoke();
    }

    public void Flush()
    {
        lock (_ioGate)
        {
            List<SavedChatThread> snapshot;
            long version;
            lock (_gate)
            {
                if (_flushedVersion >= _saveVersion) return;
                snapshot = _threads;
                version = _saveVersion;
            }

            JsonFileStore.SaveAtomic(_filePath, snapshot);

            lock (_gate)
            {
                if (version > _flushedVersion) _flushedVersion = version;
            }
        }
    }

    private void ScheduleFlush() => _ = Task.Run(FlushLoop);

    private void FlushLoop()
    {
        bool faulted = true;
        bool reschedule = false;
        try
        {
            lock (_ioGate)
            {
                while (true)
                {
                    List<SavedChatThread> snapshot;
                    long version;
                    lock (_gate)
                    {
                        if (_flushedVersion >= _saveVersion)
                        {
                            faulted = false;
                            break;
                        }

                        snapshot = _threads;
                        version = _saveVersion;
                    }

                    try
                    {
                        JsonFileStore.SaveAtomic(_filePath, snapshot);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        break;
                    }

                    lock (_gate)
                    {
                        if (version > _flushedVersion) _flushedVersion = version;
                        if (_flushedVersion >= _saveVersion)
                        {
                            faulted = false;
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (!faulted && _flushedVersion < _saveVersion)
                {
                    reschedule = true;
                }
                else
                {
                    _flushScheduled = false;
                }
            }
        }

        if (reschedule) ScheduleFlush();
    }

    private static List<SavedChatThread> SanitizeLoaded(List<SavedChatThread> loaded)
    {
        var byKey = new Dictionary<string, SavedChatThread>(StringComparer.Ordinal);
        foreach (SavedChatThread? item in loaded)
        {
            if (item?.Context is null || item.Turns is null || Normalize(item.Context.Term).Length == 0)
            {
                continue;
            }

            List<DeepChatTurn> turns = CopyValidTurns(item.Turns);
            if (turns.Count == 0)
            {
                continue;
            }

            string key = BuildKey(item.Context.Term, item.Context.Topic);
            if (!byKey.TryGetValue(key, out SavedChatThread? existing) || item.UpdatedAtUtc >= existing.UpdatedAtUtc)
            {
                byKey[key] = new SavedChatThread(key, item.Context, turns, item.UpdatedAtUtc);
            }
        }

        return byKey.Values
            .OrderByDescending(static t => t.UpdatedAtUtc)
            .Take(MaxThreads)
            .ToList();
    }

    private static List<DeepChatTurn> CopyValidTurns(IReadOnlyList<DeepChatTurn> turns)
    {
        var copy = new List<DeepChatTurn>(turns.Count);
        foreach (DeepChatTurn? turn in turns)
        {
            if (turn is not null && !string.IsNullOrWhiteSpace(turn.Text))
            {
                copy.Add(new DeepChatTurn(turn.IsUser, turn.Text.Trim()));
            }
        }

        return copy;
    }

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string[] parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
            ? string.Empty
            : string.Join(' ', parts).Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}

// Point-in-time view for checking many terms without taking the store lock per lookup.
// Matches ChatHistoryStore.TryGet: exact term|topic key, or any thread for the term when topic is blank.
public readonly struct ChatPresenceSnapshot
{
    private readonly HashSet<string> _keys;
    private readonly HashSet<string> _terms;

    internal ChatPresenceSnapshot(HashSet<string> keys, HashSet<string> terms)
    {
        _keys = keys;
        _terms = terms;
    }

    public bool HasChat(string term, string topic)
    {
        string normTerm = ChatHistoryStore.Normalize(term);
        if (normTerm.Length == 0)
        {
            return false;
        }

        string normTopic = ChatHistoryStore.Normalize(topic);
        return _keys.Contains($"{normTerm}|{normTopic}") ||
               (normTopic.Length == 0 && _terms.Contains(normTerm));
    }
}
