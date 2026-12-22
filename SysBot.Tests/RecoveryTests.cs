using FluentAssertions;
using SysBot.Base;
using SysBot.Pokemon;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SysBot.Tests;

/// <summary>
/// Dec 19 2026 (owner: "All bots crash when the wifi drops"): a bot whose console can't be reached keeps being
/// restarted until it answers again, then reopens the game; a bot the owner stopped is never restarted.
/// </summary>
public class RecoveryTests
{
    private sealed class FakeBot(PokeBotState cfg) : RoutineExecutor<PokeBotState>(cfg)
    {
        public volatile bool RanMainLoop;
        public volatile bool SawGameRestartFlag;
        public volatile int MainLoops;
        public volatile int Reboots;
        public int RebootSeconds = 3;

        public override string GetSummary() => "fake";
        public override Task HardStop() => Task.CompletedTask;
        public override Task InitialStartup(CancellationToken token) => Task.CompletedTask;
        public override async Task RebootAndStop(CancellationToken token)
        {
            Reboots++;
            await Task.Delay(TimeSpan.FromSeconds(RebootSeconds), token).ConfigureAwait(false);
        }
        public override Task SetController(ControllerType Controller, CancellationToken token) => Task.CompletedTask;
        public override void SoftStop() { }

        public override async Task MainLoop(CancellationToken token)
        {
            SawGameRestartFlag = RestartGameOnStart;
            RestartGameOnStart = false;
            RanMainLoop = true;
            MainLoops++;
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static (BotRunner<PokeBotState> runner, FakeBot bot) MakeBot(int port)
    {
        var cfg = new PokeBotState { Connection = new SwitchConnectionConfig { IP = "127.0.0.1", Port = port, Protocol = SwitchProtocol.WiFi } };
        var bot = new FakeBot(cfg);
        var runner = new BotRunner<PokeBotState>();
        runner.Add(bot); // added before the recovery service exists, like the app does at load
        return (runner, bot);
    }

    // Strict limits on purpose: the old code gave up after these; Retry Until Back must ignore them.
    private static RecoveryConfiguration Config() => new()
    {
        InitialRecoveryDelaySeconds = 0,
        RetryUntilBackMaxDelaySeconds = 5,
        MaxRecoveryAttempts = 1,
        MaxCrashesInWindow = 1,
    };

    private static async Task<bool> WaitFor(Func<bool> condition, int seconds)
    {
        for (int i = 0; i < seconds * 10; i++)
        {
            if (condition())
                return true;
            await Task.Delay(100);
        }
        return condition();
    }

    [Fact]
    public async Task KeepsRetryingUntilTheConsoleIsBackThenReopensTheGame()
    {
        var port = FreePort();
        var (runner, bot) = MakeBot(port);
        using var service = new BotRecoveryService<PokeBotState>(runner, Config());
        var source = runner.Bots[0];

        source.Start(); // console unreachable ("Wi-Fi down"): the run fails to connect
        (await WaitFor(() => source.LastRunFaulted && !source.IsRunning, 15)).Should().BeTrue();

        // Past the old limits (1 attempt, 1 crash per window) it must still be trying.
        (await WaitFor(() => service.GetRecoveryState(bot.Connection.Name)?.ConsecutiveFailures >= 3, 90)).Should().BeTrue();
        bot.RanMainLoop.Should().BeFalse();

        // "Wi-Fi is back": the console answers again.
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            (await WaitFor(() => bot.RanMainLoop, 40)).Should().BeTrue();
            bot.SawGameRestartFlag.Should().BeTrue("a recovered bot reopens the game before trading");
            source.IsRunning.Should().BeTrue();
        }
        finally
        {
            runner.StopAll();
            listener.Stop();
        }
    }

    [Fact]
    public async Task ARebootCountsAsRunningSoAStartCannotOverlapIt()
    {
        var port = FreePort();
        var (runner, bot) = MakeBot(port);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var source = runner.Bots[0];
        try
        {
            source.RebootAndStop();
            await Task.Delay(1_500);
            source.IsRunning.Should().BeTrue("the game is still rebooting");
            source.IsRebooting.Should().BeTrue();

            source.Start(); // what "Restart all consoles" did 5 s after the reboot
            await Task.Delay(500);
            bot.MainLoops.Should().Be(0, "a Start during the reboot must not run the bot on the same connection");

            (await WaitFor(() => !source.IsRebooting, 15)).Should().BeTrue();
            bot.Reboots.Should().Be(1);
            source.LastRunFaulted.Should().BeFalse();

            source.Start(); // after the reboot it starts normally
            (await WaitFor(() => bot.MainLoops == 1, 15)).Should().BeTrue();
        }
        finally
        {
            runner.StopAll();
            listener.Stop();
        }
    }

