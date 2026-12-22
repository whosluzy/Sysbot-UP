using PKHeX.Core;
using PKHeX.Core.Searching;
using SysBot.Base;
using SysBot.Pokemon.Helpers;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SysBot.Base.SwitchButton;
using static SysBot.Pokemon.PokeDataOffsetsLGPE;

namespace SysBot.Pokemon;

public class PokeTradeBotLGPE(PokeTradeHub<PB7> Hub, PokeBotState Config) : PokeRoutineExecutor7LGPE(Config), ICountBot, ITradeBot
{
    private readonly TradeSettings TradeSettings = Hub.Config.Trade;

    public readonly TradeAbuseSettings AbuseSettings = Hub.Config.TradeAbuse;

    public event EventHandler<Exception>? ConnectionError;

    public event EventHandler? ConnectionSuccess;

    public event Action<int>? TradeProgressChanged;


    private void OnConnectionError(Exception ex)
    {
        ConnectionError?.Invoke(this, ex);
    }

    private void OnConnectionSuccess()
    {
        ConnectionSuccess?.Invoke(this, EventArgs.Empty);
    }

    public ICountSettings Counts => TradeSettings;

    /// <summary>
    /// Folder to dump received trade data to.
    /// </summary>
    /// <remarks>If null, will skip dumping.</remarks>
    private readonly IDumper DumpSetting = Hub.Config.Folder;

    /// <summary>
    /// Synchronized start for multiple bots.
    /// </summary>
    public bool ShouldWaitAtBarrier { get; private set; }

    /// <summary>
    /// Tracks failed synchronized starts to attempt to re-sync.
    /// </summary>
    public int FailedBarrier { get; private set; }

    public override async Task MainLoop(CancellationToken token)
    {
        try
        {
            await InitializeHardware(Hub.Config.Trade, token).ConfigureAwait(false);

            // Back after a crash with the game closed (it crashed, or the launch failed): IdentifyTrainer would fail on
            // every recovery try and nothing would ever open the game. Only for a bot that identified this game before in
            // this session, and only when no software is running (title all zeros): any other answer is never touched.
            bool recoveryStart = RestartGameOnStart && IdentifiedBefore;
            bool gameReopened = false;
            if (recoveryStart && IsNoTitle(await SwitchConnection.GetTitleID(token).ConfigureAwait(false)))
            {
                Log("Reconnected after a crash and no game is running: starting the game.");
                await StartGame(Hub.Config, token).ConfigureAwait(false);
                RestartGameOnStart = false; // freshly started, do not reopen it again below
                gameReopened = true;
            }

            Log("Identifying trainer data of the host console.");
            SAV7b sav;
            try
            {
                sav = await IdentifyTrainer(token).ConfigureAwait(false);
            }
            catch (Exception e) when (recoveryStart && !gameReopened && e.Message.StartsWith(InvalidTrainerDataMessage, StringComparison.Ordinal))
            {
                // The title check passed, so the right game is running but has no trainer loaded: it sits on its title screen.
                Log("Reconnected after a crash and the game is not loaded: reopening the game.");
                RestartGameOnStart = false; // reopened here, do not reopen it again below
                await ReOpenGame(Hub.Config, token).ConfigureAwait(false);
                sav = await IdentifyTrainer(token).ConfigureAwait(false);
            }
            IdentifiedBefore = true;
            RecentTrainerCache.SetRecentTrainer(sav);

            // Dec 19 2026: back after a crash (Wi-Fi drop): reopen the game so it goes online fresh before trading.
            if (RestartGameOnStart)
            {
                RestartGameOnStart = false;
                Log("Reconnected after a crash: reopening the game so it goes online fresh.");
                await ReOpenGame(Hub.Config, token).ConfigureAwait(false);
            }

            SeenConnectionDrops = SwitchConnection.ConnectionDrops; // the bot just started, earlier drops don't matter
            OnConnectionSuccess();
            Log($"Starting main {nameof(PokeTradeBotLGPE)} loop.");
            await InnerLoop(sav, token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            OnConnectionError(e);
            throw;
        }

        Log($"Ending {nameof(PokeTradeBotLGPE)} loop.");

        await HardStop().ConfigureAwait(false);
    }

    public override async Task HardStop()
    {
        UpdateBarrier(false);
        await CleanExit(TradeSettings, CancellationToken.None).ConfigureAwait(false);
    }

    public override async Task RebootAndStop(CancellationToken t)
    {
        await ReOpenGame(Hub.Config, t).ConfigureAwait(false);
        await HardStop().ConfigureAwait(false);
        await Task.Delay(2_000, t).ConfigureAwait(false);
        if (!t.IsCancellationRequested)
        {
            Log("Restarting the main loop.");
            await MainLoop(t).ConfigureAwait(false);
        }
    }

    // True once IdentifyTrainer has succeeded on this bot (the bot object survives restarts), so the mode is known to be right.
    private bool IdentifiedBefore;

    // Start of the message IdentifyTrainer throws when the game is running without a loaded trainer.
    private const string InvalidTrainerDataMessage = "Trainer data is not valid.";

    // GetTitleID answers with all zeros when no software is running. An empty answer (failed read) proves nothing.
    private static bool IsNoTitle(string title)
    {
        title = title.Trim(' ', '\0', '\r', '\n');
        return title.Length != 0 && title.Trim('0').Length == 0;
    }

    public async Task ReOpenGame(PokeTradeHubConfig config, CancellationToken token)
    {
        Log("Error detected, restarting the game!");

        // Close + start; a start that does not reach the overworld is retried 2 more times in there, then it throws.
        await RestartGameLGPE(config, token).ConfigureAwait(false);
        SeenConnectionDrops = SwitchConnection.ConnectionDrops; // the game was just reopened, earlier drops don't matter
    }

    // When the console's Wi-Fi drops, the bot reconnects to the console, but the game has lost its online session,
    // so the bot would search for a partner while offline and waste a customer's turn.
    // A drop now restarts the game (a freshly opened game starts offline) and Faraway Connection connects it fresh.
    // Only checked before searching and while idle, never once a partner is found.
    private int SeenConnectionDrops;

    private bool ConnectionDropped => SwitchConnection.ConnectionDrops != SeenConnectionDrops;

    private async Task RestartIfConnectionDropped(CancellationToken token)
    {
        if (!ConnectionDropped)
            return;
        Log("The console dropped its connection since the last check. Restarting the game so it goes back online cleanly.");
        await RestartGameLGPE(Hub.Config, token).ConfigureAwait(false);
        SeenConnectionDrops = SwitchConnection.ConnectionDrops; // drops while the game reopened are covered by this restart
    }

    private async Task InnerLoop(SAV7b sav, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Config.IterateNextRoutine();
            var task = Config.CurrentRoutineType switch
            {
                PokeRoutineType.Idle => DoNothing(token),
                _ => DoTrades(sav, token),
            };
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (SocketException e)
            {
                Log(e.Message);
                if (token.IsCancellationRequested)
                    break;
                // This used to end the loop as a normal stop. Reconnect like the other games do.
                var attempts = Hub.Config.Timings.ReconnectAttempts;
                var delay = Hub.Config.Timings.ExtraReconnectDelay;
                var protocol = Config.Connection.Protocol;
                if (!await TryReconnect(attempts, delay, protocol, token).ConfigureAwait(false))
                    throw; // end as a crash so the recovery service restarts the bot, not as a clean stop that stays down
                // This reconnect is a drop too, but it is not counted: make the next check restart the game.
                if (protocol is SwitchProtocol.WiFi)
                    SeenConnectionDrops = -1;
            }
        }
    }

