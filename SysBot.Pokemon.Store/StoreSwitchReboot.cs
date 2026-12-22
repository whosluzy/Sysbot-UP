using SysBot.Base;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// One Switch's own buttons in the program: what its panel does for Idle, Stop and Reboot. The automatic reboot only
/// presses these, so it does exactly what the owner does by hand (and can be tested without a Switch).
/// </summary>
public interface ISwitchPanel
{
    string Name { get; }
    bool IsRunning { get; }
    bool IsStopping { get; }

    /// <summary>The trade bot has finished its last trade and sits in its Idle routine.</summary>
    bool IsIdle { get; }

    /// <summary>The Idle pressed for the reboot still holds (nobody pressed Resume since).</summary>
    bool IsPaused { get; }

    /// <summary>The panel's Idle: the bot finishes the trade it is on, then takes no new one. False if it isn't running
    /// or is already idle (then the owner is handling it).</summary>
    bool Idle();

    /// <summary>The panel's Stop.</summary>
    void Stop();

    /// <summary>The panel's Reboot: the game closes and reopens, then the bot runs again.</summary>
    void Reboot();

    /// <summary>Undoes Idle: the next time the bot's loop starts, it trades again as before.</summary>
    void TradeAgain();

    /// <summary>Tells the program's crash recovery (when it watches this bot) that the bot is stopped on purpose.</summary>
    void HoldRecovery(bool hold);

    /// <summary>Starts the bot again if it crashed (its last run ended with an error and nobody asked it to stop).
    /// Does nothing on a running or stopping bot, or on one that was stopped on purpose.</summary>
    void RestartIfCrashed();
}

/// <summary>Waits used by <see cref="StoreSwitchReboot.RebootAsync"/>.</summary>
public sealed record SwitchRebootTimings(TimeSpan Poll, TimeSpan IdleWait, TimeSpan StopWait, TimeSpan PauseAfterStop)
{
    /// <summary>The pause after stopping is the one the program's REBOOT button makes (3.5 s) before it reboots.</summary>
    public static readonly SwitchRebootTimings Default = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3.5));
}

/// <summary>
/// Reboots a Switch whose trade bot couldn't find the same website customer several times in Link Trade. A Switch stuck
/// in offline mode keeps "searching" and never meets anyone; a reboot (the same as its Reboot button) brings it back.
/// Counted per Switch and per customer, within <see cref="Window"/> (the website uses the same window to send that
/// customer to another bot). Any successful trade on that Switch (Discord or website) clears all of its counts. Only
/// real website customers' misses count (no Discord, admin or test orders), and only that one Switch reboots.
/// A second count per Switch, misses in a row for any customers, catches a Switch that is offline while every
/// customer is missed only once.
/// </summary>
public sealed class StoreSwitchReboot
{
    /// <summary>Misses older than this no longer count (the website's MISS_WINDOW_HOURS).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(12);

    private readonly Dictionary<object, Dictionary<string, List<DateTime>>> _misses = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, List<DateTime>> _inARow = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _rebooting = new(ReferenceEqualityComparer.Instance);
    private readonly object _sync = new();

    /// <summary>
    /// Counts one more time this Switch couldn't find this customer and returns that customer's count on this Switch.
    /// <paramref name="rebootNow"/> is true when the count reached <paramref name="limit"/>: the Switch's counts start
    /// over (the game is fresh after the reboot) and it counts as rebooting until <see cref="Done"/>. Nothing counts
    /// while it reboots, and a limit of 0 or less never reboots.
    /// </summary>
    public int CountNoShow(object bot, string customer, int limit, out bool rebootNow, DateTime? now = null)
        => CountNoShow(bot, customer, limit, 0, out rebootNow, out _, now);

    /// <summary>
    /// The same, and also counts this Switch's misses in a row for any customers (within <see cref="Window"/>, cleared
    /// by <see cref="Traded"/>). <paramref name="rebootNow"/> is also true when that count reached
    /// <paramref name="inARowLimit"/> (0 or less = off); <paramref name="inARow"/> then says it was this count.
    /// </summary>
    public int CountNoShow(object bot, string customer, int limit, int inARowLimit, out bool rebootNow, out bool inARow, DateTime? now = null)
    {
        var at = now ?? DateTime.UtcNow;
        lock (_sync)
        {
            rebootNow = false;
            inARow = false;
            if (_rebooting.Contains(bot))
                return 0;
            if (!_inARow.TryGetValue(bot, out var row))
                _inARow[bot] = row = [];
            row.RemoveAll(t => at - t >= Window);
            row.Add(at);
            if (!_misses.TryGetValue(bot, out var byCustomer))
                _misses[bot] = byCustomer = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
            if (!byCustomer.TryGetValue(customer, out var times))
                byCustomer[customer] = times = [];
            times.RemoveAll(t => at - t >= Window);
            times.Add(at);
            var count = times.Count;
            var sameCustomer = limit > 0 && count >= limit;
            if (sameCustomer || (inARowLimit > 0 && row.Count >= inARowLimit))
            {
                _misses.Remove(bot);
                _inARow.Remove(bot);
                _rebooting.Add(bot);
                rebootNow = true;
                inARow = !sameCustomer;
            }
            return count;
        }
    }

