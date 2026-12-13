namespace SysBot.Pokemon;

public enum PokeTradeResult
{
    Success,

    // Trade Partner Failures
    NoTrainerFound,

    TrainerTooSlow,

    TrainerLeft,

    TrainerOfferCanceledQuick,

    TrainerRequestBad,

    IllegalTrade,

    SuspiciousActivity,

    UserCanceled,

    // Recovery -- General Bot Failures
    // Anything below here should be retried once if possible.
    RoutineCancel,

    ExceptionConnection,

    ExceptionInternal,

    RecoverStart,

    RecoverPostLinkCode,

    RecoverOpenBox,

    RecoverReturnOverworld,

    RecoverEnterUnionRoom,

    TradeEvolveNotAllowed,
}

public static class PokeTradeResultExtensions
{
    public static bool ShouldAttemptRetry(this PokeTradeResult t) => t >= PokeTradeResult.RoutineCancel;

    /// <summary>
    /// The bot itself went wrong in this trade (not the trainer): an internal error or a "Recover..." failure. The game
    /// is restarted before the next trade so a stuck screen or a broken connection doesn't ruin the trades after it.
    /// Not for RoutineCancel (the owner stopped the bot) or ExceptionConnection (the Switch connection is gone; the
    /// program's own reconnect handles that).
    /// Only the Scarlet &amp; Violet trade bot uses this; the other games don't restart after these results.
    /// </summary>
    public static bool ShouldRestartGame(this PokeTradeResult t) => t is PokeTradeResult.ExceptionInternal
        or PokeTradeResult.RecoverStart or PokeTradeResult.RecoverPostLinkCode or PokeTradeResult.RecoverOpenBox
        or PokeTradeResult.RecoverReturnOverworld or PokeTradeResult.RecoverEnterUnionRoom;
}
