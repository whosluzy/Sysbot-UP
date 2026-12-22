using System.ComponentModel;

namespace SysBot.Pokemon;

/// <summary>
/// Settings for the web store bridge: the bot pulls paid orders from the store website and trades them.
/// The bot only makes outbound requests, so no ports need to be opened.
/// </summary>
public sealed class StoreSettings
{
    private const string Store = nameof(Store);

    [Category(Store), Description("Pull paid orders from the web store and trade them. Off by default.")]
    public bool EnableStore { get; set; }

    [Category(Store), Description("Base URL of the store website, e.g. https://store.example.com (no trailing slash). For testing, http://localhost:3000 or the website PC's home-network address, e.g. http://192.168.1.50:3000.")]
    public string StoreUrl { get; set; } = "http://localhost:3000";

    [Category(Store), Description("Secret shared with the store (BOT_API_KEY in the website's .env). Keep this private.")]
    public string ApiKey { get; set; } = string.Empty;

    [Category(Store), Description("Name of this bot on the store's Bots page (empty = PC name/bot folder). Every bot program must have its own name; keep it the same between restarts.")]
    public string InstanceName { get; set; } = string.Empty;

    [Category(Store), Description("How often (seconds) the bot asks the store for new paid orders.")]
    public int PollSeconds { get; set; } = 5;

    [Category(Store), Description("Do not take new store orders while the trade queue already holds this many users (0 = no limit besides the queue maximum).")]
    public int MaxQueuedBeforePause { get; set; } = 0;

    [Category(Store), Description("Give paying store customers the same queue boost as Favored Roles on Discord (Queues > Favoritism decides how far ahead they go).")]
    public bool PriorityForStoreOrders { get; set; } = true;

    [Category(Store), Description("If a trade bot starts a store order and then says nothing for this many minutes, the order is released so the customer can try again (minimum 5).")]
    public int HungTradeMinutes { get; set; } = 20;

    [Category(Store), Description("Reboot a Switch (the same as its Reboot button: the game closes and reopens, then the bot trades again) once its trade bot couldn't find the SAME website customer this many times in Link Trade within 12 hours, with no successful trade (Discord or website) on that Switch in between. Only that Switch reboots, after its current trade; the website sends that customer to another bot of the game when one is online. Discord, admin and test orders don't count. 0 = never.")]
    public int RebootAfterSameCustomerMisses { get; set; } = 5;

    [Category(Store), Description("Also reboot a Switch (the same way, after its current trade) once its trade bot couldn't find website customers this many times in a row within 12 hours, whoever they were, with no successful trade (Discord or website) on that Switch in between. Catches a Switch that went offline while every customer is missed only once. Discord, admin and test orders don't count. 0 = never.")]
    public int RebootAfterMissesInARow { get; set; } = 6;
}