    private async Task DoNothing(CancellationToken token)
    {
        int waitCounter = 0;
        while (!token.IsCancellationRequested && Config.NextRoutineType == PokeRoutineType.Idle)
        {
            if (waitCounter == 0)
                Log("No task assigned. Waiting for new task assignment.");
            waitCounter++;
            if (waitCounter % 10 == 0 && Hub.Config.AntiIdle)
                await Click(B, 1_000, token).ConfigureAwait(false);
            else
                await Task.Delay(1_000, token).ConfigureAwait(false);
        }
    }

    private async Task DoTrades(SAV7b sav, CancellationToken token)
    {
        var type = Config.CurrentRoutineType;
        int waitCounter = 0;
        while (!token.IsCancellationRequested && Config.NextRoutineType == type)
        {
            var (detail, priority) = GetTradeData(type);
            if (detail is null)
            {
                await RestartIfConnectionDropped(token).ConfigureAwait(false); // refresh right away, not when the next customer comes
                await WaitForQueueStep(waitCounter++, token).ConfigureAwait(false);
                continue;
            }
            waitCounter = 0;

            string tradetype = $" ({detail.Type})";
            Log($"Starting next {type}{tradetype} Bot Trade. Getting data...");
            TradeProgressChanged?.Invoke(2);

            Hub.Config.Stream.StartTrade(this, detail, Hub);
            Hub.Queues.StartTrade(this, detail);

            await PerformTrade(sav, detail, type, priority, token).ConfigureAwait(false);
        }
    }

    private async Task WaitForQueueStep(int waitCounter, CancellationToken token)
    {
        if (waitCounter == 0)
        {
            // Updates the assets.
            Hub.Config.Stream.IdleAssets(this);
            Log("Nothing to check, waiting for new users...");
            TradeProgressChanged?.Invoke(0);

        }

        const int interval = 10;
        if (waitCounter % interval == interval - 1 && Hub.Config.AntiIdle)
            await Click(B, 1_000, token).ConfigureAwait(false);
        else
            await Task.Delay(1_000, token).ConfigureAwait(false);
    }

    protected virtual (PokeTradeDetail<PB7>? detail, uint priority) GetTradeData(PokeRoutineType type)
    {
        string botName = Connection.Name;
        if (Hub.Queues.TryDequeue(type, out var detail, out var priority, botName))
            return (detail, priority);
        if (Hub.Queues.TryDequeueLedy(out detail))
            return (detail, PokeTradePriorities.TierFree);
        return (null, PokeTradePriorities.TierFree);
    }

    private async Task PerformTrade(SAV7b sav, PokeTradeDetail<PB7> detail, PokeRoutineType type, uint priority, CancellationToken token)
    {
        PokeTradeResult result;
        try
        {
            detail.IsProcessing = true;
            TradeConcluded = false;
            ClonesSent = false;
            DropsAtSearchStart = SwitchConnection.ConnectionDrops;

            result = await PerformLinkCodeTrade(sav, detail, token).ConfigureAwait(false);
            if (result == PokeTradeResult.Success)
                return;

            // The connection dropped after the search started, so the game lost the trade session: not the customer's fault.
            // Give the usual one-time requeue instead of a cancel. Single trades only (a clone may already be partly traded).
            if (result is (PokeTradeResult.TrainerTooSlow or PokeTradeResult.TrainerLeft)
                && detail.Type is not (PokeTradeType.Batch or PokeTradeType.Clone or PokeTradeType.Dump)
                && SwitchConnection.ConnectionDrops != DropsAtSearchStart)
            {
                Log($"The connection dropped during this trade ({result}). Treating it as a connection error.");
                result = PokeTradeResult.ExceptionConnection;
            }
        }
        catch (SocketException socket)
        {
            Log(socket.Message);
            result = PokeTradeResult.ExceptionConnection;
            HandleAbortedTrade(detail, type, priority, result);
            throw; // let this interrupt the trade loop. re-entering the trade loop will recheck the connection.
        }
        catch (GameStartFailedException e)
        {
            // The game could not be reopened: stop here so the recovery service restarts the bot, never trade on a closed game.
            Log(e.Message);
            if (TradeConcluded)
            {
                detail.IsProcessing = false; // this customer already has the result: no requeue, no second message
            }
            else if (ClonesSent)
            {
                // Part of the clones were already traded: end the order, a requeue would send them again.
                detail.IsProcessing = false;
                detail.SendNotification(this, $"Oops! Something happened. Canceling the trade: {PokeTradeResult.ExceptionConnection}.");
                detail.TradeCanceled(this, PokeTradeResult.ExceptionConnection);
            }
            else
            {
                HandleAbortedTrade(detail, type, priority, PokeTradeResult.ExceptionConnection);
            }
            throw;
        }
        catch (Exception e)
        {
            Log(e.Message);
            result = PokeTradeResult.ExceptionInternal;
        }

        HandleAbortedTrade(detail, type, priority, result);
    }

