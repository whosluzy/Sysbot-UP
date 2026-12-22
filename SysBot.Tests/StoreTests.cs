using FluentAssertions;
using PKHeX.Core;
using SysBot.Pokemon;
using SysBot.Pokemon.Store;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace SysBot.Tests;

public class StoreBuilderTests(ITestOutputHelper output)
{
    static StoreBuilderTests() => AutoLegalityWrapper.EnsureInitialized(new Pokemon.LegalitySettings());

    private const string SixIv = "IVs: 31 HP / 31 Atk / 31 Def / 31 SpA / 31 SpD / 31 Spe";

    [Fact]
    public void MultiLineSetKeepsShinyNatureTeraLevel()
    {
        var pk = StorePokemonBuilder<PK9>.Build($"Garchomp\nShiny: Yes\nLevel: 100\n{SixIv}\nEVs: 252 Atk / 4 SpD / 252 Spe\nJolly Nature\nTera Type: Steel", out var error);
        error.Should().BeEmpty();
        pk.Should().NotBeNull();
        pk!.IsShiny.Should().BeTrue();
        pk.StatAlignment.Should().Be(Nature.Jolly);
        pk.TeraType.Should().Be(MoveType.Steel);
        pk.CurrentLevel.Should().Be(100);
        new LegalityAnalysis(pk).Valid.Should().BeTrue();
    }

    [Theory]
    [InlineData("Pikachu")]
    [InlineData("Garchomp")]
    public void LegendsZaAlphaBuildsARealAlpha(string species)
    {
        // "Alpha: Yes" (what the store sends) makes Auto-Legality pick a real Alpha encounter.
        var pk = StorePokemonBuilder<PA9>.Build($"{species}\nAlpha: Yes", out var error);
        pk.Should().NotBeNull(error);
        (pk is IAlphaReadOnly { IsAlpha: true }).Should().BeTrue();
        new LegalityAnalysis(pk!).Valid.Should().BeTrue();
    }

    [Fact]
    public void WindowsLineEndingsWork()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Dragonite\r\nShiny: Yes\r\nLevel: 100\r\nAdamant Nature", out var error);
        error.Should().BeEmpty();
        pk!.IsShiny.Should().BeTrue();
        pk.StatAlignment.Should().Be(Nature.Adamant);
    }

    [Fact]
    public void UnknownSpeciesIsRejected()
    {
        StorePokemonBuilder<PK9>.Build("Notamon\nShiny: Yes", out var error).Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void EmptySetIsRejected()
    {
        StorePokemonBuilder<PK9>.Build("   ", out var error).Should().BeNull();
        error.Should().Be("empty set");
    }

    [Fact]
    public void GarbageLineIsRejected()
    {
        StorePokemonBuilder<PK9>.Build("Garchomp\nShiny: Yes\nthis is not a showdown line", out var error).Should().BeNull();
        error.Should().StartWith("unreadable line");
    }

    [Fact]
    public void ShinyLockedRequestIsRejectedNotDowngraded()
    {
        // Pecharunt (Mochi Mayhem gift) is shiny-locked in Scarlet/Violet.
        var pk = StorePokemonBuilder<PK9>.Build("Pecharunt\nShiny: Yes\nLevel: 100\nBold Nature", out var error);
        output.WriteLine(error);
        pk.Should().BeNull("a customer who paid for a shiny must never get a non-shiny");
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void NonShinyLegendaryBuilds()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Chien-Pao\nLevel: 100\nJolly Nature", out var error);
        error.Should().BeEmpty();
        pk!.Species.Should().Be((ushort)Species.ChienPao);
    }

    [Fact]
    public void ImpossibleAbilityIsRejectedNotSwapped()
    {
        // Garchomp can never have Levitate.
        var pk = StorePokemonBuilder<PK9>.Build("Garchomp\nAbility: Levitate\nShiny: Yes\nLevel: 100\nJolly Nature", out var error);
        output.WriteLine(error);
        pk.Should().BeNull();
    }

    [Fact]
    public void RequestedAbilityIsHonored()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Garchomp\nAbility: Rough Skin\nShiny: Yes\nLevel: 100\nJolly Nature", out var error);
        error.Should().BeEmpty();
        pk!.Ability.Should().Be((int)Ability.RoughSkin);
    }

    [Fact]
    public void CustomBuildChoicesAreHonored()
    {
        // What the store's "Build your own" page sends: gender, held item, level, ball and moves.
        var pk = StorePokemonBuilder<PK9>.Build("Garchomp (F) @ Choice Scarf\nShiny: Yes\nLevel: 77\nBall: Dusk Ball\nJolly Nature\n- Earthquake\n- Dragon Claw", out var error);
        output.WriteLine(error);
        error.Should().BeEmpty();
        pk!.Gender.Should().Be(1);
        pk.HeldItem.Should().Be((int)GameInfo.Strings.itemlist.ToList().IndexOf("Choice Scarf"));
        pk.CurrentLevel.Should().Be(77);
        pk.Ball.Should().Be((byte)Ball.Dusk);
        pk.HasMove((ushort)Move.Earthquake).Should().BeTrue();
        pk.HasMove((ushort)Move.DragonClaw).Should().BeTrue();
    }

    [Fact]
    public void MoveItCantLearnIsRejected()
    {
        // Garchomp can never know Spore: the customer paid for it, so a moveset without it must not be traded.
        var pk = StorePokemonBuilder<PK9>.Build("Garchomp\nShiny: Yes\nLevel: 100\n- Spore\n- Earthquake", out var error);
        output.WriteLine(error);
        pk.Should().BeNull();
    }

    [Fact]
    public void RequestedBallIsHonoredOrRejected()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Dragonite\nShiny: Yes\nLevel: 100\nBall: Ultra Ball\nAdamant Nature", out var error);
        output.WriteLine($"ultra: {error}");
        if (pk != null)
            pk.Ball.Should().Be((byte)Ball.Ultra);
        else
            error.Should().Contain("ball");
    }

    [Fact]
    public void WrongTeraWouldBeRejected()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Garchomp\nShiny: Yes\nLevel: 100\nTera Type: Fairy\nJolly Nature", out var error);
        // Any Tera type is legal via Tera Shards, so this must build with exactly Fairy.
        error.Should().BeEmpty();
        pk!.TeraType.Should().Be(MoveType.Fairy);
    }

    [Fact]
    public void SpeciesFromOtherGamesIsRejected()
    {
        // Not available in Scarlet/Violet.
        StorePokemonBuilder<PK9>.Build("Zeraora\nLevel: 100", out var error).Should().BeNull();
        output.WriteLine(error);
    }
}