    /// <summary>The Switch's reboot is over (or was skipped): it counts again from zero.</summary>
    public void Done(object bot)
    {
        lock (_sync)
            _rebooting.Remove(bot);
    }

    /// <summary>
    /// The Switch made a successful trade (any customer, Discord or website), so it works: every count on it starts
    /// over. It only reboots after missing the same customer the limit times with no successful trade in between.
    /// </summary>
    public void Traded(object bot)
    {
        lock (_sync)
        {
            _misses.Remove(bot);
            _inARow.Remove(bot);
        }
    }

    /// <summary>
    /// The reboot itself, once <see cref="ISwitchPanel.Idle"/> was pressed: wait for the trade bot to finish the trade it
    /// is on (it is still getting back to the Poké Portal after the no-show), stop it, pause like the REBOOT button,
    /// then press its Reboot. If someone stops the bot meanwhile, the reboot is left to them. True if it rebooted.
    /// </summary>
    public static async Task<bool> RebootAsync(ISwitchPanel sw, Action<string> log, SwitchRebootTimings? timings = null)
    {
        var t = timings ?? SwitchRebootTimings.Default;
        var idleBy = DateTime.UtcNow + t.IdleWait;
        while (!sw.IsIdle)
        {
            if (!sw.IsRunning || sw.IsStopping)
                return Skip(sw, log, "was stopped before its reboot");
            // Resume was pressed while it waited: the bot trades again, so it must not be stopped in the middle of a trade.
            if (!sw.IsPaused)
                return Skip(sw, log, "was resumed before its reboot");
            if (DateTime.UtcNow >= idleBy)
            {
                log($"{sw.Name} is still busy after {t.IdleWait.TotalMinutes:0} minutes. Rebooting it anyway.");
                break;
            }
            await Task.Delay(t.Poll).ConfigureAwait(false);
        }

        sw.HoldRecovery(true);
        try
        {
            var stoppedAt = DateTime.UtcNow;
            sw.Stop();
            while ((sw.IsRunning || sw.IsStopping) && DateTime.UtcNow - stoppedAt < t.StopWait)
                await Task.Delay(t.Poll).ConfigureAwait(false);
            if (sw.IsRunning || sw.IsStopping)
                return Skip(sw, log, "didn't stop in time for its reboot");
            var rest = t.PauseAfterStop - (DateTime.UtcNow - stoppedAt);
            if (rest > TimeSpan.Zero)
                await Task.Delay(rest).ConfigureAwait(false);

            sw.TradeAgain();
            sw.Reboot();
            log($"Rebooting {sw.Name}: the game closes and reopens, then it trades again.");
            return true;
        }
        finally
        {
            sw.HoldRecovery(false);
        }
    }

    private static bool Skip(ISwitchPanel sw, Action<string> log, string why)
    {
        sw.TradeAgain(); // never leave it set to Idle: the next time it starts, it trades as before
        // A bot that crashed while it waited for the reboot looks the same as one the owner stopped. Start it again
        // (after TradeAgain, which hands a crashed bot back); a bot stopped on purpose is left alone.
        sw.RestartIfCrashed();
        log($"{sw.Name} {why}. Reboot skipped.");
        return false;
    }
}

/// <summary>The program's own controls for one bot (<see cref="BotSource{T}"/>, which its panel buttons call).</summary>
internal sealed class BotSourcePanel(BotSource<PokeBotState> source, BotRecoveryService<PokeBotState>? recovery, PokeRoutineType routine) : ISwitchPanel
{
    public string Name => source.Bot.Connection.Name;
    public bool IsRunning => source.IsRunning;
    public bool IsStopping => source.IsStopping;
    public bool IsIdle => source.Bot.Config.CurrentRoutineType == PokeRoutineType.Idle;
    public bool IsPaused => source.IsPaused;

    public bool Idle()
    {
        if (source.IsPaused)
            return false; // the owner already set it to Idle: leave it to them
        source.Pause();
        if (!source.IsPaused)
            return false;
        // What Idle does in the background, done right away: the trade bot must not pick up another trade first.
        source.Bot.Config.Pause();
        return true;
    }

    public void Stop() => source.Stop();
    public void Reboot() => source.RebootAndStop();
    public void TradeAgain()
    {
        source.Bot.Config.Initialize(routine);
        // A bot that crashed while it was set to Idle for the reboot is handed back to crash recovery, not left "stopped".
        source.ReleasePause();
    }

    public void RestartIfCrashed()
    {
        // StopRequested is still set after a Stop by the owner; after a crash while set to Idle, TradeAgain cleared it.
        if (source.IsRunning || source.IsStopping || source.StopRequested || !source.LastRunFaulted)
            return;
        // Same as crash recovery: fresh connection, and the game reopens so it goes online again. If the console is
        // still unreachable this start fails as an ordinary crash, which crash recovery retries.
        source.Bot.PrepareForRecovery(true);
        source.Start();
    }

    public void HoldRecovery(bool hold)
    {
        if (hold)
            recovery?.MarkIntentionallyStopped(Name);
        else
            recovery?.ClearIntentionallyStopped(Name);
    }
}
