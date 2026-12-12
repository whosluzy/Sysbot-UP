using System;

namespace SysBot.Pokemon;

/// <summary>
/// Raised by every game's trade bot each time a trade really happened (Discord, website or any other source), with the
/// trade bot that traded. The store bridge uses it to start that Switch's count of missed customers over.
/// </summary>
public static class TradeSuccessSignal
{
    public static event Action<PokeRoutineExecutorBase>? Succeeded;

    public static void Raise(PokeRoutineExecutorBase bot)
    {
        try
        {
            Succeeded?.Invoke(bot);
        }
        catch
        {
            // A listener's problem must never break a finished trade.
        }
    }
}
