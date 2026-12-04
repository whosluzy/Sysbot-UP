using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Outbound-only HTTP client for the store website. Every call carries the shared bot API key.
/// </summary>
public sealed class StoreApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly StoreSettings _settings;

    /// <summary>Which bot is talking (setting InstanceName, defaults to the PC name).</summary>
    public string Instance { get; }

    /// <summary>Random per process start; lets the store tell a restarted bot from the one that claimed an order.</summary>
    public string Session { get; } = Guid.NewGuid().ToString("N");

    public StoreApiClient(StoreSettings settings, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PokedexMasterBot-Store/1.0");
        Instance = string.IsNullOrWhiteSpace(settings.InstanceName) ? DefaultInstanceName() : settings.InstanceName.Trim();
    }

    /// <summary>
    /// "PC name/bot folder", e.g. "GAMINGPC/PokedexMasterBot-SV". Two bot programs on one PC live in different folders,
    /// so they never share a name (the store tells bots apart by name and would mix up their orders otherwise).
    /// </summary>
    public static string DefaultInstanceName()
    {
        var folder = string.Empty;
        try
        {
            folder = new System.IO.DirectoryInfo(AppContext.BaseDirectory.TrimEnd('\\', '/')).Name;
        }
        catch (Exception)
        {
            /* keep just the PC name */
        }
        var name = string.IsNullOrWhiteSpace(folder) ? Environment.MachineName : $"{Environment.MachineName}/{folder}";
        return name.Length > 64 ? name[..64] : name;
    }

    private HttpRequestMessage Build(HttpMethod method, string path, object? body = null)
    {
        var msg = new HttpRequestMessage(method, _settings.StoreUrl.TrimEnd('/') + path);
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
        if (body != null)
            msg.Content = JsonContent.Create(body, options: Json);
        return msg;
    }

    private static void ThrowIfUnauthorized(HttpResponseMessage res)
    {
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("Store rejected the API key (401). Check Store > ApiKey matches BOT_API_KEY on the website.");
    }

    /// <summary>
    /// Tells the store this bot just started. Orders a previous run of this bot had picked up (and lost on restart)
    /// go back in line. Returns how many were put back.
    /// </summary>
    public async Task<int> HelloAsync(string pkType, CancellationToken token)
    {
        using var req = Build(HttpMethod.Post, "/api/bot/hello", new { pkType, instance = Instance, session = Session });
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<HelloResponse>(Json, token).ConfigureAwait(false);
        return body?.Requeued ?? 0;
    }

    private sealed class HelloResponse
    {
        public int Requeued { get; set; }
    }

    /// <summary>
    /// Claims the next order for this game whose customer pressed "I'm ready to trade", or returns null when there is
    /// nothing to do. canSingle/canBatch tell the store which kinds of trade this bot's routines can take right now.
    /// </summary>
    public async Task<StoreOrder?> ClaimNextAsync(string pkType, bool canSingle, bool canBatch, CancellationToken token)
        => (await ClaimAsync(pkType, canSingle, canBatch, null, token).ConfigureAwait(false)).Order;

    /// <summary>Protocol version sent with claims. 2 = the bot reports its load and understands release requests.</summary>
    public const int Protocol = 2;

    /// <summary>
    /// Claim with this bot's load, so a store with several bots for the same game hands each order to the bot that
    /// will start it soonest. Also returns waiting orders the store wants back (another bot is free sooner).
    /// Works with older stores too: they answer with a bare order (or 204) and never ask for anything back.
    /// </summary>
    public async Task<StoreClaimReply> ClaimAsync(string pkType, bool canSingle, bool canBatch, StoreLoad? load, CancellationToken token)
    {
        var body = load == null
            ? (object)new { pkType, instance = Instance, session = Session, canSingle, canBatch }
            : new { pkType, instance = Instance, session = Session, canSingle, canBatch, protocol = Protocol, version = BotVersion, load };
        using var req = Build(HttpMethod.Post, "/api/bot/claim", body);
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NoContent)
            return new StoreClaimReply();
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        return ParseClaimReply(text);
    }

    /// <summary>Accepts both reply shapes: protocol 2 (<c>{ order, release, paused }</c>) and a bare order.</summary>
    public static StoreClaimReply ParseClaimReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new StoreClaimReply();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new StoreClaimReply();
        if (doc.RootElement.TryGetProperty("orderId", out _))
            return new StoreClaimReply { Order = doc.RootElement.Deserialize<StoreOrder>(Json) };
        return doc.RootElement.Deserialize<StoreClaimReply>(Json) ?? new StoreClaimReply();
    }

    /// <summary>This bot's version, shown to staff on the website's Bots page.</summary>
    public static string BotVersion => SysBot.Pokemon.Helpers.TradeBot.Version;

    /// <summary>Downloads the store's products for this game so the bot can test-build them.</summary>
    public async Task<List<StoreCatalogItem>> GetCatalogAsync(string pkType, CancellationToken token)
    {
        using var req = Build(HttpMethod.Get, $"/api/bot/catalog?pkType={Uri.EscapeDataString(pkType)}");
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<List<StoreCatalogItem>>(Json, token).ConfigureAwait(false) ?? [];
    }

    /// <summary>Reports which products the bot can build; failing ones become unbuyable on the site.</summary>
    public async Task PostValidationAsync(List<StoreValidationResult> results, CancellationToken token)
    {
        using var req = Build(HttpMethod.Post, "/api/bot/catalog/validation", results);
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Paid custom orders ("Build your own") the store wants checked before the customer gets ready to trade.
    /// Uses the catalog item shape: Slug carries the order id. Empty on stores without this endpoint.
    /// </summary>
    public async Task<List<StoreCatalogItem>> GetOrdersToVerifyAsync(string pkType, CancellationToken token)
    {
        using var req = Build(HttpMethod.Get, $"/api/bot/verify?pkType={Uri.EscapeDataString(pkType)}");
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            return [];
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<List<StoreCatalogItem>>(Json, token).ConfigureAwait(false) ?? [];
    }

    /// <summary>Reports whether each checked order can be built; the store refunds the ones that can't.</summary>
    public async Task PostVerifyAsync(List<StoreValidationResult> results, CancellationToken token)
    {
        using var req = Build(HttpMethod.Post, "/api/bot/verify", results);
        using var res = await _http.SendAsync(req, token).ConfigureAwait(false);
        ThrowIfUnauthorized(res);
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Raised when the store answers an update with "revoked": that attempt was taken back on the website (refund,
    /// pause, support action, or the customer started a new attempt). Arguments: order id, attempt id.
    /// </summary>
    public static event Action<string, string?>? Revoked;

    private sealed class EventReply
    {
        public bool Revoked { get; set; }
    }

    /// <summary>
    /// Posts a progress event. Returns false on a failure worth retrying (network error, 5xx, 429).
    /// A 4xx (e.g. unknown order) is not retried.
    /// </summary>
    public async Task<bool> SendEventAsync(string orderId, StoreOrderEvent ev)
    {
        using var req = Build(HttpMethod.Post, $"/api/bot/orders/{Uri.EscapeDataString(orderId)}/events", ev);
        using var res = await _http.SendAsync(req).ConfigureAwait(false);
        var code = (int)res.StatusCode;
        if (res.IsSuccessStatusCode)
        {
            try
            {
                var reply = await res.Content.ReadFromJsonAsync<EventReply>(Json).ConfigureAwait(false);
                if (reply?.Revoked == true)
                    Revoked?.Invoke(orderId, ev.Attempt);
            }
            catch (Exception)
            {
                /* older store versions answer without a body we understand; nothing to do */
            }
            return true;
        }
        // Worth retrying: rate limit, server errors, timeouts, and auth errors (e.g. key being rotated on the site).
        if (code is 401 or 403 or 408 or 429 || code >= 500)
            return false;
        SysBot.Base.LogUtil.LogError($"Store refused event '{ev.Status}' for order {orderId} ({code}).", "WebTradeNotifier");
        return true; // don't retry client errors
    }
}
