# SysBot.Pokemon.Store: web store bridge

This connects PokedexMasterBot to the Pokedex Masters web store (separate repo: `pokedex-store`). Customers buy on the website and press **I'm ready to trade** on their order page when they're at their Switch. Only then does the bot pick the order up and trade it, through the **same trade queue Discord uses**.

The bot only makes **outbound** HTTPS requests to the store, so no ports are opened on the bot PC. This is the same pattern GitHub uses for self-hosted runners: the worker asks the server for jobs, holds them on a lease, and reports back.

## Setup

In the bot's settings, open **Integration > Store**:

| Setting | What it does |
|---|---|
| `EnableStore` | Turns the bridge on (off by default). |
| `StoreUrl` | The store's address, e.g. `https://store.example.com`. Must be `https`, except `http://localhost` for testing. |
| `ApiKey` | Must match `BOT_API_KEY` on the website. Keep it secret. |
| `InstanceName` | This bot's name on the website's Bots page. Empty = `PC name/bot folder`, so two bot programs on one PC never share a name. Every bot program needs its own name; keep it the same between restarts. |
| `PollSeconds` | How often the bot asks for new orders (2–60, default 5). |
| `MaxQueuedBeforePause` | Stop taking store orders while the queue holds this many users (0 = only the normal queue limit). |
| `PriorityForStoreOrders` | Paying store customers get the same queue boost as Favored Roles on Discord (default on). How far ahead they go is set under Queues > Favoritism, and free users are never starved. |
| `HungTradeMinutes` | If a trade bot starts a store order and then reports nothing for this long, the order is released so the customer can press ready again (default 20, minimum 5). Some trade-bot failure paths end a trade without reporting it; this keeps those customers from being stuck. |

Other settings that matter for store orders (the bridge logs a warning if they're wrong):

- **Trade bots must run the FlexTrade routine.** Single Pokémon are queued as LinkTrade and bundles as Batch; only FlexTrade takes both. The bot tells the store which kinds it can take, so the store never hands it an order no trade bot would pick up.
- Bundles and carts (up to 6 Pokémon) ignore the Discord batch settings (**AllowBatchTrades**, **MaxPkmsPerTrade**): website orders are paid, like premium. The bot only needs a Batch- or Flex-capable trade routine running.
- **Store customers are premium: no limits.** The Discord free-member limit (`FreeTradeWaitMinutes`) never applies to store orders (they don't go through `QueueHelper.EnforceCooldown` and aren't recorded by `TradeCooldownTracker`), and **Trade Abuse > Trade Cooldown** skips store orders (`PokeRoutineExecutor`, store IDs have the top 4 bits set), so you can keep both on for Discord.

Each bot only claims orders for its own game. You can run as many bots per game as you like, on one PC or several (see below).

## Several bots for the same game

Every check-in carries the bot's load (protocol 2): Switches running (`Slots`), how many are mid-trade (`Busy`), and how many trades a new store order would wait behind (`Ahead`: favored entries plus the free Discord users a paying customer doesn't skip under Queues > Favoritism). The website plans each ready order onto the bot that will start it soonest (`src/lib/dispatch.ts` in the store repo):

