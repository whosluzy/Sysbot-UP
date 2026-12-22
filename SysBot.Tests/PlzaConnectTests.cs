using FluentAssertions;
using PKHeX.Core;
using SysBot.Base;
using SysBot.Pokemon;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SysBot.Tests;

/// <summary>
/// Dec 22 2026 (owner: "it connects > fails to see there is a pop up saying connected online > assumes it didnt connect >
/// restarts game > does the same thing"): a simulated Legends: Z-A console, so going online can be tested without a Switch.
/// Real time is used (the bot's own delays), so the scenarios run side by side.
/// </summary>
public class PlzaConnectTests
{
    private enum Screen { Overworld, XMenu, LinkPlay, LinkTrade, Question, Connecting, Popup, ErrorBox, Panel, Keypad, Home, CloseBox, Closed, Loading }

    /// <summary>Menus, connection and memory flags of the game, driven only by the button presses the bot sends.</summary>
    private sealed class FakeZA : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        public int Port { get; }

        public bool FlagWaitsForPopup = true; // the online flag stays 0 until the "connected" message is closed
        public bool AsksFirst;                // "...your game will be saved. OK?" Yes / No before it connects
        public bool NetworkUp = true;
        public double ConnectSeconds = 6;

        public Screen Now = Screen.Overworld;
        public bool Online;
        private bool _flag;
        private int _cursor;
        private DateTime _until;
        public string Typed = "";
        public int Restarts, Connects;
        public readonly List<string> History = [];
        private readonly DateTime _t0 = DateTime.UtcNow;