public class StoreNotifierTests
{
    private static (StoreTradeNotifier<PK9> notifier, List<StoreOrderEvent> events) Make(int total)
    {
        var events = new List<StoreOrderEvent>();
        var n = new StoreTradeNotifier<PK9>((_, ev) => events.Add(ev), "order1", total);
        return (n, events);
    }

    [Fact]
    public void BatchProgressReportsDeliveredSoFar()
    {
        var (n, events) = Make(4);
        n.UpdateBatchProgress(1, new PK9(), 1);
        n.UpdateBatchProgress(2, new PK9(), 1);
        n.UpdateBatchProgress(3, new PK9(), 1);
        events.Select(e => e.Delivered).Should().Equal(1, 2);
        events.Should().OnlyContain(e => e.Status == "progress" && e.Total == 4);
    }

    [Fact]
    public void CancelReportsDeliveredBeforeTheMissedOne()
    {
        var (n, events) = Make(4);
        n.UpdateBatchProgress(3, new PK9(), 1); // third Pokémon was being traded
        n.Cancel("Timed out.");
        events.Last().Status.Should().Be("canceled");
        events.Last().Delivered.Should().Be(2);
    }

    [Fact]
    public void OrderClosesOnlyOnce()
    {
        var (n, events) = Make(1);
        var closed = 0;
        n.OnClosed = () => closed++;
        n.Cancel("first");
        n.Cancel("second");
        closed.Should().Be(1);
        events.Count(e => e.Status == "canceled").Should().Be(1);
        n.IsClosed.Should().BeTrue();
    }

    [Fact]
    public void MissingFromQueueStillLetsARealFinishReportDone()
    {
        // The bridge thought the trade vanished, but the bot was actually still trading (review finding #1).
        var (n, events) = Make(4);
        var closed = 0;
        n.OnClosed = () => closed++;
        n.MarkMissing("Your trade was removed from the queue.");
        n.MarkMissing("again"); // reported once
        n.TradeFinished(null!, null!, new PK9());
        events.Select(e => e.Status).Should().Equal("canceled", "done");
        events.Last().Delivered.Should().Be(4);
        n.IsClosed.Should().BeTrue();
    }

    [Fact]
    public void EveryEventCarriesTheCurrentAttempt()
    {
        var (n, events) = Make(2);
        n.Attempt = "a1";
        n.UpdateBatchProgress(2, new PK9(), 1);
        n.Attempt = "a2"; // store handed the same order out again
        n.Cancel("missed");
        events.Select(e => e.Attempt).Should().Equal("a1", "a2");
    }

    [Theory]
    [InlineData(PokeTradeResult.NoTrainerFound)]
    [InlineData(PokeTradeResult.TrainerTooSlow)]
    [InlineData(PokeTradeResult.ExceptionConnection)]
    [InlineData(PokeTradeResult.TradeEvolveNotAllowed)]
    public void EveryResultHasCustomerText(PokeTradeResult r)
        => StoreTradeNotifier<PK9>.Describe(r).Should().NotBeNullOrWhiteSpace();

    [Fact]
    public void ClosedOrderIgnoresLateBotCallbacks()
    {
        // A trade bot can re-run a finished trade after an error (audit finding). The customer's page must stay "done".
        var (n, events) = Make(2);
        n.TradeFinished(null!, null!, new PK9());
        var routine = (PokeRoutineExecutor<PK9>)null!;
        n.UpdateBatchProgress(2, new PK9(), 1);
        n.SendNotification(routine, null!, "late");
        n.Cancel("late");
        events.Select(e => e.Status).Should().Equal("done");
    }