- A free Switch with nobody ahead wins. Otherwise the bot with the least work ahead (trades in progress count half) per Switch, using each bot's own measured trade time.
- A bot holds at most one not-started store order per Switch. The rest wait on the website, where whichever bot frees up first can take them. One bot never hoards the line.
- **Hand-off.** A bot that is idle with nothing to do makes the website ask a busier bot for a waiting order it hasn't started. The claim reply then lists it under `release`. The busy bot only gives it back if it can still take it out of a routine queue (proof that no trade bot picked it up), and reports `released`. The order goes back in line keeping its place and code, and the idle bot takes it on its next poll. A trade that already started just finishes where it is.
- **Pause.** Staff can pause a bot on the website's Bots page (`/admin/bots`). It gets no new store orders (the reply says `paused`, logged once), its waiting store orders move to the other bots, and Discord is unaffected.
- **Bot gone.** A bot that stops checking in for 3 minutes loses its not-started orders to the other bots. If it comes back, its updates for those orders are answered `revoked` and it drops them. A trade it had started is marked missed after 15 minutes so the customer can press ready again; a late "done" still wins.
- **The bot always checks in**, even when it can't take orders (trade bots stopped, queue closed or full; then it reports 0 Switches and the website doesn't count it as online for customers). A bot that went quiet loses its orders. So does one that reports 0 Switches with nothing trading for 3 minutes (or 0 Switches for 10 minutes): the website asks for its waiting orders back, because nobody serves that queue, and the customers keep their place in line.
- **Lost connection.** If the bot can't reach the store for 2 minutes, it gives back its waiting store orders itself (only ones it can still take out of a routine queue) before the store would move them at 3 minutes. So the same order is never traded by two bots. Trades already running continue. The catalog test-build runs beside the poll loop so it never delays check-ins.
- **Restarts and duplicate names.** On start-up (`hello`) the old session's not-started orders go back in line and a trade that was running is marked missed. If the old session checked in moments ago (it could be a second program with the same name), nothing moves until the new session has been steady for 30 seconds without the old one showing up again. Two programs alternating under one name are flagged on the Bots page and their orders are never moved automatically.
- **Hand-backs are safe.** A revoke or release only drops a trade if it can still be taken out of a routine queue, under one lock shared with re-claims. A trade a trade bot already dequeued always finishes and reports "done".
- **Automatic reboot.** A Switch whose trade bot couldn't find the same website customer `RebootAfterSameCustomerMisses` times within 12 hours with no successful trade on that Switch in between (default 5; any successful trade, Discord or website, starts its counts over) is rebooted with its own panel buttons: Idle (it finishes the trade it is on and takes no new one), then Stop, the REBOOT button's 3.5-second pause, and Reboot (the game closes and reopens, then the bot trades again). Only that Switch reboots. Discord trades and the store's admin and test orders (`test: true` in the claim) never count. It catches a Switch stuck in offline mode that keeps "searching" and never meets anyone. The same reboot also happens after `RebootAfterMissesInARow` website misses in a row on that Switch, whoever the customers were, with no successful trade in between (default 6, 0 = never). At the same count the website sends that customer to another bot of the game when one is online (otherwise this program's other Switches, or the rebooted one, take them). Separately, the Scarlet & Violet trade bot restarts the game before the next trade when a trade ends with a bot-side error (`ExceptionInternal` or any `Recover...` result), for Discord and website trades alike. The other games do not.
- Older bridges (no load report) keep working next to new ones. They take what they're given and can't hand orders back, and the Bots page flags them.

## What happens