    [Fact]
    public async Task AFailedRebootIsRecoveredOnceTheConsoleIsBack()
    {
        var port = FreePort();
        var (runner, bot) = MakeBot(port);
        using var service = new BotRecoveryService<PokeBotState>(runner, Config());
        var source = runner.Bots[0];

        source.RebootAndStop(); // console unreachable: the reboot can't connect
        (await WaitFor(() => source.LastRunFaulted && !source.IsRunning, 15)).Should().BeTrue();

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            (await WaitFor(() => bot.RanMainLoop, 40)).Should().BeTrue();
            bot.SawGameRestartFlag.Should().BeTrue();
        }
        finally
        {
            runner.StopAll();
            listener.Stop();
        }
    }

    [Fact]
    public async Task EveryStartOpensAFreshConnection()
    {
        var port = FreePort();
        var (runner, bot) = MakeBot(port);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var source = runner.Bots[0];
        try
        {
            source.Start();
            (await WaitFor(() => bot.MainLoops == 1, 15)).Should().BeTrue();
            using var first = await listener.AcceptTcpClientAsync();

            source.Stop(); // the socket stays open after a stop, like after a Wi-Fi drop
            (await WaitFor(() => !source.IsRunning, 15)).Should().BeTrue();

            source.Start();
            (await WaitFor(() => bot.MainLoops == 2, 15)).Should().BeTrue();
            var second = listener.AcceptTcpClientAsync();
            (await Task.WhenAny(second, Task.Delay(5_000))).Should().Be(second, "the old code reused the old socket");
            second.Result.Dispose();
        }
        finally
        {
            runner.StopAll();
            listener.Stop();
        }
    }

    [Fact]
    public async Task AReadWithNoAnswerGivesUpInsteadOfHangingForever()
    {
        var port = FreePort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(); // accepts connections but never answers, like a console that went silent
        try
        {
            var socket = SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig { IP = "127.0.0.1", Port = port, Protocol = SwitchProtocol.WiFi });
            socket.Connect();
            var read = socket.PointerAll([0x10], CancellationToken.None);
            // 30 s read limit, reconnect, the same read asked once more (another 30 s): it must end, not hang.
            (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(100)))).Should().Be(read);
            // a second read with no answer is reported as a connection error (the bot then reconnects), not as an empty answer
            await FluentActions.Awaiting(() => read).Should().ThrowAsync<SocketException>();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task AConnectionDroppedMidReadIsReconnectedAndTheReadAnswered()
    {
        var port = FreePort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var server = Task.Run(async () =>
        {
            // First connection: take the request, then drop the connection without answering (Wi-Fi drop).
            using (var first = await listener.AcceptTcpClientAsync())
            {
                var buf = new byte[256];
                await first.GetStream().ReadAsync(buf);
            }
            // Second connection (the in-place reconnect): answer every pointerAll with an address.
            using var second = await listener.AcceptTcpClientAsync();
            var reader = new System.IO.StreamReader(second.GetStream());
            var stream = second.GetStream();
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.StartsWith("pointerAll"))
                {
                    var answer = System.Text.Encoding.ASCII.GetBytes("0000000012345678\n");
                    await stream.WriteAsync(answer);
                    return;
                }
            }
        });
        try
        {
            var socket = SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig { IP = "127.0.0.1", Port = port, Protocol = SwitchProtocol.WiFi });
            socket.Connect();
            var read = socket.PointerAll([0x10], CancellationToken.None);
            (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(60)))).Should().Be(read);
            (await read).Should().NotBe(0UL, "the read is asked again on the new connection and answered");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task NeverRestartsABotTheOwnerStopped()
    {
        var port = FreePort();
        var (runner, bot) = MakeBot(port);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        using var service = new BotRecoveryService<PokeBotState>(runner, Config());
        var source = runner.Bots[0];
        try
        {
            source.Start();
            (await WaitFor(() => bot.RanMainLoop, 15)).Should().BeTrue();
            bot.SawGameRestartFlag.Should().BeFalse("a normal start does not set the crash-recovery flag");

            source.Stop();
            (await WaitFor(() => !source.IsRunning, 15)).Should().BeTrue();
            bot.RanMainLoop = false;

            await Task.Delay(TimeSpan.FromSeconds(12)); // two monitor ticks and more
            bot.RanMainLoop.Should().BeFalse();
            source.IsRunning.Should().BeFalse();
            (service.GetRecoveryState(bot.Connection.Name)?.ConsecutiveFailures ?? 0).Should().Be(0);
        }
        finally
        {
            runner.StopAll();
            listener.Stop();
        }
    }
}