    [Fact]
    public void BundleRestartNeverLowersDelivered()
    {
        // The trade bot restarted the bundle from its first Pokémon after 2 were delivered.
        var (n, events) = Make(4);
        n.UpdateBatchProgress(3, new PK9(), 1);
        n.UpdateBatchProgress(1, new PK9(), 1);
        n.UpdateBatchProgress(2, new PK9(), 1);
        n.Cancel("Timed out.");
        events.Select(e => e.Delivered).Should().Equal(2, 2);
        events.Last().Status.Should().Be("canceled");
    }

    [Fact]
    public void FinishedIsRememberedEvenIfTheOrderWasAbandoned()
    {
        var (n, events) = Make(1);
        n.Abandon(); // the website took it back...
        n.TradeFinished(null!, null!, new PK9()); // ...but the trade bot delivered it anyway
        n.Finished.Should().BeTrue("a delivered order must never be traded again");
        events.Should().BeEmpty("an abandoned order reports nothing");
    }

    [Fact]
    public void ReclaimedOrderCanBeReportedMissedAgain()
    {
        var (n, events) = Make(1);
        n.MarkMissing("gone");
        n.ResetMissed(); // the store handed it out again and the bot adopted it
        n.MarkMissing("gone again");
        events.Count(e => e.Status == "canceled").Should().Be(2);
    }

    [Fact]
    public void RequeueIsSavedLikeOtherFinalUpdates()
    {
        new StoreOrderEvent { Status = "requeue" }.IsFinal.Should().BeTrue();
        new StoreOrderEvent { Status = "position" }.IsFinal.Should().BeFalse();
    }

    [Fact]
    public void ActivityIsTrackedForTheHungTradeWatchdog()
    {
        var (n, _) = Make(1);
        var before = n.LastActivity;
        System.Threading.Thread.Sleep(15);
        n.UpdateBatchProgress(1, new PK9(), 1);
        n.LastActivity.Should().BeAfter(before);
    }
}

public class StoreEventSenderTests
{
    [Fact]
    public async Task KeepsOrderAndRetriesFailures()
    {
        var delivered = new ConcurrentQueue<string>();
        var failuresLeft = 2;
        var sender = new StoreEventSender((_, ev) =>
        {
            if (ev.Status == "b" && failuresLeft-- > 0)
                return Task.FromResult(false); // website briefly down
            delivered.Enqueue(ev.Status);
            return Task.FromResult(true);
        });
        foreach (var s in new[] { "a", "b", "c" })
            sender.Enqueue("o", new StoreOrderEvent { Status = s });
        await sender.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
        delivered.Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task ExceptionsAreRetriedNotFatal()
    {
        var calls = 0;
        var sender = new StoreEventSender((_, _) =>
        {
            if (++calls == 1)
                throw new InvalidOperationException("network");
            return Task.FromResult(true);
        });
        sender.Enqueue("o", new StoreOrderEvent { Status = "x" });
        await sender.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
        calls.Should().Be(2);
    }
}

public class StoreEventSenderPersistenceTests
{
    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"store-events-{Guid.NewGuid():N}.json");

    [Fact]
    public async Task FinalEventsAreRetriedUntilAcceptedNeverDropped()
    {
        var calls = 0;
        var sender = new StoreEventSender((_, _) => Task.FromResult(++calls >= 9), maxBackoff: TimeSpan.FromMilliseconds(5));
        sender.Enqueue("o", new StoreOrderEvent { Status = "done" });
        await sender.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
        calls.Should().Be(9, "a 'done' is retried past the normal give-up limit");
    }

