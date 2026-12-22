using PKHeX.Core;
using SysBot.Base;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Pulls paid orders from the store website and puts them in the normal trade queue, next to Discord requests.
/// The bot only makes outbound requests (no open ports). See SysBot.Pokemon.Store/README.md.
/// </summary>
public sealed class StoreBridge<T> where T : PKM, new()
{
    /// <summary>Store customers get user IDs in a range Discord snowflakes never reach (top 4 bits set).</summary>
    public const ulong StoreUserIdMask = 0xF000_0000_0000_0000;

    /// <summary>How long an order may be missing from the queue before it's treated as removed (e.g. queue cleared).</summary>
    private static readonly TimeSpan MissingGrace = TimeSpan.FromSeconds(20);

    /// <summary>A trade that already started is only treated as gone once it has also been silent this long. A Switch
    /// that starts up clears the "in progress" flag of every trade in this program (CleanStuckTrades), so a trade
    /// running on another Switch can look gone for a moment while it is still going; a live trade reports every
    /// step well within this time (finished, failed or hung ones are still caught: here, or by HungTradeMinutes).</summary>
    private static readonly TimeSpan StartedQuietGrace = TimeSpan.FromMinutes(3);

    /// <summary>Order checks build for at most this long per poll, then the bot checks in with the store before it
    /// builds the rest, so a batch of slow builds never looks like a lost connection on either side.</summary>
    private static readonly TimeSpan VerifyBudget = TimeSpan.FromSeconds(20);

    /// <summary>One store build at a time in this program. The catalog check runs beside the poll loop, and two builds
    /// at once can trip each other up in the legality helper (its shiny retry gives up when another build holds it
    /// for 200 ms, which turns a shiny that can be made into "not legal"). Discord requests aren't covered by this.</summary>
    private static readonly SemaphoreSlim BuildGate = new(1, 1);

    /// <summary>How often the bridge re-checks the bot settings that affect store orders (and logs problems).</summary>
    private static readonly TimeSpan SettingsCheckEvery = TimeSpan.FromMinutes(30);

    /// <summary>A waiting order's place is re-sent at least this often, so the website knows the bot still has it
    /// (and can answer "revoked" if the order was refunded or taken back meanwhile).</summary>
    private static readonly TimeSpan StillInLineEvery = TimeSpan.FromMinutes(3);

    private readonly PokeTradeHub<T> _hub;
    private readonly BotRunner<PokeBotState>? _runner;
    private readonly StoreSettings _settings;
    private readonly StoreApiClient _api;
    private readonly StoreEventSender _events;
    private readonly ConcurrentDictionary<string, ActiveOrder> _active = new();
    private readonly StoreSwitchReboot _reboots = new();

    private sealed class ActiveOrder(ulong userId, int uniqueTradeId, PokeRoutineType routine, StoreTradeNotifier<T> notifier, PokeTradeDetail<T> detail, TradeEntry<T> entry)
    {
        public ulong UserId { get; } = userId;
        public int UniqueTradeId { get; } = uniqueTradeId;
        public PokeRoutineType Routine { get; } = routine;
        public StoreTradeNotifier<T> Notifier { get; } = notifier;
        public PokeTradeDetail<T> Detail { get; } = detail;
        public TradeEntry<T> Entry { get; } = entry;
        public int LastPosition { get; set; } = -1;
        public DateTime LastReportAt { get; set; } = DateTime.UtcNow;
        public DateTime? MissingSince { get; set; }
        public DateTime? MissedAt { get; set; }
    }

    private DateTime _nextSettingsCheck = DateTime.MinValue;
    private bool _pausedOnSite;

    /// <summary>Guards hand-over decisions on an order (revoke, release, re-claim adoption) across threads.</summary>
    private readonly object _orderLock = new();

    /// <summary>Last successful check-in with the store.</summary>
    private DateTime _lastContact = DateTime.UtcNow;
    private bool _contactLost;

    /// <summary>The store moves a quiet bot's waiting orders after 3 minutes; the bot gives them back before that.</summary>
    private static readonly TimeSpan LostContactAfter = TimeSpan.FromMinutes(2);

    /// <summary>Catalog checks run beside the poll loop (a full catalog test-build can take a while).</summary>
    private Task? _catalogCheck;

    private StoreBridge(PokeTradeHub<T> hub, BotRunner<PokeBotState>? runner)
    {
        _hub = hub;
        _runner = runner;
        _settings = hub.Config.Store;
        // A new client (and session) per bridge: after a game-mode switch the store puts this game's orders that the
        // previous bridge had picked up back in line. Events go through one shared sender.
        _api = new StoreApiClient(_settings);
        _events = StoreBridgeRegistry.Events(_api.SendEventAsync);
    }

    private TradeQueueInfo<T> Info => _hub.Queues.Info;
    private static string PkType => typeof(T).Name;

