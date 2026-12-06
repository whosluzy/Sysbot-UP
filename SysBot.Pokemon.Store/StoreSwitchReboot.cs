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
}

/// <summary>Waits used by <see cref="StoreSwitchReboot.RebootAsync"/>.</summary>
public sealed record SwitchRebootTimings(TimeSpan Poll, TimeSpan IdleWait, TimeSpan StopWait, TimeSpan PauseAfterStop)
{
    /// <summary>The pause after stopping is the one the program's REBOOT button makes (3.5 s) before it reboots.</summary>
    public static readonly SwitchRebootTimings Default = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3.5));
}

/// <summary>
/// Reboots a Switch whose trade bot couldn't find several website customers in a row in Link Trade. A Switch stuck in
/// offline mode keeps "searching" and never meets anyone; a reboot (the same as its Reboot button) brings it back.
/// Counted per Switch; a delivered website order starts its count over, so customers who now and then never come don't
/// add up to a reboot. The bridge counts real website customers only (no Discord, admin or test orders), and only that
/// one Switch reboots.
/// </summary>
public sealed class StoreSwitchReboot
{
    private readonly Dictionary<object, int> _misses = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _rebooting = new(ReferenceEqualityComparer.Instance);
    private readonly object _sync = new();

    /// <summary>
    /// Counts one more website customer in a row this Switch couldn't find and returns its count so far. <paramref name="rebootNow"/>
    /// is true when the count reached <paramref name="limit"/>: the count starts over and the Switch counts as
    /// rebooting until <see cref="Done"/>. Nothing counts while it reboots, and a limit of 0 or less never reboots.
    /// </summary>
    public int CountNoShow(object bot, int limit, out bool rebootNow)
    {
        lock (_sync)
        {
            rebootNow = false;
            if (_rebooting.Contains(bot))
                return 0;
            var count = (_misses.TryGetValue(bot, out var n) ? n : 0) + 1;
            if (limit > 0 && count >= limit)
            {
                _misses[bot] = 0;
                _rebooting.Add(bot);
                rebootNow = true;
                return count;
            }
            _misses[bot] = count;
            return count;
        }
    }

    /// <summary>The Switch's reboot is over (or was skipped): it counts again from zero.</summary>
    public void Done(object bot)
    {
        lock (_sync)
            _rebooting.Remove(bot);
    }

    /// <summary>The Switch delivered a website order, so it works: its count of missed customers starts over.</summary>
    public void Delivered(object bot)
    {
        lock (_sync)
            _misses.Remove(bot);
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
    public void TradeAgain() => source.Bot.Config.Initialize(routine);

    public void HoldRecovery(bool hold)
    {
        if (hold)
            recovery?.MarkIntentionallyStopped(Name);
        else
            recovery?.ClearIntentionallyStopped(Name);
    }
}