        public FakeZA()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoop);
        }

        private void Go(Screen s, string why)
        {
            Now = s;
            _cursor = 0;
            History.Add($"{(DateTime.UtcNow - _t0).TotalSeconds,5:0.0}s {why} -> {s}");
        }

        private void Tick()
        {
            if (Now is Screen.Connecting && DateTime.UtcNow >= _until)
            {
                if (NetworkUp)
                {
                    Online = true;
                    Connects++;
                    if (!FlagWaitsForPopup)
                        _flag = true;
                    Go(Screen.Popup, "connected, message shown");
                }
                else
                {
                    Go(Screen.ErrorBox, "no internet");
                }
            }
        }

        private void Press(string b)
        {
            Tick();
            switch (Now)
            {
                case Screen.Overworld:
                    if (b == "X") Go(Screen.XMenu, "X");
                    else if (b == "HOME") Go(Screen.Home, "HOME");
                    break;
                case Screen.XMenu: // Boxes, Satchel, Pokédex, Research, Royale, Link Play: up from the top wraps to the last
                    if (b == "DUP") _cursor = (_cursor + 5) % 6;
                    else if (b == "A" && _cursor == 5) Go(Screen.LinkPlay, "Link Play");
                    else if (b == "B") Go(Screen.Overworld, "B");
                    break;
                case Screen.LinkPlay: // Ranked, Private, Link Trade
                    if (b == "DRIGHT") _cursor = Math.Min(2, _cursor + 1);
                    else if (b == "A" && _cursor == 2) Go(Screen.LinkTrade, "Link Trade");
                    else if (b == "B") Go(Screen.XMenu, "B");
                    break;
                case Screen.LinkTrade: // Nearby, Faraway
                    if (b == "DRIGHT") _cursor = 1;
                    else if (b == "B") Go(Screen.LinkPlay, "B");
                    else if (b == "A" && _cursor == 1)
                    {
                        if (Online) Go(Screen.Panel, "Faraway Players (online)");
                        else if (AsksFirst) Go(Screen.Question, "Faraway Players (asks to save first)");
                        else { _until = DateTime.UtcNow.AddSeconds(ConnectSeconds); Go(Screen.Connecting, "Faraway Players (going online)"); }
                    }
                    break;
                case Screen.Question: // the cursor is on Yes
                    if (b == "A") { _until = DateTime.UtcNow.AddSeconds(ConnectSeconds); Go(Screen.Connecting, "Yes (going online)"); }
                    else if (b == "B") Go(Screen.LinkTrade, "No");
                    break;
                case Screen.Popup: // "You're now connected to the internet": A or B closes it
                    if (b is "A" or "B") { _flag = true; Go(Screen.Panel, $"{b} closed the message"); }
                    break;
                case Screen.ErrorBox:
                    if (b is "A" or "B") Go(Screen.LinkTrade, $"{b} closed the error");
                    break;
                case Screen.Panel:
                    if (b == "A") { Typed = ""; Go(Screen.Keypad, "A"); }
                    else if (b == "B") Go(Screen.LinkTrade, "B");
                    break;
                case Screen.Keypad:
                    if (b == "A") Typed += "1"; // the key under the cursor
                    else if (b == "B") { if (Typed.Length > 0) Typed = Typed[..^1]; else Go(Screen.Panel, "B on the empty keypad"); }
                    break;
                case Screen.Home:
                    if (b == "X") Go(Screen.CloseBox, "X");
                    break;
                case Screen.CloseBox:
                    if (b == "A") { Online = _flag = false; Restarts++; Go(Screen.Closed, "game closed"); }
                    break;
                case Screen.Closed:
                    if (b == "A") { _until = DateTime.UtcNow.AddSeconds(8); Go(Screen.Loading, "game started"); }
                    break;
                case Screen.Loading:
                    if (b == "A" && DateTime.UtcNow >= _until) Go(Screen.Overworld, "title screen skipped");
                    break;
            }
            if (Now is not (Screen.Home or Screen.CloseBox or Screen.Closed or Screen.Loading or Screen.Overworld) && b == "HOME")
                Go(Screen.Home, "HOME");
        }

        private byte Peek(ulong offset)
        {
            Tick();
            if (offset == PokeDataOffsetsPLZA.ConnectedOffset)
                return _flag ? (byte)1 : (byte)0;
            if (offset == PokeDataOffsetsPLZA.MenuOffset)
                return Now switch
                {
                    Screen.XMenu => 1,
                    Screen.LinkPlay => 2,
                    Screen.LinkTrade or Screen.Question or Screen.Connecting or Screen.Popup or Screen.ErrorBox or Screen.Panel or Screen.Keypad => 3,
                    Screen.Loading => 9, // title screen: not the overworld yet
                    _ => 0,
                };
            return 0;
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            var stream = client.GetStream();
            while (await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false) is { } line)
            {
                var p = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 0)
                    continue;
                string? answer = null;
                lock (_lock)
                {
                    if (p[0] == "click")
                        Press(p[1]);
                    else if (p[0] == "peekMain")
                        answer = Peek(Convert.ToUInt64(p[1][2..], 16)).ToString("X2", CultureInfo.InvariantCulture).PadRight(int.Parse(p[2]) * 2, '0');
                }
                if (answer is not null)
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(answer + "\n"), _cts.Token).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    private static PokeTradeBotPLZA MakeBot(FakeZA console)
    {
        var hub = new PokeTradeHub<PA9>(new PokeTradeHubConfig());
        var cfg = new PokeBotState { Connection = new SwitchConnectionConfig { IP = "127.0.0.1", Port = console.Port, Protocol = SwitchProtocol.WiFi } };
        var bot = new PokeTradeBotPLZA(hub, cfg);
        bot.Connection.Connect();
        return bot;
    }

    private static T Field<T>(PokeTradeBotPLZA bot, string name) => (T)typeof(PokeTradeBotPLZA).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bot)!;
    private static void SetField(PokeTradeBotPLZA bot, string name, object value) => typeof(PokeTradeBotPLZA).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(bot, value);

    /// <summary>The bot's own "go online and open Link Trade" step, as every trade runs it.</summary>
    private static Task<bool> GoOnline(PokeTradeBotPLZA bot, CancellationToken token)
        => (Task<bool>)typeof(PokeTradeBotPLZA).GetMethod("EnsureConnectedAndInPortal", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(bot, [token])!;

    private sealed record Outcome(string Name, bool Ok, FakeZA Console, PokeTradeBotPLZA Bot, double Seconds)
    {
        public string Story => $"{Name} ({Seconds:0} s):\n" + string.Join("\n", Console.History);
    }

    private static async Task<Outcome> Run(string name, FakeZA console, int failuresSoFar = 0)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var bot = MakeBot(console);
        SetField(bot, "_consecutiveConnectionFailures", failuresSoFar);
        var t0 = DateTime.UtcNow;
        bool ok = await Task.Run(() => GoOnline(bot, cts.Token));
        return new Outcome(name, ok, console, bot, (DateTime.UtcNow - t0).TotalSeconds);
    }

    private static void ShouldBeReadyForTheCode(Outcome o)
    {
        o.Ok.Should().BeTrue("the game can connect. " + o.Story);
        o.Console.Restarts.Should().Be(0, "a restart throws the good connection away. " + o.Story);
        o.Console.Now.Should().Be(Screen.Keypad, "the next step types the Link Code. " + o.Story);
        o.Console.Typed.Should().BeEmpty("no stray press may land in the Link Code. " + o.Story);
        Field<int>(o.Bot, "_consecutiveConnectionFailures").Should().Be(0);
        Field<bool>(o.Bot, "_connectionWaitPending").Should().BeFalse();
    }

    [Fact]
    public async Task GoesOnlineWithoutRestartingTheGame()
    {
        using var message = new FakeZA { FlagWaitsForPopup = true };
        using var normal = new FakeZA { FlagWaitsForPopup = false };
        using var slow = new FakeZA { FlagWaitsForPopup = true, ConnectSeconds = 45 };
        using var slowNormal = new FakeZA { FlagWaitsForPopup = false, ConnectSeconds = 45 };
        using var asks = new FakeZA { FlagWaitsForPopup = true, AsksFirst = true };
        using var asksNormal = new FakeZA { FlagWaitsForPopup = false, AsksFirst = true };
        using var offline = new FakeZA { NetworkUp = false };
        using var offlineThird = new FakeZA { NetworkUp = false };

        var all = await Task.WhenAll(
            Run("the connected message hides the flag", message),
            Run("normal connect", normal),
            Run("slow connect, message hides the flag", slow),
            Run("slow connect", slowNormal),
            Run("asks to save first, message hides the flag", asks),
            Run("asks to save first", asksNormal),
            Run("no internet, first failure", offline),
            Run("no internet, third failure in a row", offlineThird, failuresSoFar: 2));

        foreach (var o in all)
            Console.WriteLine(o.Story + $"\n  -> {(o.Ok ? "ready for the code" : "gave up")}, restarts {o.Console.Restarts}\n");

        for (int i = 0; i < 6; i++)
            ShouldBeReadyForTheCode(all[i]);
        all[0].Seconds.Should().BeLessThan(65, "the customer is waiting. " + all[0].Story);
        all[1].Console.History.Should().NotContain(h => h.Contains("closed the message") && h.Contains("B closed"), "a normal connect goes straight through. " + all[1].Story);

        // Really offline: requeue the customer and stay in the overworld. A fresh game only on the third failure in a row.
        all[6].Ok.Should().BeFalse();
        all[6].Console.Restarts.Should().Be(0, all[6].Story);
        all[6].Console.Now.Should().Be(Screen.Overworld, all[6].Story);
        Field<bool>(all[6].Bot, "_connectionWaitPending").Should().BeFalse();
        all[7].Ok.Should().BeFalse();
        all[7].Console.Restarts.Should().Be(1, all[7].Story);
        all[7].Console.Now.Should().Be(Screen.Overworld, all[7].Story);
        Field<bool>(all[7].Bot, "_connectionWaitPending").Should().BeTrue("the wait comes before the next customer");

        // The next trade on the same game takes the short way in: already online, nothing in the way.
        SetField(all[0].Bot, "StartFromOverworld", true);
        var again = await Run("second trade", message);
        ShouldBeReadyForTheCode(again);
        again.Seconds.Should().BeLessThan(40, again.Story);
    }
}