    /// <summary>
    /// Starts the bridge for this hub if the store is enabled and configured. One bridge per process: starting one for
    /// a new hub (the game mode was switched) stops the previous one. Pass the bot runner so the bridge only takes
    /// orders while trade bots are actually running (not stopped or paused).
    /// </summary>
    /// <summary>
    /// Plain http is only accepted where the API key never crosses the internet: this PC or a private home/LAN
    /// address (10.x, 172.16-31.x, 192.168.x). A live website must use https.
    /// </summary>
    internal static bool IsLocalNetwork(Uri url)
    {
        if (url.IsLoopback)
            return true;
        if (!System.Net.IPAddress.TryParse(url.Host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static void TryStart(PokeTradeHub<T> hub, BotRunner<PokeBotState>? runner = null)
    {
        var s = hub.Config.Store;
        if (!s.EnableStore)
            return;
        if (string.IsNullOrWhiteSpace(s.StoreUrl) || string.IsNullOrWhiteSpace(s.ApiKey))
        {
            LogUtil.LogError("Store is enabled but StoreUrl or ApiKey is empty. Store orders will not be processed.", "WebTrade");
            return;
        }
        if (!Uri.TryCreate(s.StoreUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && IsLocalNetwork(url))))
        {
            LogUtil.LogError("Store URL must be https:// (http is only allowed for localhost or a home-network address like 192.168.x.x). Store orders will not be processed.", "WebTrade");
            return;
        }
        if (StoreBridgeRegistry.Register(hub) is not { } token)
            return; // already running for this hub

        var bridge = new StoreBridge<T>(hub, runner);
        Task.Run(() => bridge.RunAsync(token));
        LogUtil.LogInfo($"Store bridge started for {PkType} orders at {s.StoreUrl} (bot name: {bridge._api.Instance}).", "WebTrade");
    }

    private async Task RunAsync(CancellationToken token)
    {
        StoreApiClient.Revoked += OnRevoked;
        TradeSuccessSignal.Succeeded += OnTradeSucceeded;
        try
        {
            await PollAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Store bridge stopped unexpectedly: {ex}", "WebTrade");
        }
        finally
        {
            StoreApiClient.Revoked -= OnRevoked;
            TradeSuccessSignal.Succeeded -= OnTradeSucceeded;
        }
        if (token.IsCancellationRequested)
            HandOffAfterStop();
    }

    /// <summary>
    /// The website took this attempt back (refund, support action, or the customer started a new attempt). If the trade
    /// hasn't started, drop it from the queue so it isn't traded for nothing (or twice).
    /// </summary>
    private void OnRevoked(string orderId, string? attempt)
    {
        lock (_orderLock)
        {
            if (!_active.TryGetValue(orderId, out var a) || a.Notifier.IsClosed)
                return;
            if (!string.IsNullOrEmpty(attempt) && a.Notifier.Attempt != attempt)
                return; // an older attempt's update; the current one is still valid
            // Only drop it if it's provably still waiting: taking it out of a routine queue fails once a trade bot has
            // dequeued it, even before the trade reports "started". A trade that's underway finishes and still reports
            // "done" (the store accepts "done" from any attempt).
            if (a.Notifier.Started || a.Detail.IsProcessing || !TryTakeOutOfQueue(a))
            {
                LogUtil.LogInfo($"Store order {orderId} changed on the website, but its trade is already starting; letting it finish.", "WebTrade");
                return;
            }
            a.Notifier.Abandon();
            _active.TryRemove(new KeyValuePair<string, ActiveOrder>(orderId, a));
            LogUtil.LogInfo($"Store order {orderId} changed on the website (refund, support action or a new attempt); removed it from the queue.", "WebTrade");
        }
    }

    /// <summary>
    /// The store couldn't be reached for a while. It hands a quiet bot's waiting orders to other bots after a few
    /// minutes, so give them back first (only ones no trade bot has picked up), so the same order is never traded by
    /// two bots. "released" is a final event: it's saved and delivered once the store is back.
    /// </summary>
    private void GiveBackWaitingOrdersAfterLostContact()
    {
        var given = 0;
        lock (_orderLock)
        {
            foreach (var (orderId, a) in _active)
            {
                if (a.Notifier.IsClosed || a.MissedAt != null || a.Notifier.Started || a.Detail.IsProcessing)
                    continue;
                if (!TryTakeOutOfQueue(a))
                    continue;
                a.Notifier.Abandon();
                _active.TryRemove(new KeyValuePair<string, ActiveOrder>(orderId, a));
                Report(orderId, new StoreOrderEvent { Status = "released", Attempt = a.Notifier.Attempt, Message = "The trade bot lost its connection to the store; moving you to another bot. Same code, same place in line." });
                given++;
            }
        }
        if (given > 0)
            LogUtil.LogError($"Store unreachable for {(int)LostContactAfter.TotalMinutes} min: gave {given} waiting store order(s) back so another bot can trade them. Trades already running continue.", "WebTrade");
    }

    /// <summary>
    /// This bridge's hub was replaced (game mode switched): orders still waiting in its queue will never be traded,
    /// so they go back in line on the website (customers keep their place). Trades already in progress are left alone.
    /// </summary>
    private void HandOffAfterStop()
    {
        var handedBack = 0;
        foreach (var (orderId, a) in _active)
        {
            if (a.Notifier.IsClosed || a.MissedAt != null)
                continue;
            if (a.Notifier.Started)
            {
                // The switch stopped the trade bots mid-trade; the customer can press "I'm ready" again.
                a.Notifier.MarkMissing("The trade bot was stopped during your trade.");
                continue;
            }
            Report(orderId, new StoreOrderEvent { Status = "requeue", Attempt = a.Notifier.Attempt, Message = "The bot is switching games. You're still in line." });
            handedBack++;
        }
        _active.Clear();
        LogUtil.LogInfo($"Store bridge for {PkType} stopped (game mode changed){(handedBack > 0 ? $"; put {handedBack} waiting order(s) back in line" : "")}.", "WebTrade");
    }

    private async Task PollAsync(CancellationToken token)
    {
        var helloDone = false;
        var nextValidation = DateTime.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!helloDone)
                {
                    // Deliver final updates saved from the last run (e.g. a "done" the store never got) BEFORE
                    // telling the store we restarted; otherwise it would put that delivered order back in line.
                    if (_events.Recovered > 0)
                    {
                        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                        try { await _events.FlushAsync(wait.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw new InvalidOperationException("store unreachable; saved updates not delivered yet"); }
                    }
                    var requeued = await _api.HelloAsync(PkType, token).ConfigureAwait(false);
                    helloDone = true;
                    if (requeued > 0)
                        LogUtil.LogInfo($"Store: put {requeued} order(s) from the previous run back in line.", "WebTrade");
                }

                if (DateTime.UtcNow >= nextValidation && (_catalogCheck == null || _catalogCheck.IsCompleted))
                {
                    // Runs beside the poll loop: test-building the whole catalog must never delay check-ins (the store
                    // would think this bot is gone and move its orders). Own try/catch: never stops claiming.
                    nextValidation = DateTime.UtcNow.AddHours(6);
                    _catalogCheck = Task.Run(async () =>
                    {
                        try
                        {
                            await ValidateCatalogAsync(token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            // Includes HTTP timeouts (TaskCanceledException): retry soon instead of in 6 hours.
                            nextValidation = DateTime.UtcNow.AddMinutes(10);
                            LogUtil.LogError($"Store catalog check failed (will retry in 10 min): {ex.Message}", "WebTrade");
                        }
                    }, token);
                }

                // Custom orders are test-built as soon as they are paid, so a build the bot can't make is refunded
                // before the customer goes to their Switch. Own try/catch: never blocks claiming.
                try
                {
                    await VerifyPaidOrdersAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogUtil.LogError($"Store order check failed: {ex.Message}", "WebTrade");
                }

                CheckActiveOrders();

                if (DateTime.UtcNow >= _nextSettingsCheck)
                {
                    _nextSettingsCheck = DateTime.UtcNow + SettingsCheckEvery;
                    WarnAboutSettings();
                }

                // Lost the store for a while: give waiting orders back before the store hands them to other bots.
                if (!_contactLost && DateTime.UtcNow - _lastContact > LostContactAfter)
                {
                    _contactLost = true;
                    GiveBackWaitingOrdersAfterLostContact();
                }

                // Check in on every poll, even when this bot can't take anything (trade bots stopped, queue closed or
                // full): the store only moves a bot's orders when it stops hearing from it, and a bot still trading
                // what it holds must never look gone. Every check-in carries this bot's load. With several bots for
                // the same game the store hands each order to the bot that will start it soonest, and keeps orders on
                // the website until a bot is close to free, so one bot never hoards the line while another sits idle.
                var (canSingle, canBatch) = Capabilities();
                var accepting = (canSingle || canBatch) && _hub.Config.Queues.CanQueue;
                {
                    var take = accepting && CanTakeOrder();
                    var load = Load();
                    if (!accepting)
                        load.Slots = 0; // not taking store orders at all: the website shows this bot as not trading
                    var reply = await _api.ClaimAsync(PkType, take && canSingle, take && canBatch, load, token).ConfigureAwait(false);
                    _lastContact = DateTime.UtcNow;
                    if (_contactLost)
                    {
                        _contactLost = false;
                        LogUtil.LogInfo("Store: connection is back.", "WebTrade");
                    }
                    HandleReleases(reply.Release);
                    if (reply.Paused != _pausedOnSite)
                    {
                        _pausedOnSite = reply.Paused;
                        LogUtil.LogInfo(reply.Paused
                            ? "Store: staff paused this bot on the website. It finishes what it holds but gets no new store orders (Discord is unaffected)."
                            : "Store: this bot was resumed on the website and takes store orders again.", "WebTrade");
                    }
                    if (reply.Order != null)
                    {
                        Process(reply.Order);
                        continue; // the store may have planned more orders for this bot; ask again right away
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogUtil.LogError($"Store poll failed: {ex.Message}", "WebTrade");
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.PollSeconds, 2, 60)), token).ConfigureAwait(false);
        }
    }

    /// <summary>Test-builds every product in the store so nothing the bot can't make is ever sold.</summary>
    private async Task ValidateCatalogAsync(CancellationToken token)
    {
        var items = await _api.GetCatalogAsync(PkType, token).ConfigureAwait(false);
        var all = await Task.Run(() => items.Select(i => BatchProblem(i.Sets.Count) is { } p
            ? new StoreValidationResult { Slug = i.Slug, Ok = false, Reason = p }
            : Validate(i)).ToList(), token).ConfigureAwait(false);
        // A build that only timed out or hit a passing error says nothing about the product: never hide it for that.
        foreach (var r in all.Where(Inconclusive))
            LogUtil.LogInfo($"Store product {r.Slug} check inconclusive ({r.Reason}); will retry next check.", "WebTrade");
        var results = all.Where(r => !Inconclusive(r)).ToList();
        // Small batches: one post of ~2,500 results can outlast the HTTP timeout.
        foreach (var chunk in results.Chunk(250))
            await _api.PostValidationAsync([.. chunk], token).ConfigureAwait(false);
        foreach (var r in results.Where(r => !r.Ok))
            LogUtil.LogError($"Store product '{r.Slug}' can't be built ({r.Reason}); it is hidden from sale.", "WebTrade");
        LogUtil.LogInfo($"Store catalog checked: {results.Count(r => r.Ok)}/{results.Count} products OK.", "WebTrade");
    }

    private static readonly TimeSpan VerifyEvery = TimeSpan.FromSeconds(30);
    private DateTime _nextVerify = DateTime.MinValue;

    /// <summary>A build that failed for a passing reason (timeout under load, unexpected error), not because the
    /// Pokémon can't exist: don't report it, so the store doesn't refund a buildable order; the next check retries.</summary>
    private static bool Inconclusive(StoreValidationResult r) =>
        !r.Ok && r.Reason is { } why && (why.Contains("timed out", StringComparison.OrdinalIgnoreCase) || why.Contains("error:", StringComparison.OrdinalIgnoreCase));

    /// <summary>Orders the store handed out for checking that aren't built yet (it doesn't offer them again meanwhile).</summary>
    private readonly Queue<StoreCatalogItem> _toVerify = new();

    private async Task VerifyPaidOrdersAsync(CancellationToken token)
    {
        if (_toVerify.Count == 0)
        {
            if (DateTime.UtcNow < _nextVerify)
                return;
            _nextVerify = DateTime.UtcNow + VerifyEvery;
            foreach (var item in await _api.GetOrdersToVerifyAsync(PkType, token).ConfigureAwait(false))
                _toVerify.Enqueue(item);
            if (_toVerify.Count == 0)
                return;
        }
        // Build until the budget is used up (always at least one), then the poll loop checks in with the store before
        // the rest are built on the next polls. Only this loop touches the backlog, one step at a time.
        var all = await Task.Run(() =>
        {
            var started = DateTime.UtcNow;
            var built = new List<StoreValidationResult>();
            while (_toVerify.Count > 0 && (built.Count == 0 || DateTime.UtcNow - started < VerifyBudget))
            {
                var i = _toVerify.Dequeue();
                built.Add(BatchProblem(i.Sets.Count) is { } p ? new StoreValidationResult { Slug = i.Slug, Ok = false, Reason = p } : Validate(i));
            }
            return built;
        }, token).ConfigureAwait(false);
        foreach (var r in all.Where(Inconclusive))
            LogUtil.LogInfo($"Store order {r.Slug} check inconclusive ({r.Reason}); will retry.", "WebTrade");
        var results = all.Where(r => !Inconclusive(r)).ToList();
        if (results.Count == 0)
            return;
        await _api.PostVerifyAsync(results, token).ConfigureAwait(false);
        foreach (var r in results)
        {
            if (r.Ok)
                LogUtil.LogInfo($"Store order {r.Slug} checked: OK.", "WebTrade");
            else
                LogUtil.LogError($"Store order {r.Slug} can't be built ({r.Reason}); the store will refund it.", "WebTrade");
        }
    }

    public static StoreValidationResult Validate(StoreCatalogItem item)
    {
        string? reason = item.Sets.Count == 0 ? "no sets" : null;
        for (int i = 0; reason == null && i < item.Sets.Count; i++)
        {
            if (BuildOne(item.Sets[i], out var error) == null)
                reason = item.Sets.Count == 1 ? error : $"Pokémon {i + 1}: {error}";
        }
        return new StoreValidationResult { Slug = item.Slug, Ok = reason == null, Reason = reason };
    }

    /// <summary>Builds one set, one store build at a time (see <see cref="BuildGate"/>).</summary>
    private static T? BuildOne(string setText, out string error)
    {
        BuildGate.Wait();
        try
        {
            return StorePokemonBuilder<T>.Build(setText, out error);
        }
        finally
        {
            BuildGate.Release();
        }
    }

    /// <summary>Most Pokémon one trade session can hand over (a full party).</summary>
    public const int MaxPerStoreTrade = 6;

    /// <summary>
    /// Bundles and carts are batch trades. Website orders are paid (premium), so the Discord batch settings
    /// (Allow Batch Trades, Maximum Pokémon per Trade) don't limit them; only the game's party size does.
    /// </summary>
    private static string? BatchProblem(int count)
        => count > MaxPerStoreTrade ? $"order has {count} Pokémon but one trade session holds at most {MaxPerStoreTrade}" : null;

    /// <summary>
    /// This bot's load for the store's dispatcher: Switches running, how many are mid-trade, and how many trades a new
    /// store order would wait behind (paying customers skip part of the free users, as Queues > Favoritism says).
    /// </summary>
    private StoreLoad Load()
    {
        var slots = ActiveTradeRoutines().Count(IsTradeRoutine);
        int busy = 0, favoredWaiting = 0, regularWaiting = 0;
        try
        {
            busy = Info.UserCount(e => e.Trade.IsProcessing);
            favoredWaiting = Info.UserCount(e => !e.Trade.IsProcessing && e.Trade.IsFavored);
            regularWaiting = Info.UserCount(e => !e.Trade.IsProcessing && !e.Trade.IsFavored);
        }
        catch (Exception)
        {
            /* the queue changed while counting; report what we have */
        }
        var storeWaiting = _active.Values.Count(a => !a.Notifier.IsClosed && a.MissedAt == null && !a.Notifier.Started && !a.Detail.IsProcessing);
        var fav = _hub.Config.Favoritism;
        var regularAhead = _settings.PriorityForStoreOrders && fav.EnableFavoritism
            ? RegularUsersAhead(regularWaiting, fav.SkipPercentage, fav.MinimumRegularUsersFirst)
            : regularWaiting;
        return new StoreLoad
        {
            Slots = slots,
            Busy = busy,
            Ahead = favoredWaiting + regularAhead,
            Waiting = favoredWaiting + regularWaiting,
            StoreWaiting = storeWaiting,
            PollSeconds = Math.Clamp(_settings.PollSeconds, 2, 60),
        };
    }

    /// <summary>Free users a favored entry still waits behind (same rule as FavoredCPQ's insert position).</summary>
    public static int RegularUsersAhead(int regular, int skipPercentage, int minimumFirst)
    {
        if (regular <= 0)
            return 0;
        var ahead = (int)Math.Ceiling(regular * ((100 - Math.Clamp(skipPercentage, 0, 100)) / 100.0));
        if (regular >= minimumFirst)
            ahead = Math.Max(minimumFirst, ahead);
        return Math.Min(regular, Math.Max(0, ahead));
    }

    private static bool IsTradeRoutine(PokeRoutineType r) => r is PokeRoutineType.FlexTrade or PokeRoutineType.LinkTrade or PokeRoutineType.Batch;

    /// <summary>
    /// The store wants these waiting orders back because another bot can start them sooner. Only a trade still sitting
    /// in a routine queue is given back (removing it from the queue is what proves no trade bot has picked it up);
    /// anything already picked up just finishes here.
    /// </summary>
    private void HandleReleases(List<StoreRelease>? releases)
    {
        if (releases == null || releases.Count == 0)
            return;
        lock (_orderLock)
        foreach (var r in releases)
        {
            if (string.IsNullOrEmpty(r.OrderId) || !_active.TryGetValue(r.OrderId, out var a) || a.Notifier.IsClosed || a.MissedAt != null)
                continue;
            if (!string.IsNullOrEmpty(r.Attempt) && a.Notifier.Attempt != r.Attempt)
                continue;
            if (a.Notifier.Started || a.Detail.IsProcessing || !TryTakeOutOfQueue(a))
            {
                LogUtil.LogInfo($"Store order {r.OrderId}: the store offered it to another bot, but it's already starting here.", "WebTrade");
                continue;
            }
            a.Notifier.Abandon();
            _active.TryRemove(new KeyValuePair<string, ActiveOrder>(r.OrderId, a));
            Report(r.OrderId, new StoreOrderEvent { Status = "released", Attempt = a.Notifier.Attempt, Message = "Moved to a trade bot that's free sooner. Same code, same place in line." });
            LogUtil.LogInfo($"Store order {r.OrderId} handed to another bot that is free sooner.", "WebTrade");
        }
    }

    /// <summary>Removes a waiting trade from the routine queues and the user list. False if no routine queue had it
    /// (a trade bot already dequeued it), in which case nothing is changed.</summary>
    private bool TryTakeOutOfQueue(ActiveOrder a)
    {
        var removed = 0;
        try
        {
            foreach (var q in _hub.Queues.AllQueues)
                removed += q.Remove(a.Detail);
            if (removed == 0)
                return false;
            Info.Remove(a.Entry);
            if (a.Detail.TotalBatchTrades > 1)
                SysBot.Pokemon.Helpers.BatchTradeTracker<T>.Instance.ReleaseBatch(a.UserId, a.UniqueTradeId);
            return true;
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Store: could not hand a trade to another bot: {ex.Message}", "WebTrade");
            return removed > 0;
        }
    }

    private bool CanTakeOrder()
    {
        if (!Info.GetCanQueue()) // queue open, not full, trade bots ready
            return false;
        if (_settings.MaxQueuedBeforePause > 0 && Info.Count >= _settings.MaxQueuedBeforePause)
            return false;
        return true;
    }

    /// <summary>
    /// Which store orders this bot can actually trade right now. Single Pokémon go in the LinkTrade queue and bundles
    /// in the Batch queue; a trade bot running FlexTrade takes both, LinkTrade only singles, anything else neither.
    /// The store only hands out orders that fit, so nothing waits forever in a queue no bot reads.
    /// </summary>
    private (bool Single, bool Batch) Capabilities()
    {
        bool single = false, batch = false;
        foreach (var routine in ActiveTradeRoutines())
        {
            if (routine == PokeRoutineType.FlexTrade)
            {
                single = batch = true;
                break;
            }
            if (routine == PokeRoutineType.LinkTrade)
                single = true;
        }
        return (single, batch); // Discord's Allow Batch Trades doesn't apply to paid website orders
    }

    /// <summary>
    /// A trade bot couldn't find a real website customer in Link Trade (called from its trade, right after the cancel
    /// was reported). Once it missed the same customer StoreSettings.RebootAfterSameCustomerMisses times (within 12 h),
    /// that Switch is rebooted with its own panel buttons: Idle now (it finishes this trade and takes no new one), then
    /// Reboot. Meanwhile the website sends that customer to another bot of the game when one is online, and this
    /// program's other Switches keep taking its queue. The same reboot happens after
    /// StoreSettings.RebootAfterMissesInARow misses in a row for any customers with no successful trade in between.
    /// </summary>
    private void NoShow(PokeRoutineExecutor<T> bot, string customer)
    {
        var limit = _settings.RebootAfterSameCustomerMisses;
        var rowLimit = _settings.RebootAfterMissesInARow;
        if (limit <= 0 && rowLimit <= 0)
            return;
        var name = bot.Connection.Name;
        var count = _reboots.CountNoShow(bot, customer, limit, rowLimit, out var rebootNow, out var inARow);
        if (!rebootNow)
        {
            if (count > 0 && limit > 0)
                LogUtil.LogInfo($"Store: {name} couldn't find a website customer ({count} times for this customer; it reboots automatically at {limit}).", "WebTrade");
            return;
        }

        // Either the same customer was missed too often, or too many customers in a row with no successful trade.
        var why = inARow ? $"website customers {rowLimit} times in a row" : $"the same website customer {limit} times";
        var panel = PanelFor(bot);
        if (panel == null || !panel.Idle())
        {
            _reboots.Done(bot);
            LogUtil.LogError($"Store: {name} couldn't find {why}, but it can't be rebooted automatically right now (stopped, set to Idle, or not in this program's bot list). Reboot it from its panel if it keeps missing customers.", "WebTrade");
            return;
        }
        LogUtil.LogInfo($"Store: {name} couldn't find {why}. It finishes this trade, then reboots (the same as its Reboot button). Other Switches keep trading.", "WebTrade");
        _ = Task.Run(async () =>
        {
            try
            {
                await StoreSwitchReboot.RebootAsync(panel, m => LogUtil.LogInfo($"Store: {m}", "WebTrade")).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogUtil.LogError($"Store: the automatic reboot of {name} failed ({ex.Message}). Check it on its panel.", "WebTrade");
            }
            finally
            {
                _reboots.Done(bot);
            }
        });
    }

    /// <summary>A trade bot made a successful trade (Discord or website): its Switch works, so its miss counts start over.</summary>
    private void OnTradeSucceeded(PokeRoutineExecutorBase bot) => _reboots.Traded(bot);

    /// <summary>The panel controls of the program's bot that is this trade bot, or null if it isn't in the bot list.</summary>
    private BotSourcePanel? PanelFor(PokeRoutineExecutor<T> bot)
    {
        if (_runner == null)
            return null;
        BotSource<PokeBotState>[] bots;
        try
        {
            bots = [.. _runner.Bots]; // the UI can add or remove bots at any time
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        var source = Array.Find(bots, b => ReferenceEquals(b.Bot, bot));
        if (source == null)
            return null;
        var recovery = (_runner as RecoverableBotRunner<PokeBotState>)?.RecoveryService;
        return new BotSourcePanel(source, recovery, bot.Config.CurrentRoutineType);
    }

    /// <summary>Routines of the trade bots that are running and not paused right now (stopped bots keep their old routine).</summary>
    private List<PokeRoutineType> ActiveTradeRoutines()
    {
        var routines = new List<PokeRoutineType>();
        if (_runner == null)
        {
            foreach (var bot in _hub.Bots.ToArray())
                routines.Add(bot.Config.CurrentRoutineType);
            return routines;
        }
        BotSource<PokeBotState>[] bots;
        try
        {
            bots = [.. _runner.Bots]; // the UI can add or remove bots at any time
        }
        catch (InvalidOperationException)
        {
            return routines; // list changed while copying; try again next poll
        }
        foreach (var b in bots)
        {
            // IsRunning is already true while a bot is still trying to reach its console (crash recovery retries):
            // a Switch that isn't connected must not be offered to the store.
            if (b.IsRunning && !b.IsPaused && b.Bot.Connection.Connected)
                routines.Add(b.Bot.Config.CurrentRoutineType);
        }
        return routines;
    }

    /// <summary>Logs bot settings that would make store orders fail (checked at start and every 30 minutes).</summary>
    private void WarnAboutSettings()
    {
        var (single, batch) = Capabilities();
        if (!single && !batch)
            LogUtil.LogError("Store: no trade bot is running FlexTrade or LinkTrade, so store orders can't be traded. Set your trade bots' routine to FlexTrade.", "WebTrade");
        else if (!batch)
            LogUtil.LogError("Store: bundles can't be traded right now (they need a trade bot on the FlexTrade routine with Allow Batch Trades on). Single Pokémon still go out.", "WebTrade");
    }

    private void Report(string orderId, StoreOrderEvent ev) => _events.Enqueue(orderId, ev);

    private void Process(StoreOrder order)
    {
        try
        {
            ProcessCore(order);
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Store order {order.OrderId} hit an error: {ex}", "WebTrade");
            // Tagged with its attempt, so a late one can't send a newer attempt of the order back in line.
            Report(order.OrderId, new StoreOrderEvent { Status = "requeue", Attempt = order.Attempt, Message = "Hit a snag preparing your order. Trying again shortly." });
        }
    }

    private void ProcessCore(StoreOrder order)
    {
        // Already delivered by this bot, but the store never heard (it was unreachable and the customer retried):
        // say "done" again instead of trading it a second time.
        if (StoreBridgeRegistry.Delivered.ContainsKey(order.OrderId))
        {
            LogUtil.LogInfo($"Store order {order.OrderId} was already delivered; telling the store again instead of trading it twice.", "WebTrade");
            Report(order.OrderId, new StoreOrderEvent { Status = "done", Attempt = order.Attempt, Message = "Already delivered. Enjoy your Pokémon!", Delivered = order.Sets.Count, Total = order.Sets.Count });
            return;
        }

        // The store handed out an order this bot still has queued (customer retried / claim lease expired while the
        // confirmation was in flight). Keep the existing queue entry and just adopt the new attempt id.
        if (_active.TryGetValue(order.OrderId, out var existing) && !existing.Notifier.IsClosed && existing.MissedAt != null && !IsPresent(existing))
        {
            // We told the customer it was missed and the trade really is gone: forget it and queue a fresh one.
            _active.TryRemove(new KeyValuePair<string, ActiveOrder>(order.OrderId, existing));
            existing = null;
        }
        if (existing != null)
        {
            lock (_orderLock)
            {
                // Re-checked under the lock: a revoke may have dropped it a moment ago, then it's queued fresh below.
                if (!existing.Notifier.IsClosed)
                {
                    existing.MissedAt = null;
                    existing.MissingSince = null;
                    existing.Notifier.Attempt = order.Attempt;
                    existing.Notifier.ResetMissed();
                    existing.LastPosition = -1;
                    existing.LastReportAt = DateTime.UtcNow;
                    Report(order.OrderId, existing.Notifier.Started
                        ? new StoreOrderEvent { Status = "trading", Attempt = order.Attempt, Message = "Your trade is in progress.", Total = order.Sets.Count }
                        : new StoreOrderEvent { Status = "queued", Attempt = order.Attempt, Message = "You're in the bot's line. Keep this page open.", Total = order.Sets.Count });
                    return;
                }
            }
        }

        var total = order.Sets.Count;
        if (total == 0)
        {
            Fail(order, "This order has no Pokémon attached.");
            return;
        }
        if (order.TradeCode is < 0 or > 99_999_999)
        {
            Fail(order, "This order has an invalid trade code.");
            return;
        }
        if (BatchProblem(total) is { } batchProblem)
        {
            LogUtil.LogError($"Store order {order.OrderId}: {batchProblem}.", "WebTrade");
            Fail(order, "This bundle can't be traded right now. Support has been notified and will fix or refund it.");
            return;
        }

        var pokemon = new List<T>(total);
        foreach (var setText in order.Sets)
        {
            var pk = BuildOne(setText, out var error);
            if (pk == null)
            {
                LogUtil.LogError($"Store order {order.OrderId}: could not build set:\n{setText}\nReason: {error}", "WebTrade");
                Fail(order, "We couldn't prepare one of your Pokémon. Support has been notified and will fix or refund it.");
                return;
            }
            pokemon.Add(pk);
        }

        var userId = UserIdFor(order.CustomerId);
        var name = string.IsNullOrWhiteSpace(order.CustomerName) ? "Trainer" : order.CustomerName;
        var trainer = new PokeTradeTrainerInfo(name, userId);
        var uniqueTradeId = GenerateUniqueTradeId();
        var notifier = new StoreTradeNotifier<T>(Report, order.OrderId, total, order.Attempt);

        // Paying customers get the same queue boost as favored Discord roles (Queues > Favoritism settings decide how
        // far ahead they go; free users are never starved).
        var favored = _settings.PriorityForStoreOrders;
        // HOME-tracked Pokemon must keep their original trainer, so never rewrite the OT for them.
        var keepOT = pokemon.Any(p => p is IHomeTrack { HasTracker: true });
        PokeTradeDetail<T> detail;
        PokeRoutineType routine;
        if (total == 1)
        {
            routine = PokeRoutineType.LinkTrade;
            detail = new PokeTradeDetail<T>(pokemon[0], trainer, notifier, PokeTradeType.Specific, order.TradeCode,
                favored, uniqueTradeID: uniqueTradeId, ignoreAutoOT: keepOT);
        }
        else
        {
            routine = PokeRoutineType.Batch;
            detail = new PokeTradeDetail<T>(pokemon[0], trainer, notifier, PokeTradeType.Batch, order.TradeCode,
                favored, null, 1, total, false, uniqueTradeID: uniqueTradeId, ignoreAutoOT: keepOT)
            {
                BatchTrades = pokemon,
            };
        }
        // A Switch that misses the same real website customer several times gets rebooted (admin and test orders never
        // count as misses). Any successful trade on that Switch starts its counts over (OnTradeSucceeded).
        var customer = order.CustomerId;
        if (!order.Test)
            notifier.OnNoShow = bot => NoShow(bot, customer);

        var entry = new TradeEntry<T>(detail, userId, routine, name, uniqueTradeId);

        // Track before queueing so a trade that starts instantly still finds its entry.
        var active = new ActiveOrder(userId, uniqueTradeId, routine, notifier, detail, entry);
        _active[order.OrderId] = active;
        // Only remove our own entry, never a newer one for the same order. Remember deliveries (see ProcessCore).
        notifier.OnClosed = () =>
        {
            if (notifier.Finished)
                StoreBridgeRegistry.Delivered[order.OrderId] = DateTime.UtcNow;
            _active.TryRemove(new KeyValuePair<string, ActiveOrder>(order.OrderId, active));
        };

        // "queued" goes out before the trade can start, so the customer's page never moves backwards.
        Report(order.OrderId, new StoreOrderEvent { Status = "queued", Attempt = order.Attempt, Message = "You're in the bot's line. Keep this page open.", Total = total });

        var added = Info.AddToTradeQueue(entry, userId);
        if (added == QueueResultAdd.Added)
        {
            LogUtil.LogInfo($"Store order {order.OrderId} queued for {name} ({total} Pokémon).", "WebTrade");
            return;
        }

        _active.TryRemove(new KeyValuePair<string, ActiveOrder>(order.OrderId, active));
        switch (added)
        {
            case QueueResultAdd.AlreadyInQueue:
                Report(order.OrderId, new StoreOrderEvent { Status = "requeue", Attempt = order.Attempt, Message = "You already have a trade in progress. This order starts right after it." });
                break;
            case QueueResultAdd.QueueFull:
                Report(order.OrderId, new StoreOrderEvent { Status = "requeue", Attempt = order.Attempt, Message = "The queue is full right now. Your order will start shortly." });
                break;
            default:
                Fail(order, "One of the held items in this order can't be traded.");
                break;
        }
    }

    /// <summary>Sends queue position changes and notices orders that vanished from the queue without finishing.</summary>
    private void CheckActiveOrders()
    {
        foreach (var (orderId, at) in StoreBridgeRegistry.Delivered)
        {
            if (DateTime.UtcNow - at > TimeSpan.FromHours(24))
                StoreBridgeRegistry.Delivered.TryRemove(orderId, out _);
        }

        foreach (var (orderId, a) in _active)
        {
            if (a.Notifier.IsClosed)
            {
                _active.TryRemove(orderId, out _);
                continue;
            }

            if (a.MissedAt != null)
            {
                // Already reported missed; kept only so a re-claim can decide. Forget it after a while.
                if (DateTime.UtcNow - a.MissedAt > TimeSpan.FromHours(2))
                    _active.TryRemove(new KeyValuePair<string, ActiveOrder>(orderId, a));
                continue;
            }

            if (a.Notifier.Started && IsHung(a))
            {
                // The trade bot started this order, then went silent for far longer than any trade takes. Some
                // failure paths end a trade without telling anyone, which would leave the customer stuck on
                // "Trading now" and block their next order. Free it so they can press "I'm ready" again.
                LogUtil.LogError($"Store order {orderId}: no word from the trade bot for {(int)(DateTime.UtcNow - a.Notifier.LastActivity).TotalMinutes} min after it started; releasing it so the customer can retry.", "WebTrade");
                Release(a);
                a.Notifier.MarkMissing("The trade timed out on our side.");
                a.MissedAt = DateTime.UtcNow;
                continue;
            }

            var pos = Info.CheckPosition(a.UserId, a.UniqueTradeId, a.Routine);
            if (!pos.InQueue && !IsPresent(a))
            {
                if (a.Notifier.Started && DateTime.UtcNow - a.Notifier.LastActivity < StartedQuietGrace)
                {
                    // Started and still reporting: maybe trading on another Switch whose flag a start-up just cleared.
                    a.MissingSince = null;
                    continue;
                }
                a.MissingSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - a.MissingSince > MissingGrace)
                {
                    LogUtil.LogInfo($"Store order {orderId} is no longer in the queue; marking it missed.", "WebTrade");
                    a.Notifier.MarkMissing("Your trade was removed from the queue.");
                    a.MissedAt = DateTime.UtcNow;
                }
                continue;
            }
            a.MissingSince = null;

            // A trade bot started this order, hit an error and put it back in the queue for another try, and now no
            // trade bot is running to take it (its Switch stayed unreachable). The website still shows "trading", so
            // without this the customer waits out HungTradeMinutes. Only an order taken out of a routine queue is
            // marked missed: that proves no trade bot holds it, so a trade that is really running is never touched.
            if (a.Notifier.Started && !a.Detail.IsProcessing
                && DateTime.UtcNow - a.Notifier.LastActivity > StartedQuietGrace
                && !ActiveTradeRoutines().Any(IsTradeRoutine))
            {
                lock (_orderLock)
                {
                    if (!a.Notifier.IsClosed && TryTakeOutOfQueue(a))
                    {
                        LogUtil.LogError($"Store order {orderId}: it was put back in the queue after an error and no trade bot is running to retry it; marking it missed so the customer can retry.", "WebTrade");
                        a.Notifier.MarkMissing("The trade bot lost its connection on our side.");
                        a.MissedAt = DateTime.UtcNow;
                    }
                }
                continue;
            }

            if (a.Notifier.Started || pos.Position <= 0)
                continue;
            // Send when the place changes, and every few minutes anyway so the website knows the bot still holds it.
            if (pos.Position == a.LastPosition && DateTime.UtcNow - a.LastReportAt < StillInLineEvery)
                continue;
            a.LastPosition = pos.Position;
            a.LastReportAt = DateTime.UtcNow;
            Report(orderId, new StoreOrderEvent
            {
                Status = "position",
                Attempt = a.Notifier.Attempt,
                Message = pos.Position == 1 ? "You're next!" : $"You're number {pos.Position} in line.",
                Position = pos.Position,
                EtaMinutes = Eta(pos.Position),
            });
        }
    }

    private double? Eta(int position)
    {
        var bots = _hub.Bots.Count;
        if (bots == 0 || position <= bots)
            return null;
        return _hub.Config.Queues.EstimateDelay(position, bots);
    }

    private void Fail(StoreOrder order, string message)
        => Report(order.OrderId, new StoreOrderEvent { Status = "failed", Attempt = order.Attempt, Message = message });

    /// <summary>Started, not finished, and silent for longer than any real trade (a bundle reports every Pokémon).</summary>
    private bool IsHung(ActiveOrder a)
    {
        var minutes = Math.Max(5, _settings.HungTradeMinutes);
        return !a.Notifier.IsClosed && DateTime.UtcNow - a.Notifier.LastActivity > TimeSpan.FromMinutes(minutes);
    }

    /// <summary>Drops a trade from the queue lists (hung, or taken back by the website) so it isn't traded and doesn't
    /// block the customer's next attempt or order.</summary>
    private void Release(ActiveOrder a)
    {
        try
        {
            // If a trade bot was only stalled (not finished), these tell it to drop the trade instead of trading it
            // (IsCanceled, checked by Z-A) or putting it back in the queue after an error (IsRetry, all games).
            a.Detail.IsCanceled = true;
            a.Detail.IsRetry = true;
            a.Detail.IsProcessing = false;
            Info.Remove(a.Entry);
            foreach (var q in _hub.Queues.AllQueues)
                q.Remove(a.Detail);
            if (a.Detail.TotalBatchTrades > 1)
                SysBot.Pokemon.Helpers.BatchTradeTracker<T>.Instance.ReleaseBatch(a.UserId, a.UniqueTradeId);
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Store: could not remove a trade from the queue: {ex.Message}", "WebTrade");
        }
    }

    /// <summary>
    /// Whether the trade still exists in the bot: in the user list, a routine queue, or being worked on by a trade bot.
    /// A trade being processed can be in neither queue list (e.g. a batch the bot re-queued itself after a
    /// recoverable error), so "processing" also counts as present.
    /// </summary>
    private bool IsPresent(ActiveOrder a)
        => a.Detail.IsProcessing || IsInHubQueue(a.Detail) || Info.CheckPosition(a.UserId, a.UniqueTradeId, a.Routine).InQueue;

    /// <summary>True if this exact trade detail is waiting in any of the hub's routine queues.</summary>
    private bool IsInHubQueue(PokeTradeDetail<T> detail)
    {
        foreach (var q in _hub.Queues.AllQueues)
        {
            if (q.IndexOf(detail) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>Stable queue user ID per store customer, never colliding with Discord IDs.</summary>
    public static ulong UserIdFor(string customerId) => StoreUserIdMask | (Fnv1a64(customerId) & ~StoreUserIdMask);

    private static int GenerateUniqueTradeId()
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int randomValue = Random.Shared.Next(1000);
        return ((int)(timestamp % int.MaxValue) * 1000) + randomValue;
    }

    private static ulong Fnv1a64(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (var c in text)
        {
            hash ^= c;
            hash *= 1099511628211;
        }
        return hash;
    }
}