    // Set once the customer has the final result of the current trade (finished, or canceled as not found).
    private bool TradeConcluded;

    // Set once a clone trade has sent at least one clone: from then on a failed game start must not requeue the customer.
    private bool ClonesSent;

    // Connection drop count when the search for the partner started.
    private int DropsAtSearchStart;

    // Most rounds a menu loop runs before the game is restarted (opening the menu normally takes 1 or 2).
    private const int MaxMenuTries = 15;

    // The menu steps before going online had no limit: with something covering the game they pressed buttons forever.
    // No partner is connected at this point, so restart the game and let the customer be requeued.
    private async Task<PokeTradeResult> RestartAfterStuckMenu(CancellationToken token)
    {
        Log("The menu did not open after several tries. Restarting the game.");
        TradeProgressChanged?.Invoke(0);
        await RestartGameLGPE(Hub.Config, token).ConfigureAwait(false);
        SeenConnectionDrops = SwitchConnection.ConnectionDrops; // the game was just reopened, earlier drops don't matter
        return PokeTradeResult.RecoverStart;
    }

    private void HandleAbortedTrade(PokeTradeDetail<PB7> detail, PokeRoutineType type, uint priority, PokeTradeResult result)
    {
        detail.IsProcessing = false;
        if (result.ShouldAttemptRetry() && detail.Type != PokeTradeType.Random && !detail.IsRetry)
        {
            detail.IsRetry = true;
            Hub.Queues.Enqueue(type, detail, Math.Min(priority, PokeTradePriorities.Tier2));
            detail.SendNotification(this, "Oops! Something happened. I'll requeue you for another attempt.");
        }
        else
        {
            detail.SendNotification(this, $"Oops! Something happened. Canceling the trade: {result}.");
            TradeProgressChanged?.Invoke(0);

            detail.TradeCanceled(this, result);
        }
    }

    private async Task<PokeTradeResult> PerformLinkCodeTrade(SAV7b sav, PokeTradeDetail<PB7> poke, CancellationToken token)
    {
        UpdateBarrier(poke.IsSynchronized);
        poke.TradeInitialize(this);
        Hub.Config.Stream.EndEnterCode(this);
        var toSend = poke.TradeData;
        if (Hub.Config.Legality.UseTradePartnerInfo && !poke.IgnoreAutoOT)
        {
            var trainerID = poke.Trainer.ID;
            var tradeCodeStorage1 = new TradeCodeStorage();
            var tradeDetails = tradeCodeStorage1.GetTradeDetails(trainerID);
            if (tradeDetails != null && tradeDetails.TID != 0 && tradeDetails.SID != 0)
            {
                Log($"Applying AutoOT to the Pokémon using Trainer OT: {tradeDetails.OT}, TID: {tradeDetails.TID}, SID: {tradeDetails.SID}");
                var updatedToSend = await ApplyAutoOT(toSend, trainerID);
                if (updatedToSend != null)
                {
                    toSend = updatedToSend;
                    poke.TradeData = updatedToSend;
                }
            }
        }

        // Check for a drop before the menu steps, after going online and after the code is entered.
        // If one happened, go around again (max 2 times): restart the game and redo the steps instead of searching offline.
        for (int attempt = 0; ; attempt++)
        {
            await RestartIfConnectionDropped(token).ConfigureAwait(false);

            // Written inside the loop: a restarted game reloads its boxes, which removes the injected Pokemon.
            if (toSend.Species != 0)
                await WriteBoxPokemon(toSend, 0, 0, token);
            if (!await IsOnOverworldStandard(token))
            {
                await ExitTrade(true, token).ConfigureAwait(false);
                return PokeTradeResult.RecoverStart;
            }
            await Click(X, 2000, token).ConfigureAwait(false);
            Log("Opening Menu...");
            TradeProgressChanged?.Invoke(5);

            int menuTries = 0;
            while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) != menuscreen)
            {
                if (++menuTries > MaxMenuTries)
                    return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                await Click(B, 2000, token);
                await Click(X, 2000, token);
            }
            Log("Selecting Communicate...");
            TradeProgressChanged?.Invoke(11);

