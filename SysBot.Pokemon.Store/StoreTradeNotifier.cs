using PKHeX.Core;
using SysBot.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Sends trade progress for a store order back to the website, where the customer's order page shows it live.
/// Counts (Delivered/Total) are for this attempt; the store adds what earlier attempts already delivered.
/// </summary>
public sealed class StoreTradeNotifier<T> : IPokeTradeNotifier<T> where T : PKM, new()
{
    private readonly Action<string, StoreOrderEvent> _report;
    private readonly string _orderId;
    private readonly int _total;
    /// <summary>Highest number of Pokémon delivered in this attempt. Never goes down, even if the trade bot restarts
    /// a bundle from its first Pokémon after a recoverable error.</summary>
    private int _delivered;
    private int _closed;
    private int _missed;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;

    public StoreTradeNotifier(Action<string, StoreOrderEvent> report, string orderId, int total, string attempt = "")
    {
        _report = report;
        _orderId = orderId;
        _total = Math.Max(1, total);
        Attempt = attempt;
    }

    /// <summary>Current claim attempt; updated if the store hands the same order out again while it is still queued here.</summary>
    public string Attempt { get; set; }

    public Action<PokeRoutineExecutor<T>>? OnFinish { private get; set; }

    /// <summary>Raised once the order is over (finished or canceled) so the bridge stops tracking it.</summary>
    public Action? OnClosed { get; set; }

    /// <summary>Raised (after the cancel is reported) when the trade bot couldn't find this customer in Link Trade.
    /// Gets the trade bot that looked. The bridge sets it for real customers' orders only.</summary>
    public Action<PokeRoutineExecutor<T>>? OnNoShow { get; set; }

    /// <summary>Raised when the trade bot delivered this order: it found the customer, so its Switch works. Gets the
    /// trade bot that traded.</summary>
    public Action<PokeRoutineExecutor<T>>? OnDelivered { get; set; }

    /// <summary>True once the trade bot has started on this order.</summary>
    public bool Started { get; private set; }

    /// <summary>True once the whole order was delivered (TradeFinished).</summary>
    public bool Finished { get; private set; }

    public bool IsClosed => _closed != 0;

    /// <summary>The store took the order back (refund, pause, new attempt): stop reporting anything for it.</summary>
    public void Abandon() => Interlocked.Exchange(ref _closed, 1);

    /// <summary>The store handed this order out again while the bot still had it: a new vanish or hang must be reported.</summary>
    public void ResetMissed() => Interlocked.Exchange(ref _missed, 0);

