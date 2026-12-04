using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Keeps one store bridge per bot process. The WinForms app can switch game mode while running, which builds a new
/// trade hub: the bridge for the old hub must stop (nothing reads its queue any more) and a new one must start for
/// the new hub. Also shares one event sender, so the updates saved on disk are never handled by two senders at once.
/// </summary>
public static class StoreBridgeRegistry
{
    private static readonly object Sync = new();
    private static object? _hub;
    private static CancellationTokenSource? _cts;
    private static StoreEventSender? _events;

    /// <summary>
    /// Orders this bot process delivered (order id → when). If the store hands one out again before it heard "done"
    /// (the site was unreachable and the customer retried), the bridge repeats "done" instead of trading it twice.
    /// </summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Delivered = new();

    /// <summary>
    /// Registers the bridge for this hub and stops the previous one. Returns null when a bridge for this exact hub is
    /// already running (the bot's Start button calls this again every time).
    /// </summary>
    public static CancellationToken? Register(object hub)
    {
        lock (Sync)
        {
            if (ReferenceEquals(_hub, hub))
                return null;
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _hub = hub;
            return _cts.Token;
        }
    }

    /// <summary>The process-wide event sender (created by the first bridge).</summary>
    public static StoreEventSender Events(Func<string, StoreOrderEvent, Task<bool>> send)
    {
        lock (Sync)
            return _events ??= new StoreEventSender(send, Path.Combine(AppContext.BaseDirectory, "store-pending-events.json"));
    }
}