            await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
            await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
            int communicateTries = 0;
            while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == menuscreen || BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) == waitingtotradescreen)
            {
                if (++communicateTries > MaxMenuTries)
                    return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                await Click(A, 1000, token);
                if (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == savescreen || BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == savescreen2)
                {
                    int backTries = 0;
                    while (!await IsOnOverworldStandard(token))
                    {
                        if (++backTries > MaxMenuTries * 2) // one press a second here, so allow twice as many
                            return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                        await Click(B, 1000, token);
                    }
                    await Click(X, 2000, token).ConfigureAwait(false);
                    Log("Opening Menu...");
                    TradeProgressChanged?.Invoke(5);

                    menuTries = 0;
                    while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) != menuscreen)
                    {
                        if (++menuTries > MaxMenuTries)
                            return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                        await Click(B, 2000, token);
                        await Click(X, 2000, token);
                    }
                    Log("Selecting Communicate...");
                    TradeProgressChanged?.Invoke(11);

                    await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
                    await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
                }
            }
            await Task.Delay(2000, token).ConfigureAwait(false);
            Log("Selecting Faraway Connection...");
            TradeProgressChanged?.Invoke(16);


            await SetStick(SwitchStick.RIGHT, 0, -30000, 0, token).ConfigureAwait(false);
            await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
            await Click(A, 10000, token).ConfigureAwait(false);
            await IsOnOverworldStandard(token).ConfigureAwait(false); // a drop is only noticed on a read, so read once before checking
            if (attempt < 2 && ConnectionDropped)
            {
                Log("The console dropped its connection while going online. Starting over instead of searching offline.");
                continue;
            }

            await Click(A, 1000, token).ConfigureAwait(false);
            await EnterLinkCodeLG(poke, token);
            await IsOnOverworldStandard(token).ConfigureAwait(false); // same: the code entry only sends buttons
            if (attempt < 2 && ConnectionDropped)
            {
                Log("The console dropped its connection while entering the code. Starting over instead of searching offline.");
                Hub.Config.Stream.EndEnterCode(this);
                continue;
            }
            break;
        }

        DropsAtSearchStart = SwitchConnection.ConnectionDrops; // drops before this point were answered by a restart above
        poke.TradeSearching(this);
        Log($"Searching for user {poke.Trainer.TrainerName}");
        TradeProgressChanged?.Invoke(48);

        await Task.Delay(3000, token).ConfigureAwait(false);
        var btimeout = new Stopwatch();
        btimeout.Restart();

        while (await LGIsinwaitingScreen(token))
        {
            await Task.Delay(100, token);
            if (btimeout.ElapsedMilliseconds >= 45_000)
            {
                TradeConcluded = true;
                poke.TradeCanceled(this, PokeTradeResult.NoTrainerFound);
                Log($"{poke.Trainer.TrainerName} not found");


                await ExitTrade(false, token);
                Hub.Config.Stream.EndEnterCode(this);
                return PokeTradeResult.NoTrainerFound;
            }
        }
        Log($"{poke.Trainer.TrainerName} Found");
        TradeProgressChanged?.Invoke(53);

        await Task.Delay(10000, token).ConfigureAwait(false);
        var tradepartnersav = new SAV7b();
        var tradepartnersav2 = new SAV7b();
        var tpsarray = await SwitchConnection.ReadBytesAsync(TradePartnerData, 0x168, token);
        tpsarray.CopyTo(tradepartnersav.Blocks.Status.Data);
        var tpsarray2 = await SwitchConnection.ReadBytesAsync(TradePartnerData2, 0x168, token);
        tpsarray2.CopyTo(tradepartnersav2.Blocks.Status.Data);

        var tradeCodeStorage = new TradeCodeStorage();

        if (tradepartnersav.OT != sav.OT)
        {
            uint displaySID = BinaryPrimitives.ReadUInt32LittleEndian(tradepartnersav.Blocks.Status.Data[0..4]) / 1_000_000;
            uint displayTID = BinaryPrimitives.ReadUInt32LittleEndian(tradepartnersav.Blocks.Status.Data[0..4]) % 1_000_000;
            string tid7 = displayTID.ToString("D6");
            string sid7 = displaySID.ToString("D4");
            Log($"Found Link Trade Partner: {tradepartnersav.OT}, TID7: {tid7}, SID7: {sid7}, Game: {tradepartnersav.Version}");
            TradeProgressChanged?.Invoke(60);


            // Save the OT, TID7, and SID7 information in the TradeCodeStorage for tradepartnersav
            tradeCodeStorage.UpdateTradeDetails(poke.Trainer.ID, tradepartnersav.OT, int.Parse(tid7), int.Parse(sid7));

            // Send notification with trainer details
            poke.SendNotification(this, $"Found Partner - OT: {tradepartnersav.OT}, TID: {tid7}, SID: {sid7}");
        }

        if (tradepartnersav2.OT != sav.OT)
        {
            uint displaySID = BinaryPrimitives.ReadUInt32LittleEndian(tradepartnersav2.Blocks.Status.Data[0..4]) / 1_000_000;
            uint displayTID = BinaryPrimitives.ReadUInt32LittleEndian(tradepartnersav2.Blocks.Status.Data[0..4]) % 1_000_000;
            string tid7 = displayTID.ToString("D6");
            string sid7 = displaySID.ToString("D4");
            Log($"Found Link Trade Partner: {tradepartnersav2.OT}, TID7: {tid7}, SID7: {sid7}");
            TradeProgressChanged?.Invoke(60);


            // Save the OT, TID7, and SID7 information in the TradeCodeStorage for tradepartnersav2
            tradeCodeStorage.UpdateTradeDetails(poke.Trainer.ID, tradepartnersav2.OT, int.Parse(tid7), int.Parse(sid7));

            // Send notification with trainer details
            poke.SendNotification(this, $"Found Partner - OT: {tradepartnersav2.OT}, TID: {tid7}, SID: {sid7}");
        }


        if (poke.Type == PokeTradeType.Dump)
        {
            var result = await ProcessDumpTradeAsync(poke, token).ConfigureAwait(false);
            TradeConcluded = result == PokeTradeResult.Success;
            await ExitTrade(false, token).ConfigureAwait(false);
            return result;
        }
        if (poke.Type == PokeTradeType.Clone)
        {
            var result = await ProcessCloneTradeAsync(poke, sav, token);
            TradeConcluded = result is PokeTradeResult.Success or PokeTradeResult.NoTrainerFound;
            await ExitTrade(false, token);
            return result;
        }
        while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == Boxscreen)
        {
            await Click(A, 1000, token);
        }
        poke.SendNotification(this, "You have 15 seconds to select your trade pokemon");
        Log("Waiting on Trade Screen...");


        await Task.Delay(5_000, token).ConfigureAwait(false);
        var tradeResult = await ConfirmAndStartTrading(poke, 0, token);
        if (tradeResult != PokeTradeResult.Success)
        {
            if (tradeResult == PokeTradeResult.TrainerLeft)
                Log("Trade canceled because trainer left the trade.");
            TradeProgressChanged?.Invoke(0);

            await ExitTrade(false, token).ConfigureAwait(false);
            return tradeResult;
        }

        if (token.IsCancellationRequested)
        {
            await ExitTrade(false, token).ConfigureAwait(false);
            return PokeTradeResult.ExceptionInternal;
        }

        //trade was successful
        var received = await ReadPokemon(GetSlotOffset(0, 0), token);

        // Pokémon in b1s1 is same as the one they were supposed to receive (was never sent).
        if (SearchUtil.HashByDetails(received) == SearchUtil.HashByDetails(toSend) && received.Checksum == toSend.Checksum)
        {
            Log("User did not complete the trade.");
            TradeProgressChanged?.Invoke(0);

            await ExitTrade(false, token).ConfigureAwait(false);
            return PokeTradeResult.TrainerTooSlow;
        }

        // As long as we got rid of our inject in b1s1, assume the trade went through.
        Log("User completed the trade.");
        TradeProgressChanged?.Invoke(100);


        UpdateCountsAndExport(poke, received, toSend);
        TradeConcluded = true;
        poke.TradeFinished(this, received);

        // Still need to wait out the trade animation.
        await Task.Delay(10_000, token).ConfigureAwait(false);

        await ExitTrade(false, token).ConfigureAwait(false);
        return PokeTradeResult.Success;
    }

    private void UpdateCountsAndExport(PokeTradeDetail<PB7> poke, PB7 received, PB7 toSend)
    {
        TradeSuccessSignal.Raise(this); // a trade really happened: this Switch works
        var counts = TradeSettings;
        if (poke.Type == PokeTradeType.Random)
            counts.CountStatsSettings.AddCompletedDistribution();
        else if (poke.Type == PokeTradeType.Clone)
            counts.CountStatsSettings.AddCompletedClones();
        else
            counts.CountStatsSettings.AddCompletedTrade();

        if (DumpSetting.Dump && !string.IsNullOrEmpty(DumpSetting.DumpFolder))
        {
            var subfolder = poke.Type.ToString().ToLower();
            var service = poke.Notifier.GetType().ToString().ToLower();
            var tradedFolder = service.Contains("twitch") ? Path.Combine("traded", "twitch") : service.Contains("discord") ? Path.Combine("traded", "discord") : "traded";
            DumpPokemon(DumpSetting.DumpFolder, subfolder, received); // received by bot
            if (poke.Type is PokeTradeType.Specific or PokeTradeType.Clone)
                DumpPokemon(DumpSetting.DumpFolder, tradedFolder, toSend); // sent to partner
        }
    }

    private async Task<PokeTradeResult> ConfirmAndStartTrading(PokeTradeDetail<PB7> detail, int slot, CancellationToken token)
    {
        // We'll keep watching B1S1 for a change to indicate a trade started -> should try quitting at that point.
        var oldEC = await Connection.ReadBytesAsync((uint)GetSlotOffset(0, slot), 8, token).ConfigureAwait(false);
        Log("Confirming and initiating trade...");
        TradeProgressChanged?.Invoke(76);

        await Click(A, 3_000, token).ConfigureAwait(false);
        for (int i = 0; i < 10; i++)
        {
            if (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == Boxscreen || BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == menuscreen)
                return PokeTradeResult.TrainerLeft;
            await Click(A, 1_500, token).ConfigureAwait(false);
        }

        var tradeCounter = 0;
        Log("Checking for received Pokemon in Slot 1");
        TradeProgressChanged?.Invoke(85);

        while (true)
        {
            var newEC = await Connection.ReadBytesAsync((uint)GetSlotOffset(0, slot), 8, token).ConfigureAwait(false);
            if (!newEC.SequenceEqual(oldEC))
            {
                Log("Change detected in Slot 1");
                TradeProgressChanged?.Invoke(92);

                await Task.Delay(15_000, token).ConfigureAwait(false);
                return PokeTradeResult.Success;
            }

            tradeCounter++;

            if (tradeCounter >= Hub.Config.Trade.TradeConfiguration.TradeAnimationMaxDelaySeconds)
            {
                // If we don't detect a B1S1 change, the trade didn't go through in that time.
                Log("Did not detect a change in Slot 1.");
                TradeProgressChanged?.Invoke(0);

                await Click(B, 1_000, token).ConfigureAwait(false);
                return PokeTradeResult.TrainerTooSlow;
            }

            if (await IsOnOverworldStandard(token))
                return PokeTradeResult.TrainerLeft;
            await Task.Delay(1000, token);
        }
    }

    private async Task<PokeTradeResult> ProcessCloneTradeAsync(PokeTradeDetail<PB7> detail, SAV7b sav, CancellationToken token)
    {
        detail.SendNotification(this, "Highlight the Pokemon in your box You would like Cloned up to 4 at a time! You have 5 seconds between highlights to move to the next pokemon.(The first 5 starts now!). If you would like to less than 6 remain on the same pokemon until the trade begins.");
        await Task.Delay(10_000, token);
        var offereddatac = await SwitchConnection.ReadBytesAsync(OfferedPokemon, 0x104, token);
        var offeredpbmc = new PB7(offereddatac);
        List<PB7> clonelist = new();
        clonelist.Add(offeredpbmc);
        detail.SendNotification(this, $"You added {(Species)offeredpbmc.Species} to the clone list");

        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(5_000, token);
            var newoffereddata = await SwitchConnection.ReadBytesAsync(OfferedPokemon, 0x104, token);
            var newofferedpbm = new PB7(newoffereddata);
            if (clonelist.Any(z => SearchUtil.HashByDetails(z) == SearchUtil.HashByDetails(newofferedpbm)))
            {
                continue;
            }
            else
            {
                clonelist.Add(newofferedpbm);
                offeredpbmc = newofferedpbm;
                detail.SendNotification(this, $"You added {(Species)offeredpbmc.Species} to the clone list");
            }
        }

        var clonestring = new StringBuilder();
        foreach (var k in clonelist)
            clonestring.AppendLine($"{(Species)k.Species}");
        detail.SendNotification(this, clonestring.ToString());

        detail.SendNotification(this, "Exiting Trade to inject clones, please reconnect using the same link code.");

        await ExitTrade(false, token);
        foreach (var g in clonelist)
        {
            await WriteBoxPokemon(g, 0, clonelist.IndexOf(g), token);
            await Task.Delay(1000, token);
        }
        await Click(X, 2000, token).ConfigureAwait(false);
        Log("Opening Menu...");
        TradeProgressChanged?.Invoke(5);

        int menuTries = 0;
        while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) != menuscreen)
        {
            if (++menuTries > MaxMenuTries)
                return await RestartAfterStuckMenu(token).ConfigureAwait(false);
            await Click(B, 2000, token);
            await Click(X, 2000, token);
        }
        Log("Selecting Communicate...");
        TradeProgressChanged?.Invoke(11);

        await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
        await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
        int communicateTries = 0;
        while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == menuscreen || BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) == waitingtotradescreen)
        {
            if (++communicateTries > MaxMenuTries)
                return await RestartAfterStuckMenu(token).ConfigureAwait(false);
            await Click(A, 1000, token);
            if (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == savescreen || BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == savescreen2)
            {
                int backTries = 0;
                while (!await IsOnOverworldStandard(token))
                {
                    if (++backTries > MaxMenuTries * 2) // one press a second here, so allow twice as many
                        return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                    await Click(B, 1000, token);
                }
                await Click(X, 2000, token).ConfigureAwait(false);
                Log("Opening Menu...");
                TradeProgressChanged?.Invoke(5);

                menuTries = 0;
                while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 4, token), 0) != menuscreen)
                {
                    if (++menuTries > MaxMenuTries)
                        return await RestartAfterStuckMenu(token).ConfigureAwait(false);
                    await Click(B, 2000, token);
                    await Click(X, 2000, token);
                }
                Log("Selecting Communicate...");
                TradeProgressChanged?.Invoke(11);

                await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
                await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
            }
        }
        await Task.Delay(2000, token);
        Log("Selecting Faraway Connection...");
        TradeProgressChanged?.Invoke(16);


        await SetStick(SwitchStick.RIGHT, 0, -30000, 0, token).ConfigureAwait(false);
        await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
        await Click(A, 10000, token).ConfigureAwait(false);

        await Click(A, 1000, token).ConfigureAwait(false);
        await EnterLinkCodeLG(detail, token);
        detail.TradeSearching(this);
        Log($"Searching for user {detail.Trainer.TrainerName}");
        TradeProgressChanged?.Invoke(48);

        var btimeout = new Stopwatch();
        while (await LGIsinwaitingScreen(token))
        {
            await Task.Delay(100, token);
            if (btimeout.ElapsedMilliseconds >= 45_000)
            {
                TradeConcluded = true;
                detail.TradeCanceled(this, PokeTradeResult.NoTrainerFound);
                Log($"{detail.Trainer.TrainerName} not found");
                TradeProgressChanged?.Invoke(0);


                await ExitTrade(false, token);
                Hub.Config.Stream.EndEnterCode(this);
                return PokeTradeResult.NoTrainerFound;
            }
        }
        Log($"{detail.Trainer.TrainerName} Found");
        TradeProgressChanged?.Invoke(53);

        await Task.Delay(10000, token);
        var tradepartnersav = new SAV7b();
        var tradepartnersav2 = new SAV7b();
        var tpsarray = await SwitchConnection.ReadBytesAsync(TradePartnerData, 0x168, token);
        tpsarray.CopyTo(tradepartnersav.Blocks.Status.Data);
        var tpsarray2 = await SwitchConnection.ReadBytesAsync(TradePartnerData2, 0x168, token);
        tpsarray2.CopyTo(tradepartnersav2.Blocks.Status.Data);
        if (tradepartnersav.OT != sav.OT)
        {
            Log($"Found Link Trade Parter: {tradepartnersav.OT}, TID: {tradepartnersav.DisplayTID}, SID: {tradepartnersav.DisplaySID},Game: {tradepartnersav.Version}");
            TradeProgressChanged?.Invoke(60);
            detail.SendNotification(this, $"Found Link Trade Parter: {tradepartnersav.OT}, TID: {tradepartnersav.DisplayTID}, SID: {tradepartnersav.DisplaySID}, Game: {tradepartnersav.Version}");
        }
        if (tradepartnersav2.OT != sav.OT)
        {
            Log($"Found Link Trade Parter: {tradepartnersav2.OT}, TID: {tradepartnersav2.DisplayTID}, SID: {tradepartnersav2.DisplaySID}");
            TradeProgressChanged?.Invoke(60);
            detail.SendNotification(this, $"Found Link Trade Parter: {tradepartnersav2.OT}, TID: {tradepartnersav2.DisplayTID}, SID: {tradepartnersav2.DisplaySID}, Game: {tradepartnersav.Version}");
        }
        foreach (var t in clonelist)
        {
            for (int q = 0; q < clonelist.IndexOf(t); q++)
            {
                await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token);
                await SetStick(SwitchStick.RIGHT, 0, 0, 1000, token).ConfigureAwait(false);
            }
            while (BitConverter.ToUInt16(await SwitchConnection.ReadBytesMainAsync(ScreenOff, 2, token), 0) == Boxscreen)
            {
                await Click(A, 1000, token);
            }
            detail.SendNotification(this, $"Sending {(Species)t.Species}. You have 15 seconds to select your trade pokemon");
            Log("Waiting on trade screen...");
            TradeProgressChanged?.Invoke(70);


            await Task.Delay(10_000, token).ConfigureAwait(false);
            detail.SendNotification(this, "You have 5 seconds left to get to the trade screen to not break the trade");
            await Task.Delay(5_000, token);
            var tradeResult = await ConfirmAndStartTrading(detail, clonelist.IndexOf(t), token);
            if (tradeResult != PokeTradeResult.Success)
            {
                if (tradeResult == PokeTradeResult.TrainerLeft)
                    Log("Trade canceled because trainer left the trade.");
                TradeProgressChanged?.Invoke(0);

                await ExitTrade(false, token).ConfigureAwait(false);
                return tradeResult;
            }

            if (token.IsCancellationRequested)
            {
                await ExitTrade(false, token).ConfigureAwait(false);
                return PokeTradeResult.RoutineCancel;
            }
            ClonesSent = true;
            await Task.Delay(30_000, token);
        }
        TradeConcluded = true; // all clones were sent: a failed game restart below must not requeue this customer
        await ExitTrade(false, token);
        return PokeTradeResult.Success;
    }

    private async Task<PokeTradeResult> ProcessDumpTradeAsync(PokeTradeDetail<PB7> detail, CancellationToken token)
    {
        detail.SendNotification(this, "Highlight the Pokemon in your box, you have 30 seconds");
        var offereddata = await SwitchConnection.ReadBytesAsync(OfferedPokemon, 0x104, token);
        var offeredpbm = new PB7(offereddata);

        detail.SendNotification(this, offeredpbm, "Here is the pokemon you showed me.");

        var quicktime = new Stopwatch();
        quicktime.Restart();
        while (quicktime.ElapsedMilliseconds <= 30_000)
        {
            var newoffereddata = await SwitchConnection.ReadBytesAsync(OfferedPokemon, 0x104, token);
            var newofferedpbm = new PB7(newoffereddata);
            if (SearchUtil.HashByDetails(offeredpbm) != SearchUtil.HashByDetails(newofferedpbm))
            {
                detail.SendNotification(this, newofferedpbm, "Here is the pokemon you showed me.");

                offeredpbm = newofferedpbm;
            }
        }
        detail.SendNotification(this, "Time is up!");
        return PokeTradeResult.Success;
    }

    private async Task EnterLinkCodeLG(PokeTradeDetail<PB7> poke, CancellationToken token)
    {
        if (poke.LGPETradeCode == null || !poke.LGPETradeCode.Any())
        {
            poke.LGPETradeCode = new List<Pictocodes> { Pictocodes.Pikachu, Pictocodes.Pikachu, Pictocodes.Pikachu };
            Log($"Using default trade code: {string.Join(", ", poke.LGPETradeCode)}");

        }
        else
        {
            Log($"Entering trade code: {string.Join(", ", poke.LGPETradeCode)}");
            TradeProgressChanged?.Invoke(22);

        }

        Hub.Config.Stream.StartEnterCode(this);
        var codePosition = 1;
        foreach (Pictocodes pc in poke.LGPETradeCode)
        {
            Log($"Entering pictogram {codePosition}/3: {pc}");
            TradeProgressChanged?.Invoke(38);


            if ((int)pc > 4)
            {
                await SetStick(SwitchStick.RIGHT, 0, -30000, 0, token).ConfigureAwait(false);
                await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
            }
            if ((int)pc <= 4)
            {
                for (int i = (int)pc; i > 0; i--)
                {
                    await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
                    await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            else
            {
                for (int i = (int)pc - 5; i > 0; i--)
                {
                    await SetStick(SwitchStick.RIGHT, 30000, 0, 0, token).ConfigureAwait(false);
                    await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            await Click(A, 200, token).ConfigureAwait(false);
            await Task.Delay(500, token).ConfigureAwait(false);
            if ((int)pc <= 4)
            {
                for (int i = (int)pc; i > 0; i--)
                {
                    await SetStick(SwitchStick.RIGHT, -30000, 0, 0, token).ConfigureAwait(false);
                    await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            else
            {
                for (int i = (int)pc - 5; i > 0; i--)
                {
                    await SetStick(SwitchStick.RIGHT, -30000, 0, 0, token).ConfigureAwait(false);
                    await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            if ((int)pc > 4)
            {
                await SetStick(SwitchStick.RIGHT, 0, 30000, 0, token).ConfigureAwait(false);
                await SetStick(SwitchStick.RIGHT, 0, 0, 0, token).ConfigureAwait(false);
            }
            codePosition++;
        }
        Log("Finished entering trade code");
        TradeProgressChanged?.Invoke(43);

    }

    private void UpdateBarrier(bool shouldWait)
    {
        if (ShouldWaitAtBarrier == shouldWait)
            return; // no change required

        ShouldWaitAtBarrier = shouldWait;
        if (shouldWait)
        {
            Hub.BotSync.Barrier.AddParticipant();
            Log($"Joined the Barrier. Count: {Hub.BotSync.Barrier.ParticipantCount}");
        }
        else
        {
            Hub.BotSync.Barrier.RemoveParticipant();
            Log($"Left the Barrier. Count: {Hub.BotSync.Barrier.ParticipantCount}");
        }
    }

    private async Task ExitTrade(bool unexpected, CancellationToken token)
    {
        if (unexpected)
            Log("Unexpected behavior, recovering position.");


        // Track number of attempts to exit to overworld
        int attempts = 0;
        const int MAX_ATTEMPTS = 3; // After this many attempts, restart the game

        while (!await IsOnOverworldStandard(token))
        {
            attempts++;
            Log($"Exit attempt #{attempts}");

            // Check if we've exceeded max attempts
            if (attempts > MAX_ATTEMPTS)
            {
                Log("Failed to return to overworld after multiple attempts. Restarting game...");
                TradeProgressChanged?.Invoke(0);

                await RestartGameLGPE(Hub.Config, token).ConfigureAwait(false);
                SeenConnectionDrops = SwitchConnection.ConnectionDrops; // the game was just reopened, earlier drops don't matter
                return;
            }

            // Basic exit sequence
            // Press B to bring up the exit screen
            await Click(B, 1_000, token).ConfigureAwait(false);
            await Click(B, 1_000, token).ConfigureAwait(false);
            await Task.Delay(6_000, token);
            Log("Exiting the trade...");
            await Click(B, 1_000, token).ConfigureAwait(false);

            // Press A to confirm the exit
            Log("Pressing A to exit...");
            await Click(A, 1_000, token).ConfigureAwait(false);

            // Wait for the exit animation/transition
            await Task.Delay(10_000, token);

            Log("Pressing B to back all the way out.");
            await Click(B, 1_000, token).ConfigureAwait(false);
            await Click(B, 1_000, token).ConfigureAwait(false);
            await Click(B, 1_000, token).ConfigureAwait(false);
            if (await IsOnOverworldStandard(token))
            {
                Log("Successfully on overworld.");
                return;
            }
            await Task.Delay(2_000, token);
        }

        Log("Successfully returned to overworld.");
    }

    private Task<PB7?> ApplyAutoOT(PB7 toSend, ulong trainerID)
    {
        var tradeCodeStorage = new TradeCodeStorage();
        var tradeDetails = tradeCodeStorage.GetTradeDetails(trainerID);
        if (tradeDetails != null)
        {
            var cln = toSend.Clone();
#pragma warning disable CS8601 // Possible null reference assignment.
            cln.OriginalTrainerName = tradeDetails.OT;
#pragma warning restore CS8601 // Possible null reference assignment.
            cln.SetDisplayTID((uint)tradeDetails.TID);
            cln.SetDisplaySID((uint)tradeDetails.SID);

            // Only override language if Pokemon has default/config language
            // If user explicitly requested a different language, preserve it
            var configLanguage = (int)Hub.Config.Legality.GenerateLanguage;
            if (tradeDetails.Language.HasValue && tradeDetails.Language.Value >= 1 && tradeDetails.Language.Value <= 12)
            {
                // Use cached trade partner's language if available and valid
                if (toSend.Language != configLanguage && toSend.Language >= 1 && toSend.Language <= 12)
                {
                    cln.Language = toSend.Language; // Preserve explicitly requested language
                }
                else
                {
                    cln.Language = tradeDetails.Language.Value; // Use cached language
                }
            }
            else if (toSend.Language != configLanguage && toSend.Language >= 1 && toSend.Language <= 12)
            {
                cln.Language = toSend.Language; // Preserve explicitly requested language
            }
            else
            {
                cln.Language = (int)LanguageID.English; // Default to English
            }

            ClearOTTrash(cln, tradeDetails);

            if (!toSend.IsNicknamed)
                cln.ClearNickname();

            if (toSend.IsShiny)
                cln.PID = (uint)((cln.TID16 ^ cln.SID16 ^ (cln.PID & 0xFFFF) ^ toSend.ShinyXor) << 16) | (cln.PID & 0xFFFF);

            if (!toSend.ChecksumValid)
                cln.RefreshChecksum();

            var tradelgpe = new LegalityAnalysis(cln);
            if (tradelgpe.Valid)
            {
                Log("Pokemon is valid, applying AutoOT.");
                return Task.FromResult<PB7?>(cln);
            }
            else
            {
                Log("Pokemon not valid, not applying AutoOT.");
                Log(tradelgpe.Report());
                return Task.FromResult<PB7?>(null);
            }
        }
        else
        {
            Log("Trade details not found for the given trainer OT.");
            return Task.FromResult<PB7?>(null);
        }
    }

    private static void ClearOTTrash(PB7 pokemon, TradeCodeStorage.TradeCodeDetails? tradeDetails)
    {
        if (tradeDetails?.OT == null)
        {
            LogUtil.LogInfo("AutoOT", "Trade details or OT is null. Skipping ClearOTTrash.");
            return;
        }
        Span<byte> trash = pokemon.OriginalTrainerTrash;
        trash.Clear();
        string name = tradeDetails.OT;
        int maxLength = trash.Length / 2;
        int actualLength = Math.Min(name.Length, maxLength);
        for (int i = 0; i < actualLength; i++)
        {
            char value = name[i];
            trash[i * 2] = (byte)value;
            trash[(i * 2) + 1] = (byte)(value >> 8);
        }
        if (actualLength < maxLength)
        {
            trash[actualLength * 2] = 0x00;
            trash[(actualLength * 2) + 1] = 0x00;
        }
    }
}
