using System.Collections.Generic;

namespace SysBot.Pokemon.Store;

/// <summary>A paid order handed to the bot by the store's /api/bot/claim endpoint.</summary>
public sealed class StoreOrder
{
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Identifies this attempt; echoed in every event so the store ignores events from older attempts.</summary>
    public string Attempt { get; set; } = string.Empty;

    public string CustomerId { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>8-digit Link Trade code shown to the customer on the order page.</summary>
    public int TradeCode { get; set; }

    /// <summary>The Pokémon to hand over, as Showdown sets stored on the product (customers never type these).</summary>
    public List<string> Sets { get; set; } = [];

    /// <summary>The owner's admin order or one of the store's test robots' orders: nobody may come to the Switch for it,
    /// so its "couldn't find you" never counts toward rebooting the Switch (older stores don't send it: false).</summary>
    public bool Test { get; set; }
}

/// <summary>A product from /api/bot/catalog.</summary>
public sealed class StoreCatalogItem
{
    public string Slug { get; set; } = string.Empty;
    public List<string> Sets { get; set; } = [];
}

/// <summary>Whether the bot could build a product, posted to /api/bot/catalog/validation.</summary>
public sealed class StoreValidationResult
{
    public string Slug { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string? Reason { get; set; }
}

/// <summary>A progress update the bot posts back to /api/bot/orders/{id}/events.</summary>
public sealed class StoreOrderEvent
{
    /// <summary>queued | position | trading | searching | progress | done | canceled | failed | requeue | released | info</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The claim attempt this event belongs to.</summary>
    public string? Attempt { get; set; }

    /// <summary>done / canceled / failed / requeue / released: must reach the store even across bot restarts (a lost "requeue"
    /// would leave the customer "in line" with no bot holding the order).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFinal => Status is "done" or "canceled" or "failed" or "requeue" or "released";
    public string Message { get; set; } = string.Empty;
    public int? Position { get; set; }
    public double? EtaMinutes { get; set; }
    public string? BotName { get; set; }
    public int? Delivered { get; set; }
    public int? Total { get; set; }
}

/// <summary>
/// How busy this bot is, sent with every claim so the store can hand each order to the bot that will start it soonest
/// (several bots, on one or more PCs, can serve the same game).
/// </summary>
public sealed class StoreLoad
{
    /// <summary>Trade routines (one per Switch) running and not paused.</summary>
    public int Slots { get; set; }

    /// <summary>Of those, how many are in a trade right now (Discord or store).</summary>
    public int Busy { get; set; }

    /// <summary>Trades a new store order would wait behind in this bot's queue (paying customers skip part of the
    /// free Discord users, per Queues > Favoritism).</summary>
    public int Ahead { get; set; }

    /// <summary>Everyone waiting in the queue (Discord + store), not counting trades in progress.</summary>
    public int Waiting { get; set; }

    /// <summary>Store orders this bot holds that haven't started trading yet.</summary>
    public int StoreWaiting { get; set; }

    public int PollSeconds { get; set; }
}

/// <summary>Reply to /api/bot/claim from stores that understand <see cref="StoreLoad"/> (protocol 2).</summary>
public sealed class StoreClaimReply
{
    /// <summary>The order to trade, or null.</summary>
    public StoreOrder? Order { get; set; }

    /// <summary>Waiting orders the store wants back because another bot can start them sooner. The bot gives back the
    /// ones that haven't started and reports "released"; one already trading just finishes here.</summary>
    public List<StoreRelease> Release { get; set; } = [];

    /// <summary>Staff paused this bot on the website: it finishes what it holds but gets no new orders.</summary>
    public bool Paused { get; set; }
}

public sealed class StoreRelease
{
    public string OrderId { get; set; } = string.Empty;
    public string? Attempt { get; set; }
}