    /// <summary>Last time the trade bot told us anything about this order (UTC). Used to spot trades that hang.</summary>
    public DateTime LastActivity => new(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    private void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    private void Report(StoreOrderEvent ev)
    {
        ev.Attempt = Attempt;
        _report(_orderId, ev);
    }

    public Task SendInitialQueueUpdate() => Task.CompletedTask;

    public void UpdateBatchProgress(int currentBatchNumber, T currentPokemon, int uniqueTradeID)
    {
        Touch();
        if (IsClosed)
            return;
        var deliveredBefore = Math.Clamp(currentBatchNumber - 1, 0, _total);
        if (deliveredBefore <= _delivered)
            return; // same item again (retry) or the bot started the bundle over: nothing new to report
        _delivered = deliveredBefore;
        if (_total > 1)
        {
            Report(new StoreOrderEvent
            {
                Status = "progress",
                Message = $"Pokémon {_delivered} of {_total} delivered. Stay in the trade and offer another Pokémon for the next one.",
                Delivered = _delivered,
                Total = _total,
            });
        }
    }

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, string message)
    {
        Touch();
        LogUtil.LogText($"[Store {_orderId}] {message}");
        if (IsClosed)
            return;
        Report(new StoreOrderEvent { Status = "info", Message = message });
    }

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, PokeTradeSummary message)
    {
        var msg = message.Summary;
        if (message.Details.Count > 0)
            msg += ", " + string.Join(", ", message.Details.Select(z => $"{z.Heading}: {z.Detail}"));
        SendNotification(routine, info, msg);
    }

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, T result, string message)
        => SendNotification(routine, info, message);

    public void TradeInitialize(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info)
    {
        Touch();
        Started = true;
        if (IsClosed)
            return;
        Report(new StoreOrderEvent
        {
            Status = "trading",
            Message = "It's your turn! Start searching in Link Trade now.",
            BotName = routine.InGameName,
            Delivered = _delivered,
            Total = _total,
        });
    }

    public void TradeSearching(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info)
    {
        Touch();
        Started = true;
        if (IsClosed)
            return;
        Report(new StoreOrderEvent
        {
            Status = "searching",
            Message = $"The bot is searching for you now. Its trainer name is {routine.InGameName}.",
            BotName = routine.InGameName,
            Delivered = _delivered,
            Total = _total,
        });
    }

    public void TradeFinished(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, T result)
    {
        Touch();
        // Batches call TradeFinished once, after the whole batch (see the batch loops in each game's trade bot).
        OnFinish?.Invoke(routine);
        Finished = true; // even if the order was abandoned meanwhile: it was delivered, never trade it again
        OnDelivered?.Invoke(routine);
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _delivered = _total;
        Report(new StoreOrderEvent
        {
            Status = "done",
            Message = _total > 1 ? $"All {_total} Pokémon delivered. Enjoy!" : "Trade complete. Enjoy your Pokémon!",
            Delivered = _total,
            Total = _total,
        });
        OnClosed?.Invoke();
    }

    public void TradeCanceled(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, PokeTradeResult msg)
    {
        Touch();
        OnFinish?.Invoke(routine);
        // Only the call that actually ends the order counts (some trade bots report a no-show twice).
        if (Close(Describe(msg)) && msg == PokeTradeResult.NoTrainerFound)
            OnNoShow?.Invoke(routine);
    }

    /// <summary>
    /// The trade vanished from the queue (e.g. the queue was cleared) or hung. Tells the customer it was missed, but
    /// does NOT close the notifier: if the bot was in fact still trading, its later TradeFinished still reports "done".
    /// </summary>
    public void MarkMissing(string reason)
    {
        if (IsClosed || Interlocked.Exchange(ref _missed, 1) != 0)
            return;
        Report(new StoreOrderEvent
        {
            Status = "canceled",
            Message = reason,
            Delivered = _delivered,
            Total = _total,
        });
        // Deliberately no OnClosed: the bridge keeps tracking the order so a later re-claim can tell whether the
        // trade is really gone (queue it again) or was still running (adopt it).
    }

    /// <summary>True once MarkMissing reported this order as missed.</summary>
    public bool IsMissed => _missed != 0;

    /// <summary>Ends the order as missed/canceled. The customer presses "I'm ready" on the website to try again.</summary>
    public void Cancel(string reason) => Close(reason);

    /// <summary>Ends the order as canceled. False if it had already ended (nothing reported).</summary>
    private bool Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return false;
        Report(new StoreOrderEvent
        {
            Status = "canceled",
            Message = reason,
            Delivered = _delivered,
            Total = _total,
        });
        OnClosed?.Invoke();
        return true;
    }

    /// <summary>Plain-language reason for the customer.</summary>
    public static string Describe(PokeTradeResult result) => result switch
    {
        PokeTradeResult.NoTrainerFound => "We couldn't find you in Link Trade in time.",
        PokeTradeResult.TrainerTooSlow => "The trade timed out before a Pokémon was offered.",
        PokeTradeResult.TrainerOfferCanceledQuick => "The trade was canceled on your side.",
        PokeTradeResult.TrainerLeft => "You left the trade before it finished.",
        PokeTradeResult.TrainerRequestBad => "The trade couldn't be completed with the Pokémon you offered.",
        PokeTradeResult.TradeEvolveNotAllowed => "The Pokémon you offered evolves by trading. Offer a different one (or give it an Everstone).",
        PokeTradeResult.SuspiciousActivity => "The trade was blocked by the bot's safety checks. Please contact support.",
        _ => $"The trade didn't go through ({result}).",
    };

    public void SendEtumrepEmbed(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, IReadOnlyList<PA8> pkms) { }

    public void SendIncompleteEtumrepEmbed(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, string msg, IReadOnlyList<PA8> pkms) { }
}
