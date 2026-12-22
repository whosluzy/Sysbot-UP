using System;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Base;

public class BotSource<T>(RoutineExecutor<T> Bot) : IDisposable
    where T : class, IConsoleBotConfig
{
    public readonly RoutineExecutor<T> Bot = Bot;

    private CancellationTokenSource Source = new();

    private bool _disposed;

    public bool IsPaused { get; private set; }

    private volatile bool _isRunning;
    private volatile bool _isRebooting;

    /// <summary>Running a routine, or rebooting the game (a reboot counts as running so a Start can't overlap it).</summary>
    public bool IsRunning { get => _isRunning || _isRebooting; private set => _isRunning = value; }

    /// <summary>A Reboot + Stop is still in progress.</summary>
    public bool IsRebooting => _isRebooting;

    public bool IsStopping { get; private set; }

    /// <summary>The owner (or the app) asked this bot to stop or pause: the recovery service must not start it again.</summary>
    public bool StopRequested { get; private set; }

    /// <summary>The last run ended with an error (for example the console became unreachable), not by a stop.</summary>
    public bool LastRunFaulted { get; private set; }

    /// <summary>The bot was started at least once since the app opened.</summary>
    public bool HasStarted { get; private set; }

    public void Pause()
    {
        StopRequested = true;
        if (!IsRunning || IsStopping)
            return;

        IsPaused = true;
        Task.Run(Bot.SoftStop)
            .ContinueWith(ReportFailure, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously)
            .ContinueWith(_ => IsPaused = false, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Undoes a Pause on a bot that is no longer running (it crashed while it was paused). Without this it keeps
    /// StopRequested, so the recovery service treats the crash as a stop by the owner and never restarts it.
    /// Does nothing on a running or stopping bot.
    /// </summary>
    public void ReleasePause()
    {
        if (IsPaused && !IsRunning && !IsStopping)
        {
            IsPaused = false;
            StopRequested = false;
        }
    }

    // Dec 19 2026: the old version set IsRunning = true right away, but the Stop it had just started set it back to false a
    // moment later while the reboot was still going. "Restart all consoles" then sent Start 5 s later, which ran the bot on
    // the same connection as the reboot ("Already connected prior, skipping initial connection") and both crashed; when
    // the Stop finished later instead, that Start was ignored and the bot stayed stopped. Now the reboot waits for the
    // stop to finish and counts as running until it is done.
    public void RebootAndStop()
    {
        if (_isRebooting)
            return;

        Stop();

        // A reboot that fails (console unreachable) is a crash the recovery service restarts; one that finishes stays stopped.
        StopRequested = false;
        LastRunFaulted = false;
        HasStarted = true;
        _isRebooting = true;

        Task.Run(async () =>
        {
            try
            {
                while (IsStopping)
                    await Task.Delay(100).ConfigureAwait(false);
                await Bot.RebootAndStopAsync(Source.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped by the owner during the reboot.
            }
            catch (Exception ex)
            {
                ReportFailure(Task.FromException(ex));
            }
            finally
            {
                _isRebooting = false;
            }
        });
    }

    public void Restart()
    {
        bool ok = true;
        Task.Run(Bot.Connection.Reset).ContinueWith(task =>
        {
            ok = false;
            ReportFailure(task);
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously)
        .ContinueWith(_ =>
        {
            if (ok)
                Start();
        }, TaskContinuationOptions.RunContinuationsAsynchronously | TaskContinuationOptions.NotOnFaulted);
    }

    public void Resume()
    {
        // Resume used to call Start, which stopped a paused bot and then returned without starting it (the stop was
        // still in progress): the bot ended up stopped on purpose and crash recovery left it alone. A paused bot that
        // is still running is only told to take work again: no stop, no game restart.
        if (IsPaused && IsRunning && !IsStopping && !_isRebooting && Bot.SoftResume())
        {
            IsPaused = false;
            StopRequested = false;
            return;
        }

        Start();
    }

    public void Start()
    {
        if (IsPaused)
            Stop(); // can't soft-resume; just re-launch

        if (IsRunning || IsStopping)
            return;

        IsPaused = false; // a bot that crashed while paused must not start as "paused" (the Stop above returned early)
        StopRequested = false;
        LastRunFaulted = false;
        HasStarted = true;
        IsRunning = true;
        Task.Run(async () => await Bot.RunAsync(Source.Token)
            .ContinueWith(ReportFailure, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously)
            .ContinueWith(_ => IsRunning = false));
    }

    public void Stop()
    {
        StopRequested = true;
        if (!IsRunning || IsStopping)
            return;

        IsStopping = true;
        var oldSource = Source;
        oldSource.Cancel();
        Source = new CancellationTokenSource();

        Task.Run(async () => await Bot.HardStop()
            .ContinueWith(ReportFailure, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously)
            .ContinueWith(_ =>
            {
                IsPaused = IsRunning = IsStopping = false;
                oldSource.Dispose();
            }));
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            try
            {
                Source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            Source.Dispose();
        }

        _disposed = true;
    }

    private void ReportFailure(Task finishedTask)
    {
        var ident = Bot.Connection.Name;
        var ae = finishedTask.Exception;
        if (ae == null)
        {
            LogUtil.LogError("Bot has stopped without error.", ident);
            return;
        }

        LastRunFaulted = true;
        LogUtil.LogError("Bot has crashed!", ident);

        if (!string.IsNullOrEmpty(ae.Message))
            LogUtil.LogError("Aggregate message: " + ae.Message, ident);

        var st = ae.StackTrace;
        if (!string.IsNullOrEmpty(st))
            LogUtil.LogError("Aggregate stacktrace: " + st, ident);

        foreach (var e in ae.InnerExceptions)
        {
            if (!string.IsNullOrEmpty(e.Message))
                LogUtil.LogError("Inner message: " + e.Message, ident);
            LogUtil.LogError("Inner stacktrace: " + e.StackTrace, ident);
        }
    }
}