    [Fact]
    public async Task AStuckFinalEventDoesNotBlockOtherOrders()
    {
        var delivered = new ConcurrentQueue<string>();
        var storeAcceptsA = false;
        var sender = new StoreEventSender((id, ev) =>
        {
            if (id == "A" && !Volatile.Read(ref storeAcceptsA))
                return Task.FromResult(false); // order A's "done" keeps failing
            delivered.Enqueue($"{id}:{ev.Status}");
            return Task.FromResult(true);
        }, maxBackoff: TimeSpan.FromMilliseconds(50));
        sender.Enqueue("A", new StoreOrderEvent { Status = "done" });
        sender.Enqueue("B", new StoreOrderEvent { Status = "queued" });
        sender.Enqueue("B", new StoreOrderEvent { Status = "trading" });

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (delivered.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        delivered.Should().Equal("B:queued", "B:trading");

        Volatile.Write(ref storeAcceptsA, true); // store recovers
        await sender.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
        delivered.Should().Contain("A:done");
    }

    [Fact]
    public async Task NonFinalEventsGiveUpEventually()
    {
        var calls = 0;
        var sender = new StoreEventSender((_, _) => { calls++; return Task.FromResult(false); }, maxBackoff: TimeSpan.FromMilliseconds(5));
        sender.Enqueue("o", new StoreOrderEvent { Status = "position" });
        await sender.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
        calls.Should().Be(6);
    }

    [Fact]
    public async Task UnsentFinalEventsSurviveARestart()
    {
        var path = TempFile();
        try
        {
            // Run 1: store is down, bot "crashes" with a done event unsent.
            var first = new StoreEventSender((_, _) => Task.FromResult(false), path, TimeSpan.FromMilliseconds(5));
            first.Enqueue("order9", new StoreOrderEvent { Status = "done", Attempt = "t1", Delivered = 1, Total = 1 });
            File.Exists(path).Should().BeTrue();

            // Run 2: store is back. The saved event is re-sent first and the file is cleaned up.
            var got = new ConcurrentQueue<(string, StoreOrderEvent)>();
            var second = new StoreEventSender((id, ev) => { got.Enqueue((id, ev)); return Task.FromResult(true); }, path);
            second.Recovered.Should().Be(1);
            await second.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
            got.Should().ContainSingle();
            got.First().Item1.Should().Be("order9");
            got.First().Item2.Status.Should().Be("done");
            got.First().Item2.Attempt.Should().Be("t1");
            File.Exists(path).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}

public class StoreBridgeTests
{
    [Fact]
    public void OneBridgePerProcessAndAGameSwitchStopsTheOldOne()
    {
        var hubA = new object();
        var hubB = new object();
        var a = StoreBridgeRegistry.Register(hubA);
        a.Should().NotBeNull();
        StoreBridgeRegistry.Register(hubA).Should().BeNull("pressing Start again must not start a second bridge");
        var b = StoreBridgeRegistry.Register(hubB);
        b.Should().NotBeNull();
        a!.Value.IsCancellationRequested.Should().BeTrue("the bridge for the replaced hub must stop");
        b!.Value.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void StoreUserIdsNeverCollideWithDiscordIds()
    {
        var id = StoreBridge<PK9>.UserIdFor("cmabc123");
        (id & StoreBridge<PK9>.StoreUserIdMask).Should().Be(StoreBridge<PK9>.StoreUserIdMask);
        id.Should().BeGreaterThan(long.MaxValue); // Discord snowflakes fit in a signed 64-bit int
        StoreBridge<PK9>.UserIdFor("cmabc123").Should().Be(id, "same customer = same queue id");
        StoreBridge<PK9>.UserIdFor("cmabc124").Should().NotBe(id);
    }
}

/// <summary>
/// Contract test: the bot's real StoreApiClient against a running store (dev server).
/// Set STORE_TEST_URL (e.g. http://localhost:3000) and STORE_TEST_KEY (the site's BOT_API_KEY). Skips otherwise.
/// Needs at least one PAID order to exercise claim/events (the site's npm run test:contract creates one).
/// </summary>
public class StoreApiContractTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealClientTalksToRealStore()
    {
        var url = Environment.GetEnvironmentVariable("STORE_TEST_URL");
        var key = Environment.GetEnvironmentVariable("STORE_TEST_KEY");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
            return;

        var settings = new StoreSettings { StoreUrl = url, ApiKey = key, InstanceName = "contract-test" };
        var api = new StoreApiClient(settings);

        // hello
        var requeued = await api.HelloAsync("PK9", default);
        output.WriteLine($"hello requeued {requeued}");

        // catalog round-trip
        var catalog = await api.GetCatalogAsync("PK9", default);
        catalog.Should().NotBeEmpty();
        catalog.Should().OnlyContain(c => !string.IsNullOrEmpty(c.Slug) && c.Sets.Count > 0);
        await api.PostValidationAsync([new StoreValidationResult { Slug = catalog[0].Slug, Ok = true }], default);

        // custom-build check: the store hands out paid "Build your own" orders, the bot test-builds them and reports
        var toVerify = await api.GetOrdersToVerifyAsync("PK9", default);
        toVerify.Should().NotBeEmpty("the contract test creates one paid custom order");
        toVerify.Should().OnlyContain(c => !string.IsNullOrEmpty(c.Slug) && c.Sets.Count > 0);
        var verified = toVerify.Select(StoreBridge<PK9>.Validate).ToList();
        foreach (var v in verified)
            output.WriteLine($"verify {v.Slug}: {v.Ok} {v.Reason}");
        await api.PostVerifyAsync(verified, default);
        (await api.GetOrdersToVerifyAsync("PK9", default)).Select(c => c.Slug).Should().NotIntersectWith(verified.Select(v => v.Slug));

        // a bot whose routines can't take bundles must not be handed the (2-Pokémon) test order
        (await api.ClaimNextAsync("PK9", canSingle: true, canBatch: false, default)).Should().BeNull();

        // claim + every event type the notifier sends, with the attempt id
        var order = await api.ClaimNextAsync("PK9", canSingle: true, canBatch: true, default);
        order.Should().NotBeNull("the contract test needs one ready order waiting");
        order!.OrderId.Should().NotBeNullOrEmpty();
        order.Attempt.Should().NotBeNullOrEmpty();
        order.Sets.Should().NotBeEmpty();
        order.TradeCode.Should().BeInRange(0, 99_999_999);
        output.WriteLine($"claimed {order.OrderId} attempt {order.Attempt} code {order.TradeCode} for {order.CustomerName}");

        // an update from an attempt the store no longer recognises comes back "revoked"
        var revoked = new List<(string Order, string? Attempt)>();
        void OnRevoked(string o, string? a) => revoked.Add((o, a));
        StoreApiClient.Revoked += OnRevoked;
        try
        {
            (await api.SendEventAsync(order.OrderId, new StoreOrderEvent { Status = "position", Attempt = "not-the-current-attempt", Position = 3 })).Should().BeTrue();
        }
        finally
        {
            StoreApiClient.Revoked -= OnRevoked;
        }
        revoked.Should().ContainSingle().Which.Should().Be((order.OrderId, "not-the-current-attempt"));

        var events = new List<StoreOrderEvent>();
        var notifier = new StoreTradeNotifier<PK9>((_, ev) => events.Add(ev), order.OrderId, order.Sets.Count, order.Attempt);
        notifier.UpdateBatchProgress(1, new PK9(), 1);
        notifier.TradeFinished(null!, null!, new PK9());
        foreach (var ev in new[] { new StoreOrderEvent { Status = "queued", Attempt = order.Attempt, Message = "contract", Total = order.Sets.Count } }.Concat(events))
            (await api.SendEventAsync(order.OrderId, ev)).Should().BeTrue($"event {ev.Status} must be accepted");

        // protocol 2: the bot reports its load; the store answers { order, release, paused } (nothing left to claim here)
        var reply = await api.ClaimAsync("PK9", true, true, new StoreLoad { Slots = 1, Busy = 0, Ahead = 0, PollSeconds = 5 }, default);
        reply.Should().NotBeNull();
        reply.Order.Should().BeNull("the only ready order was claimed above");
        reply.Release.Should().NotBeNull();
        reply.Paused.Should().BeFalse();

        // wrong key is rejected loudly
        var bad = new StoreApiClient(new StoreSettings { StoreUrl = url, ApiKey = "wrong-key-wrong-key-wrong-key" });
        var act = () => bad.ClaimNextAsync("PK9", true, true, default);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*401*");
    }
}

/// <summary>
/// Checks every product in the website's catalog builds legally.
/// Set STORE_CATALOG_JSON to the output of GET /api/bot/catalog (the site's npm run catalog:export writes it).
/// Without the variable this test does nothing.
/// </summary>
public class StoreCatalogFileTests(ITestOutputHelper output)
{
    static StoreCatalogFileTests() => AutoLegalityWrapper.EnsureInitialized(new Pokemon.LegalitySettings());

    [Fact]
    public void EveryCatalogProductBuilds()
    {
        var path = Environment.GetEnvironmentVariable("STORE_CATALOG_JSON");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        var items = JsonSerializer.Deserialize<List<StoreCatalogItem>>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        // Which game the catalog file is for (the store's pkType); default Scarlet/Violet.
        var pkType = Environment.GetEnvironmentVariable("STORE_CATALOG_PKTYPE") ?? "PK9";
        var failures = new List<string>();
        var report = new List<object>();
        foreach (var item in items)
        {
            var r = pkType switch
            {
                "PA9" => StoreBridge<PA9>.Validate(item),
                "PK8" => StoreBridge<PK8>.Validate(item),
                "PB8" => StoreBridge<PB8>.Validate(item),
                _ => StoreBridge<PK9>.Validate(item),
            };
            report.Add(new { r.Slug, r.Ok, r.Reason });
            output.WriteLine($"{(r.Ok ? "OK  " : "FAIL")} {item.Slug} {r.Reason}");
            if (!r.Ok)
                failures.Add($"{item.Slug}: {r.Reason}");
        }
        var outPath = Environment.GetEnvironmentVariable("STORE_CATALOG_REPORT");
        if (!string.IsNullOrWhiteSpace(outPath))
            File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        failures.Should().BeEmpty();
    }
}

public class BatchRetryTests
{
    private static PokeTradeDetail<PK9> Batch(int count)
    {
        var mons = Enumerable.Range(0, count).Select(i => new PK9 { Species = (ushort)(i + 1) }).ToList();
        var detail = new PokeTradeDetail<PK9>(mons[0], new PokeTradeTrainerInfo("Tester", 1), new StoreTradeNotifier<PK9>((_, _) => { }, "o", count), PokeTradeType.Batch, 12345678, totalBatchTrades: count)
        {
            BatchTrades = mons,
        };
        return detail;
    }

    [Fact]
    public void RetryOnlySendsWhatIsStillOwed()
    {
        var d = Batch(4);
        d.BatchDelivered = 2; // two handed over before the trade broke
        d.TrimDeliveredForRetry().Should().Be(2);
        d.BatchTrades!.Select(p => (int)p.Species).Should().Equal(3, 4);
        d.TradeData.Species.Should().Be(3);
        d.BatchDelivered.Should().Be(0);
        d.BatchOffset.Should().Be(2, "progress numbering continues at 3/4 on the retry");

        // A second failure after one more delivery trims again and keeps counting.
        d.BatchDelivered = 1;
        d.TrimDeliveredForRetry().Should().Be(1);
        d.BatchOffset.Should().Be(3);
        d.BatchTrades!.Single().Species.Should().Be(4);
    }

    [Fact]
    public void NothingDeliveredKeepsTheWholeBatch()
    {
        var d = Batch(3);
        d.TrimDeliveredForRetry().Should().Be(3);
        d.BatchTrades!.Count.Should().Be(3);
        d.BatchOffset.Should().Be(0, "nothing was trimmed");
    }

    [Fact]
    public void EverythingDeliveredMeansNoRetry()
    {
        var d = Batch(2);
        d.BatchDelivered = 2;
        d.AllBatchDelivered.Should().BeTrue("a failure after the last hand-over is reported as finished");
        d.TrimDeliveredForRetry().Should().Be(0);
        d.BatchTrades!.Count.Should().Be(2, "left untouched");
        d.AllBatchDelivered.Should().BeTrue();
    }
}

/// <summary>Several bots for one game: the claim reply shapes and the load the bridge reports.</summary>
public class StoreDispatchTests
{
    [Fact]
    public void OldStoresAnswerWithABareOrder()
    {
        var r = StoreApiClient.ParseClaimReply("{\"orderId\":\"o1\",\"attempt\":\"a1\",\"customerId\":\"c\",\"customerName\":\"Ash\",\"tradeCode\":12345678,\"sets\":[\"Pikachu\"]}");
        r.Order.Should().NotBeNull();
        r.Order!.OrderId.Should().Be("o1");
        r.Order.Sets.Should().ContainSingle();
        r.Release.Should().BeEmpty();
    }

    [Fact]
    public void NewStoresAnswerWithOrderReleaseAndPaused()
    {
        var r = StoreApiClient.ParseClaimReply("{\"order\":null,\"release\":[{\"orderId\":\"o2\",\"attempt\":\"a2\"}],\"paused\":true}");
        r.Order.Should().BeNull();
        r.Paused.Should().BeTrue();
        r.Release.Should().ContainSingle().Which.OrderId.Should().Be("o2");
        r.Release[0].Attempt.Should().Be("a2");

        var withOrder = StoreApiClient.ParseClaimReply("{\"order\":{\"orderId\":\"o3\",\"attempt\":\"a3\",\"sets\":[\"Eevee\"]},\"release\":[],\"paused\":false}");
        withOrder.Order!.OrderId.Should().Be("o3");
    }

    [Fact]
    public void TestOrdersAreMarkedAndRealCustomersAreNot()
    {
        // The store marks its test robots' orders: their misses must not count toward the Switch restart.
        var test = StoreApiClient.ParseClaimReply("{\"order\":{\"orderId\":\"o4\",\"attempt\":\"a4\",\"sets\":[\"Eevee\"],\"test\":true},\"release\":[],\"paused\":false}");
        test.Order!.Test.Should().BeTrue();
        var real = StoreApiClient.ParseClaimReply("{\"order\":{\"orderId\":\"o5\",\"attempt\":\"a5\",\"sets\":[\"Eevee\"],\"test\":false},\"release\":[],\"paused\":false}");
        real.Order!.Test.Should().BeFalse();
        // Stores from before the flag don't send it: a real customer.
        StoreApiClient.ParseClaimReply("{\"orderId\":\"o6\",\"attempt\":\"a6\",\"sets\":[\"Eevee\"]}").Order!.Test.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    public void EmptyRepliesMeanNothingToDo(string body)
    {
        var r = StoreApiClient.ParseClaimReply(body);
        r.Order.Should().BeNull();
        r.Release.Should().BeEmpty();
    }

    [Theory]
    // regular users waiting, skip %, minimum first -> regular users a paying customer still waits behind
    [InlineData(0, 50, 3, 0)]
    [InlineData(2, 50, 3, 1)]   // fewer than the minimum: plain percentage
    [InlineData(10, 50, 3, 5)]  // half skipped
    [InlineData(10, 90, 3, 3)]  // the minimum still goes first
    [InlineData(10, 100, 0, 0)] // skip everyone
    [InlineData(10, 0, 3, 10)]  // skip nobody
    public void PayingCustomersSkipPartOfTheFreeLine(int regular, int skip, int minimum, int expected)
        => StoreBridge<PK9>.RegularUsersAhead(regular, skip, minimum).Should().Be(expected);

    [Fact]
    public void DefaultNameTellsTwoProgramsOnOnePcApart()
    {
        var name = StoreApiClient.DefaultInstanceName();
        name.Should().StartWith(Environment.MachineName);
        name.Length.Should().BeLessThanOrEqualTo(64);
        new StoreApiClient(new StoreSettings { InstanceName = "  Shelf Switch 2 " }).Instance.Should().Be("Shelf Switch 2");
    }

    [Fact]
    public void ReleasedIsAFinalEventThatSurvivesRestarts()
        => new StoreOrderEvent { Status = "released" }.IsFinal.Should().BeTrue();
}

/// <summary>The automatic reboot of a Switch that keeps missing website customers (website orders only).</summary>
public class StoreSwitchRebootTests
{
    private static readonly SwitchRebootTimings Fast = new(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(80));

    /// <summary>A Switch's panel: Idle takes effect after a few checks, and so does Stop (like the real program).</summary>
    private sealed class FakePanel : ISwitchPanel
    {
        public readonly List<string> Calls = [];
        public int ChecksUntilIdle = 3;
        public int ChecksUntilStopped = 3;
        public int StoppedBySomeoneAtCheck = int.MaxValue;
        public DateTime StoppedAt;
        public DateTime RebootedAt;
        private bool _running = true;
        private bool _stopping;
        private int _idleChecks;
        private int _stopChecks;

        public string Name => "SCVI-1";
        public bool IsRunning { get { Tick(); return _running; } }
        public bool IsStopping { get { Tick(); return _stopping; } }

        public bool IsIdle
        {
            get
            {
                if (++_idleChecks >= StoppedBySomeoneAtCheck)
                    _running = false; // the owner pressed Stop meanwhile
                return _idleChecks >= ChecksUntilIdle;
            }
        }

        private void Tick()
        {
            if (_stopping && ++_stopChecks >= ChecksUntilStopped)
                _stopping = _running = false;
        }

        public bool Idle() { Calls.Add("Idle"); return _running; }
        public void Stop() { Calls.Add("Stop"); StoppedAt = DateTime.UtcNow; _stopping = true; }
        public void Reboot() { Calls.Add("Reboot"); RebootedAt = DateTime.UtcNow; _running = true; }
        public void TradeAgain() => Calls.Add("TradeAgain");
        public void HoldRecovery(bool hold) => Calls.Add(hold ? "Hold" : "Release");
        public bool IsPaused => true;
        public void RestartIfCrashed() { }
    }

    [Fact]
    public void FiveByDefault() => new StoreSettings().RebootAfterSameCustomerMisses.Should().Be(5);

    [Fact]
    public void SameCustomerOnOneSwitchRebootsAtTheLimit()
    {
        var r = new StoreSwitchReboot();
        object a = new(), b = new();
        for (var i = 1; i < 5; i++)
        {
            r.CountNoShow(a, "ash", 5, out var due).Should().Be(i);
            due.Should().BeFalse();
        }
        r.CountNoShow(b, "ash", 5, out var bDue).Should().Be(1); // another Switch keeps its own count
        bDue.Should().BeFalse();
        r.CountNoShow(a, "misty", 5, out var otherDue).Should().Be(1); // another customer has their own count
        otherDue.Should().BeFalse();
        r.CountNoShow(a, "ash", 5, out var aDue).Should().Be(5);
        aDue.Should().BeTrue();
    }

    [Fact]
    public void DifferentCustomersNeverAddUp()
    {
        var r = new StoreSwitchReboot();
        object a = new();
        for (var i = 0; i < 20; i++)
        {
            r.CountNoShow(a, $"customer{i}", 5, out var due).Should().Be(1);
            due.Should().BeFalse();
        }
    }

    [Fact]
    public void NothingCountsWhileItRebootsThenItStartsOver()
    {
        var r = new StoreSwitchReboot();
        object a = new();
        for (var i = 0; i < 4; i++)
            r.CountNoShow(a, "ash", 5, out _);
        r.CountNoShow(a, "ash", 5, out var due).Should().Be(5);
        due.Should().BeTrue();
        r.CountNoShow(a, "ash", 5, out due).Should().Be(0); // rebooting: a second reboot never starts
        due.Should().BeFalse();
        r.Done(a);
        r.CountNoShow(a, "ash", 5, out due).Should().Be(1);
        due.Should().BeFalse();
    }

    [Fact]
    public void AnySuccessfulTradeStartsTheSwitchsCountsOver()
    {
        // Owner: it only reboots after 5 misses of the same customer with no successful trade in between.
        var r = new StoreSwitchReboot();
        object a = new(), b = new();
        for (var i = 1; i < 5; i++)
            r.CountNoShow(a, "ash", 5, out _).Should().Be(i);
        r.CountNoShow(a, "misty", 5, out _).Should().Be(1);
        r.CountNoShow(b, "ash", 5, out _).Should().Be(1);
        r.Traded(a); // e.g. a Discord trade on that Switch
        r.CountNoShow(a, "ash", 5, out var due).Should().Be(1);
        due.Should().BeFalse();
        r.CountNoShow(a, "misty", 5, out _).Should().Be(1);
        r.CountNoShow(b, "ash", 5, out _).Should().Be(2); // another Switch keeps its own count
    }

    [Fact]
    public void MissesOlderThan12HoursDontCount()
    {
        var r = new StoreSwitchReboot();
        object a = new();
        var start = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 4; i++)
            r.CountNoShow(a, "ash", 5, out _, start.AddMinutes(i));
        r.CountNoShow(a, "ash", 5, out var due, start.AddHours(13)).Should().Be(1);
        due.Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ZeroMeansNever(int limit)
    {
        var r = new StoreSwitchReboot();
        object a = new();
        for (var i = 0; i < 50; i++)
        {
            r.CountNoShow(a, "ash", limit, out var due);
            due.Should().BeFalse();
        }
    }

    [Fact]
    public async Task WaitsForTheTradeToEndThenStopsPausesAndReboots()
    {
        var sw = new FakePanel();
        var logs = new List<string>();
        (await StoreSwitchReboot.RebootAsync(sw, logs.Add, Fast)).Should().BeTrue();
        sw.Calls.Should().Equal("Hold", "Stop", "TradeAgain", "Reboot", "Release");
        // The REBOOT button's pause between stopping and rebooting (a little slack for the clock).
        (sw.RebootedAt - sw.StoppedAt).Should().BeGreaterThanOrEqualTo(Fast.PauseAfterStop - TimeSpan.FromMilliseconds(20));
        logs.Should().ContainSingle().Which.Should().Contain("Rebooting SCVI-1");
    }

    [Fact]
    public async Task IfSomeoneStopsTheBotFirstItIsLeftToThem()
    {
        var sw = new FakePanel { ChecksUntilIdle = int.MaxValue, StoppedBySomeoneAtCheck = 2 };
        var logs = new List<string>();
        (await StoreSwitchReboot.RebootAsync(sw, logs.Add, Fast)).Should().BeFalse();
        sw.Calls.Should().Equal("TradeAgain"); // not left set to Idle; never stopped or rebooted by the bridge
        logs.Should().ContainSingle().Which.Should().Contain("Reboot skipped");
    }

    [Fact]
    public async Task ABotThatStaysBusyIsRebootedAfterTheWait()
    {
        var sw = new FakePanel { ChecksUntilIdle = int.MaxValue };
        var logs = new List<string>();
        (await StoreSwitchReboot.RebootAsync(sw, logs.Add, Fast)).Should().BeTrue();
        sw.Calls.Should().Equal("Hold", "Stop", "TradeAgain", "Reboot", "Release");
        logs[0].Should().Contain("still busy");
    }

    [Fact]
    public async Task ABotThatWontStopIsNotRebooted()
    {
        var sw = new FakePanel { ChecksUntilStopped = int.MaxValue };
        var logs = new List<string>();
        (await StoreSwitchReboot.RebootAsync(sw, logs.Add, Fast)).Should().BeFalse();
        sw.Calls.Should().Equal("Hold", "Stop", "TradeAgain", "Release");
        logs.Should().ContainSingle().Which.Should().Contain("didn't stop in time");
    }

    [Fact]
    public void ANoShowIsReportedOnceAndAfterTheCustomerWasTold()
    {
        var events = new List<StoreOrderEvent>();
        var n = new StoreTradeNotifier<PK9>((_, ev) => events.Add(ev), "o1", 1);
        var seen = new List<string>();
        n.OnNoShow = _ => seen.Add(events.LastOrDefault()?.Status ?? "nothing yet");
        n.TradeCanceled(null!, null!, PokeTradeResult.NoTrainerFound);
        n.TradeCanceled(null!, null!, PokeTradeResult.NoTrainerFound); // some trade bots report it twice
        seen.Should().Equal("canceled");
        // The website recognises a no-show by this exact text (NO_SHOW_TEXT in the store's dispatch.ts).
        events.Should().ContainSingle().Which.Message.Should().Be("We couldn't find you in Link Trade in time.");
    }

    [Theory]
    [InlineData(PokeTradeResult.TrainerTooSlow)]
    [InlineData(PokeTradeResult.TrainerLeft)]
    [InlineData(PokeTradeResult.TrainerOfferCanceledQuick)]
    [InlineData(PokeTradeResult.UserCanceled)]
    [InlineData(PokeTradeResult.ExceptionInternal)]
    public void OtherEndingsAreNotNoShows(PokeTradeResult result)
    {
        var n = new StoreTradeNotifier<PK9>((_, _) => { }, "o1", 1);
        var noShows = 0;
        n.OnNoShow = _ => noShows++;
        n.TradeCanceled(null!, null!, result);
        noShows.Should().Be(0);
    }

    [Fact]
    public void AnOrderTheStoreTookBackIsNotANoShow()
    {
        var n = new StoreTradeNotifier<PK9>((_, _) => { }, "o1", 1);
        var noShows = 0;
        n.OnNoShow = _ => noShows++;
        n.Abandon();
        n.TradeCanceled(null!, null!, PokeTradeResult.NoTrainerFound);
        noShows.Should().Be(0);
    }

    [Fact]
    public void ADeliveryIsReportedEvenIfTheStoreTookTheOrderBack()
    {
        var delivered = new List<string>();
        var n = new StoreTradeNotifier<PK9>((_, _) => { }, "o1", 1) { OnDelivered = _ => delivered.Add("o1") };
        n.TradeFinished(null!, null!, new PK9());
        var m = new StoreTradeNotifier<PK9>((_, _) => { }, "o2", 1) { OnDelivered = _ => delivered.Add("o2") };
        m.Abandon();
        m.TradeFinished(null!, null!, new PK9()); // traded all the same: the Switch works
        delivered.Should().Equal("o1", "o2");
    }

    [Fact]
    public void ANoShowIsNotADelivery()
    {
        var n = new StoreTradeNotifier<PK9>((_, _) => { }, "o1", 1);
        var delivered = 0;
        n.OnDelivered = _ => delivered++;
        n.TradeCanceled(null!, null!, PokeTradeResult.NoTrainerFound);
        delivered.Should().Be(0);
    }
}
