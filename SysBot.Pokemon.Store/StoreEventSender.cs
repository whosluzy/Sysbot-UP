using SysBot.Base;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Delivers order events to the store one at a time, in the order they happened, retrying while the website is
/// unreachable.
/// Final events (done / canceled / failed) are never dropped: they are saved to disk until the store accepts them and
/// are re-sent after a bot restart. A lost "done" would otherwise let the order be retried and delivered twice.
/// A final event that keeps failing moves to its own retry lane, so it never holds up other orders' updates.
/// </summary>
public sealed class StoreEventSender
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Channel<Item> _queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<Item> _finalRetries = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Func<string, StoreOrderEvent, Task<bool>> _send;
    private readonly string? _persistPath;
    private readonly object _fileLock = new();
    private readonly List<Item> _unsentFinals = [];
    private readonly TimeSpan _maxBackoff;

    /// <summary>Events queued or being delivered.</summary>
    private int _pending;

    private sealed record Item(string OrderId, StoreOrderEvent Event);

    /// <param name="send">Delivers one event; returns false when it's worth retrying.</param>
    /// <param name="persistPath">File that keeps unsent final events across restarts (null = memory only).</param>
    /// <param name="maxBackoff">Longest wait between retries (tests use a short one).</param>
    public StoreEventSender(Func<string, StoreOrderEvent, Task<bool>> send, string? persistPath = null, TimeSpan? maxBackoff = null)
    {
        _send = send;
        _persistPath = persistPath;
        _maxBackoff = maxBackoff ?? Backoff[^1];
        foreach (var item in LoadPersisted())
            Enqueue(item.OrderId, item.Event, persist: false);
        Task.Run(PumpAsync);
        Task.Run(FinalRetryPumpAsync);
    }

    /// <summary>Final events recovered from disk at start-up.</summary>
    public int Recovered { get; private set; }

    public void Enqueue(string orderId, StoreOrderEvent ev) => Enqueue(orderId, ev, persist: true);

    private void Enqueue(string orderId, StoreOrderEvent ev, bool persist)
    {
        var item = new Item(orderId, ev);
        if (ev.IsFinal)
        {
            lock (_fileLock)
            {
                _unsentFinals.Add(item);
                if (persist)
                    SavePersisted();
            }
        }
        Interlocked.Increment(ref _pending);
        if (!_queue.Writer.TryWrite(item))
            Interlocked.Decrement(ref _pending);
    }

    /// <summary>Waits until everything queued so far has been attempted (used by tests).</summary>
    public async Task FlushAsync(CancellationToken token = default)
    {
        while (Volatile.Read(ref _pending) > 0)
            await Task.Delay(20, token).ConfigureAwait(false);
    }

    private async Task PumpAsync()
    {
        // This loop must never die, or every later order update would be silently lost.
        while (true)
        {
            try
            {
                await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    try
                    {
                        await DeliverAsync(item).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pending);
                    }
                }
                return; // channel completed
            }
            catch (Exception ex)
            {
                SafeLog($"Store event pump error (recovering): {ex.Message}");
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Retries final events forever (with backoff) without blocking the main queue.</summary>
    private async Task FinalRetryPumpAsync()
    {
        while (true)
        {
            try
            {
                await foreach (var item in _finalRetries.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    try
                    {
                        await DeliverAsync(item, startAttempt: 2).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pending);
                    }
                }
                return;
            }
            catch (Exception ex)
            {
                SafeLog($"Store retry pump error (recovering): {ex.Message}");
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }

    private async Task DeliverAsync(Item item, int startAttempt = 0)
    {
        var (orderId, ev) = item;
        var mainLane = startAttempt == 0;
        for (int attempt = startAttempt; ; attempt++)
        {
            bool ok;
            try
            {
                ok = await _send(orderId, ev).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (attempt % 10 == 0)
                    SafeLog($"Store event '{ev.Status}' for order {orderId} failed: {ex.Message}");
                ok = false;
            }
            if (ok)
            {
                if (ev.IsFinal)
                {
                    lock (_fileLock)
                    {
                        _unsentFinals.Remove(item);
                        SavePersisted();
                    }
                }
                return;
            }
            if (ev.IsFinal && mainLane && attempt >= 1)
            {
                // Two quick tries failed: hand it to the retry lane and let other orders' updates through.
                Interlocked.Increment(ref _pending);
                _finalRetries.Writer.TryWrite(item);
                return;
            }
            if (!ev.IsFinal && attempt >= Backoff.Length)
            {
                SafeLog($"Giving up on store event '{ev.Status}' for order {orderId} after {attempt + 1} attempts.");
                return;
            }
            var wait = attempt < Backoff.Length ? Backoff[attempt] : Backoff[^1];
            await Task.Delay(wait < _maxBackoff ? wait : _maxBackoff).ConfigureAwait(false);
        }
    }

    private List<Item> LoadPersisted()
    {
        if (_persistPath == null || !File.Exists(_persistPath))
            return [];
        try
        {
            var items = (JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(_persistPath), Json) ?? [])
                .Where(i => i.Event != null && !string.IsNullOrEmpty(i.OrderId)).ToList();
            Recovered = items.Count;
            if (items.Count > 0)
                SafeLog($"Re-sending {items.Count} store update(s) that didn't reach the store before the last shutdown.", info: true);
            return items;
        }
        catch (Exception ex)
        {
            SafeLog($"Could not read {_persistPath}: {ex.Message}");
            return [];
        }
    }

    /// <summary>Caller holds _fileLock.</summary>
    private void SavePersisted()
    {
        if (_persistPath == null)
            return;
        try
        {
            if (_unsentFinals.Count == 0)
            {
                if (File.Exists(_persistPath))
                    File.Delete(_persistPath);
                return;
            }
            var tmp = _persistPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_unsentFinals, Json));
            File.Move(tmp, _persistPath, overwrite: true);
        }
        catch (Exception ex)
        {
            SafeLog($"Could not save pending store updates: {ex.Message}");
        }
    }

    private static void SafeLog(string message, bool info = false)
    {
        try
        {
            if (info)
                LogUtil.LogInfo(message, "WebTradeNotifier");
            else
                LogUtil.LogError(message, "WebTradeNotifier");
        }
        catch
        {
            /* logging must never break delivery */
        }
    }
}
