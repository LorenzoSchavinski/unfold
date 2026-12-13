using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Unfold.Services;

internal sealed class CliRateLimiter
{
    private const int MaxCliRequestsPerMinute = 15;
    private const int MinRemainingSlotsForPreload = 5;
    private const long CliRollingWindowMs = 60_000;
    private const int MinCliSpacingMs = 400;
    private const string RateLimitExceededMessage =
        "Pausing briefly to stay well within your AI plan limits. Try again in a few seconds.";

    private readonly SemaphoreSlim _cliGate = new(1, 1);
    private readonly object _rateLock = new();
    private readonly Queue<long> _cliRequestTimestamps = new(MaxCliRequestsPerMinute);
    private long _lastCliCallCompletedTick;
    private bool _hasCompletedCliCall;

    public bool HasPreloadBudget()
    {
        lock (_rateLock)
        {
            PruneExpiredTimestampsLocked(Environment.TickCount64);
            int remainingSlots = MaxCliRequestsPerMinute - _cliRequestTimestamps.Count;
            return remainingSlots >= MinRemainingSlotsForPreload;
        }
    }

    public async Task<T> ExecuteAsync<T>(
        Func<bool> tryAbortIfPreloadOnly,
        Func<bool> tryAbortBeforeStart,
        Func<long, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        long queueStart = Stopwatch.GetTimestamp();
        bool gateAcquired = false;
        bool callStarted = false;
        try
        {
            await _cliGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            if (tryAbortBeforeStart())
            {
                throw new OperationCanceledException(cancellationToken);
            }

            int delayMs = PrepareCliCallSlot();
            while (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                if (tryAbortBeforeStart())
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                delayMs = GetRemainingSpacingMs();
            }

            RecordCliCallStart(tryAbortIfPreloadOnly, tryAbortBeforeStart);
            callStarted = true;

            long queueWaitMs = (long)Stopwatch.GetElapsedTime(queueStart).TotalMilliseconds;
            return await operation(queueWaitMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (callStarted)
            {
                lock (_rateLock)
                {
                    _lastCliCallCompletedTick = Environment.TickCount64;
                    _hasCompletedCliCall = true;
                }
            }

            if (gateAcquired)
            {
                _cliGate.Release();
            }
        }
    }

    private int PrepareCliCallSlot()
    {
        lock (_rateLock)
        {
            long now = Environment.TickCount64;
            PruneExpiredTimestampsLocked(now);
            if (_cliRequestTimestamps.Count >= MaxCliRequestsPerMinute)
            {
                throw new InvalidOperationException(RateLimitExceededMessage);
            }

            return GetRemainingSpacingMsLocked(now);
        }
    }

    private int GetRemainingSpacingMs()
    {
        lock (_rateLock)
        {
            return GetRemainingSpacingMsLocked(Environment.TickCount64);
        }
    }

    private int GetRemainingSpacingMsLocked(long now)
    {
        if (!_hasCompletedCliCall)
        {
            return 0;
        }

        long elapsed = now - _lastCliCallCompletedTick;
        return elapsed >= MinCliSpacingMs ? 0 : (int)(MinCliSpacingMs - elapsed);
    }

    private void RecordCliCallStart(Func<bool> tryAbortIfPreloadOnly, Func<bool> tryAbortBeforeStart)
    {
        int remaining;
        lock (_rateLock)
        {
            PruneExpiredTimestampsLocked(Environment.TickCount64);
            remaining = MaxCliRequestsPerMinute - _cliRequestTimestamps.Count;
        }

        // Invoke outside _rateLock to avoid nesting entry.Gate inside _rateLock;
        // _cliGate already serializes all callers that enqueue timestamps.
        if (tryAbortBeforeStart() || (remaining < MinRemainingSlotsForPreload && tryAbortIfPreloadOnly()))
        {
            throw new OperationCanceledException();
        }

        lock (_rateLock)
        {
            long now = Environment.TickCount64;
            PruneExpiredTimestampsLocked(now);
            if (_cliRequestTimestamps.Count >= MaxCliRequestsPerMinute)
            {
                throw new InvalidOperationException(RateLimitExceededMessage);
            }

            _cliRequestTimestamps.Enqueue(now);
        }
    }

    private void PruneExpiredTimestampsLocked(long now)
    {
        while (_cliRequestTimestamps.Count > 0 && now - _cliRequestTimestamps.Peek() >= CliRollingWindowMs)
        {
            _cliRequestTimestamps.Dequeue();
        }
    }
}