1. **Start-up (`/api/bot/hello`).** The bot's queue lives in memory. Orders a previous run of this bot had picked up go back in line automatically, with the same trade code and the customer's original place.
2. **Catalog check (`/api/bot/catalog`), on start and every 6 hours.** Every product is test-built. Any product that can't be made exactly as listed is hidden from sale on the website. "Exactly as listed" means legal, with the promised shiny, nature, level, form, Tera type, ball, ability, Alpha, egg, gender, held item and moves. Look for `WebTrade` lines in the log.
3. **Custom-build check (`/api/bot/verify`), every poll.** Paid "Build your own" orders (the customer picked species, shiny, level, gender, ball, moves, held item, nature, ability, Tera...) are test-built right away with the same `StorePokemonBuilder` used for trading. Nothing is traded. The result goes back to the site, which refunds a combination that can't be made before the customer goes to their Switch. Each poll builds for up to 20 seconds (always at least one order); the rest wait for the next poll, so slow builds never hold up the check-in. Store builds (catalog check, order checks, claims) run one at a time. Stores without this endpoint answer 404 and the step is skipped.
4. **Claiming orders (`/api/bot/claim`).** Only orders whose customer pressed **I'm ready** are handed out, oldest ready first. The bot only asks while the queue is open, not full, and the trade bots are ready, and it says which kinds of trade (single / bundle) its trade bots can take. Each order is built with `StorePokemonBuilder`, which runs the normal `AutoLegalityWrapper` path unchanged. It is then queued as a `LinkTrade`, or as a `Batch` for bundles.
5. **Progress (`/api/bot/orders/{id}/events`).** `StoreTradeNotifier` reports queued, position, trading, progress, done and canceled. Every update carries the claim's attempt id, so the store ignores updates from older attempts. `StoreEventSender` delivers them in order and retries while the site is unreachable. Final updates (done, canceled, failed) are saved to `store-pending-events.json` next to the bot until the store accepts them. They are re-sent after a restart, before the start-up step, and retried in their own lane so they never block other orders.
6. **Safety nets.**
   - An order that disappears from the queue without finishing (for example, the queue was cleared) is marked missed after 20 seconds, and the customer can press ready again. A trade that a trade bot is still processing never counts as missing. A trade that already started only counts as missing after 3 minutes without a word from its trade bot: a Switch that starts up clears every trade's in-progress flag in its program, so a trade running on another Switch can look gone for a moment. If it finishes anyway, "done" still wins.
   - A trade that a trade bot started and then went silent on for `HungTradeMinutes` is released from the queue lists and marked missed, so the customer isn't stuck on "Trading now" and their next order isn't blocked.
   - A trade that a trade bot started, then put back in the queue after an error on its side, is marked missed after 3 minutes without a word if no trade bot is running to retry it (for example, its Switch stayed unreachable), so the customer can press ready again without waiting for `HungTradeMinutes`. It is only marked missed if it was still sitting in the queue; while any trade bot is running, the retry is left to it.
   - Once an order is finished, later callbacks from a trade bot are ignored, and the delivered count never goes down (even if a trade bot restarts a bundle after an error).
   - The bridge only takes orders while a trade bot is actually running (not stopped or paused) and the queue is open. When the queue is full it still checks in (`canSingle = canBatch = false`), so the website keeps showing the bot online.
   - Every waiting order's place is re-sent at least every 3 minutes. If the website answers `revoked` (refund, support action, or the customer started a new attempt), the bridge drops that trade from the queue unless it has already started.
   - The bot remembers orders it delivered (24 h). If the website hands one out again before it heard "done", the bridge repeats "done" instead of trading it twice.
   - If the store hands out an order this bot still has queued, the bot keeps the existing trade instead of queueing it twice.
   - Store customers get queue user IDs with the top 4 bits set, so they can never collide with Discord user IDs.
   - Trade-routine fixes that protect store orders (Dec 2026, approved by the owner): a Legends Z-A single trade that ends with "no trainer found" always reports "canceled" (it used to hang until the watchdog); a bundle the bot re-queues after a failure only resends the Pokémon not yet delivered (`PokeTradeDetail.BatchDelivered` / `TrimDeliveredForRetry`, all games); a BDSP trade that finished but couldn't leave the Union Room is no longer re-queued (it was traded twice).

## Files

| File | Purpose |
|---|---|
| `StoreBridge.cs` | Poll loop, claiming, queueing, position updates, lost and hung trade detection, settings warnings |
| `StoreBridgeRegistry.cs` | One bridge per process: switching the game mode in the bot stops the old bridge (its waiting orders go back in line) and starts one for the new game |
| `StorePokemonBuilder.cs` | Showdown set to a legal Pokémon, rejecting anything that isn't exactly what was sold |
| `StoreTradeNotifier.cs` | `IPokeTradeNotifier` that reports to the website |
| `StoreEventSender.cs` | Ordered, retrying event delivery |
| `StoreApiClient.cs` | HTTP calls (bearer key, 15 s timeout) |

Tests: `SysBot.Tests/StoreTests.cs`. To check the website's whole catalog against this code, run `npm run catalog:check` in the store repo. `SysBot.Tests/StoreBuilderExport.cs` writes the legality data for the store's "Build your own" page (see the comment at the top of that file).
