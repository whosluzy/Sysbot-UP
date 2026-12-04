using PKHeX.Core;
using SysBot.Pokemon;
using SysBot.Pokemon.Store;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace SysBot.Tests;

/// <summary>
/// Exports, per game, every Pokémon the store's "Build your own" page may offer and which options the bot can
/// really build for it (shiny, chosen nature, Tera type, Alpha, egg, each ability), using the bot's own
/// StorePokemonBuilder. Writes one JSON per game. Skipped unless STORE_BUILDER_OUT is set.
///
///   $env:STORE_BUILDER_OUT = "C:\Users\victo\pokedex-store\src\data\builder"
///   $env:STORE_BUILDER_GAMES = "SV,PLZA"   # optional, default all
///   $env:STORE_BUILDER_LIMIT = "20"        # optional, first N entries per game (timing runs)
///   $env:STORE_BUILDER_SPECIES = "718"     # optional, only these dex numbers (merge the result into the full file)
///   dotnet test SysBot.Tests -c Release --filter FullyQualifiedName~StoreBuilderExport
/// </summary>
public class StoreBuilderExport(ITestOutputHelper output)
{
    static StoreBuilderExport() => AutoLegalityWrapper.EnsureInitialized(new Pokemon.LegalitySettings());

    private sealed record Game(string Key, string PkType, IPersonalTable Table, EntityContext Context, byte Format, bool Tera, bool Alpha, bool Eggs, bool Abilities, bool Natures, GameVersion[] Versions);

    private static readonly Game[] Games =
    [
        new("SV", "PK9", PersonalTable.SV, EntityContext.Gen9, 9, Tera: true, Alpha: false, Eggs: true, Abilities: true, Natures: true, [GameVersion.SL, GameVersion.VL]),
        new("PLZA", "PA9", PersonalTable.ZA, EntityContext.Gen9a, 9, Tera: false, Alpha: true, Eggs: false, Abilities: true, Natures: true, [GameVersion.ZA]),
        new("SWSH", "PK8", PersonalTable.SWSH, EntityContext.Gen8, 8, Tera: false, Alpha: false, Eggs: true, Abilities: true, Natures: true, [GameVersion.SW, GameVersion.SH]),
        new("BDSP", "PB8", PersonalTable.BDSP, EntityContext.Gen8b, 8, Tera: false, Alpha: false, Eggs: true, Abilities: true, Natures: true, [GameVersion.BD, GameVersion.SP]),
    ];

    [Fact]
    public void Export()
    {
        var outDir = Environment.GetEnvironmentVariable("STORE_BUILDER_OUT");
        if (string.IsNullOrWhiteSpace(outDir))
            return;
        Directory.CreateDirectory(outDir);
        var only = (Environment.GetEnvironmentVariable("STORE_BUILDER_GAMES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var limit = int.TryParse(Environment.GetEnvironmentVariable("STORE_BUILDER_LIMIT"), out var l) ? l : int.MaxValue;

        foreach (var g in Games)
        {
            if (only.Length > 0 && !only.Contains(g.Key, StringComparer.OrdinalIgnoreCase))
                continue;
            var sw = Stopwatch.StartNew();
            object data = g.PkType switch
            {
                "PK9" => Run<PK9>(g, limit),
                "PA9" => Run<PA9>(g, limit),
                "PK8" => Run<PK8>(g, limit),
                "PB8" => Run<PB8>(g, limit),
                _ => throw new InvalidOperationException(g.PkType),
            };
            File.WriteAllText(Path.Combine(outDir, $"{g.Key.ToLowerInvariant()}.json"), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = false }));
            output.WriteLine($"{g.Key}: done in {sw.Elapsed.TotalSeconds:0}s");
        }
    }

    // A Tera type the Pokémon doesn't already have (Fairy/Steel Pokémon like Tinkaton need the third choice).
    private static readonly string[] TeraTry = ["Fairy", "Steel", "Water"];

    private object Run<T>(Game g, int limit) where T : PKM, new()
    {
        var strings = GameInfo.Strings;
        var mons = new List<object>();
        var count = 0;
        // STORE_BUILDER_SPECIES = "718,493": only these National Dex numbers (to patch a few entries).
        var onlySpecies = (Environment.GetEnvironmentVariable("STORE_BUILDER_SPECIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ushort.Parse).ToHashSet();
        T? reference = null;

        for (ushort species = 1; species <= g.Table.MaxSpeciesID && count < limit; species++)
        {
            if (onlySpecies.Count > 0 && !onlySpecies.Contains(species))
                continue;
            var baseInfo = g.Table.GetFormEntry(species, 0);
            var formCount = Math.Max((byte)1, baseInfo.FormCount);
            var formNames = FormConverter.GetFormList(species, strings.types, strings.forms, GameInfo.GenderSymbolASCII, g.Context);
            for (byte form = 0; form < formCount && count < limit; form++)
            {
                if (!g.Table.IsPresentInGame(species, form))
                    continue;
                if (FormInfo.IsBattleOnlyForm(species, form, g.Format) || FormInfo.IsFusedForm(species, form, g.Format))
                    continue;
                var formName = form < formNames.Length ? formNames[form] : "";
                var name = ShowdownName(species, form, g.Context);
                if (name == null)
                    continue;
                count++;

                var info = g.Table.GetFormEntry(species, form);

                // Forms that only exist while holding an item (Arceus plates, Silvally memories, Genesect drives,
                // Ogerpon masks, Giratina-Origin): the item is part of the species and the customer can't change it.
                string? fixedItem = FormItemName(species, form, g.Context);
                // Forms tied to an ability (Zygarde 50%/10% with Aura Break vs Power Construct).
                string? fixedAbility = null;

                string head = fixedItem != null ? $"{name} @ {fixedItem}" : name;
                var plain = Try<T>($"{head}\nLevel: 100", out var plainErr);
                var shinyPk = Try<T>($"{head}\nShiny: Yes\nLevel: 100", out _);
                if (plain == null && shinyPk == null && info is IPersonalAbility pa0)
                {
                    var tryAbilities = Enumerable.Range(0, pa0.AbilityCount).Select(pa0.GetAbilityAtIndex).Where(a => a > 0).Select(a => strings.abilitylist[a]).ToList();
                    // Zygarde 50% / 10% are handed out with Power Construct (the bot keeps the form number it asked for).
                    if (species == (ushort)Species.Zygarde)
                        tryAbilities.Insert(0, "Power Construct");
                    foreach (var an in tryAbilities.Distinct())
                    {
                        if (plain != null || shinyPk != null)
                            break;
                        plain = Try<T>($"{head}\nAbility: {an}\nLevel: 100", out _);
                        shinyPk = Try<T>($"{head}\nAbility: {an}\nShiny: Yes\nLevel: 100", out _);
                        if (plain != null || shinyPk != null)
                            fixedAbility = an;
                    }
                }
                if (plain == null && shinyPk == null)
                {
                    mons.Add(new { species = name, dex = species, form, formName, ok = false, reason = plainErr });
                    continue;
                }
                reference ??= plain ?? shinyPk;
                var abilityLine = fixedAbility != null ? $"Ability: {fixedAbility}\n" : "";
                var shinyLine = shinyPk != null ? "Shiny: Yes\n" : "";
                var basisNoLevel = $"{head}\n{abilityLine}{shinyLine}".TrimEnd('\n');
                var basis = $"{basisNoLevel}\nLevel: 100";
                var main = (shinyPk ?? plain)!;

                bool nature = g.Natures && Try<T>($"{basis}\nModest Nature", out _) != null && Try<T>($"{basis}\nAdamant Nature", out _) != null;

                bool tera = false;
                if (g.Tera)
                {
                    var t1 = TeraTry.First(t => !TypeName(info.Type1).Equals(t) && !TypeName(info.Type2).Equals(t));
                    tera = Try<T>($"{basis}\nTera Type: {t1}", out _) != null;
                }

                bool alpha = false, alphaShiny = false;
                T? alphaPk = null;
                if (g.Alpha)
                {
                    // "Alpha: Yes" is what the store sends (".IsAlpha=True" only flips the flag and is never legal).
                    alphaPk = Try<T>($"{head}\n{abilityLine}Level: 100\nAlpha: Yes", out _) ?? Try<T>($"{head}\n{abilityLine}Alpha: Yes", out _);
                    alpha = alphaPk != null;
                    if (shinyPk != null)
                    {
                        var sa = Try<T>($"{head}\n{abilityLine}Shiny: Yes\nAlpha: Yes", out _);
                        alphaShiny = sa != null;
                        alphaPk = sa ?? alphaPk;
                    }
                }

                bool egg = false, eggShiny = false;
                if (g.Eggs && fixedItem == null)
                {
                    eggShiny = Try<T>($"Egg ({name})\nShiny: Yes", out _) != null;
                    egg = eggShiny || Try<T>($"Egg ({name})", out _) != null;
                }

                var abilities = new List<string>();
                if (g.Abilities && fixedAbility == null && info is IPersonalAbility pa)
                {
                    var seen = new HashSet<int>();
                    for (int i = 0; i < pa.AbilityCount; i++)
                    {
                        var a = pa.GetAbilityAtIndex(i);
                        if (a <= 0 || !seen.Add(a))
                            continue;
                        var an = strings.abilitylist[a];
                        if (Try<T>($"{basis}\nAbility: {an}", out _) != null)
                            abilities.Add(an);
                    }
                }

                // Lowest legal level, the pokecreator way (encounters of this exact species, floored by the
                // evolution level), then proven with a real build; the first candidate the bot can make wins.
                var (encMin, alphaEncMin) = EncounterMinLevels<T>(g, species, form);
                int lvPlain = plain != null ? ProveLevel<T>($"{head}\n{abilityLine}".TrimEnd('\n'), encMin) : 0;
                int lvShiny = shinyPk != null ? ProveLevel<T>($"{head}\n{abilityLine}Shiny: Yes", Math.Max(encMin, lvPlain)) : 0;
                int lvAlpha = alpha ? ProveLevel<T>($"{head}\n{abilityLine}{(alphaShiny ? "Shiny: Yes\n" : "")}Alpha: Yes", Math.Max(alphaEncMin, encMin)) : 0;

                // Genders the customer can pick (only species that can be either).
                var genders = new List<string>();
                if (info.Genderless)
                    genders.Add("N");
                else if (info.OnlyMale)
                    genders.Add("M");
                else if (info.OnlyFemale)
                    genders.Add("F");
                else
                {
                    var g1 = basis.Replace($"{head}\n", $"{(fixedItem != null ? $"{name} (M) @ {fixedItem}" : $"{name} (M)")}\n");
                    var g2 = basis.Replace($"{head}\n", $"{(fixedItem != null ? $"{name} (F) @ {fixedItem}" : $"{name} (F)")}\n");
                    if (Try<T>(g1, out _) != null) genders.Add("M");
                    if (Try<T>(g2, out _) != null) genders.Add("F");
                }
                bool genderPick = genders.Count == 2;

                // Balls: every ball, proven through the real builder (Shiny / not shiny / Alpha separately).
                var ballsShiny = shinyPk != null ? ProveBalls<T>(basis) : [];
                var ballsPlain = plain != null ? ProveBalls<T>($"{head}\n{abilityLine}Level: 100") : [];
                var ballsAlpha = alphaPk != null ? ProveBalls<T>($"{head}\n{abilityLine}{(alphaShiny ? "Shiny: Yes\n" : "")}Alpha: Yes") : [];

                // Moves: candidates from PKHeX's legal-move list (+ egg moves), each proven through the real builder.
                // Level-up-only moves carry the level they are learned at (the Pokemon must be at least that level).
                var moves = LegalMoves(main, plain, g, basis);

                mons.Add(new
                {
                    species = name,
                    dex = species,
                    form,
                    formName,
                    ok = true,
                    types = new[] { TypeName(info.Type1), TypeName(info.Type2) }.Distinct().ToArray(),
                    plain = plain != null,
                    shiny = shinyPk != null,
                    nature,
                    tera,
                    alpha,
                    alphaShiny,
                    egg,
                    eggShiny,
                    abilities,
                    fixedItem,
                    fixedAbility,
                    lv = new { plain = lvPlain, shiny = lvShiny, alpha = lvAlpha },
                    genders,
                    genderPick,
                    balls = new { plain = ballsPlain, shiny = ballsShiny, alpha = ballsAlpha },
                    moves,
                    legendary = SpeciesCategory.IsLegendary(species) || SpeciesCategory.IsSubLegendary(species),
                    mythical = SpeciesCategory.IsMythical(species),
                    paradox = SpeciesCategory.IsParadox(species),
                    ultraBeast = SpeciesCategory.IsUltraBeast(species),
                });
            }
        }

        // Held items: which items the game lets a Pokémon hold (checked on one legal Pokémon).
        var items = new List<object>();
        if (reference != null)
        {
            for (int i = 1; i < strings.itemlist.Length; i++)
            {
                var n = strings.itemlist[i];
                if (string.IsNullOrWhiteSpace(n) || n.StartsWith('?') || n.Contains("???"))
                    continue;
                var pk = (T)reference.Clone();
                pk.HeldItem = i;
                pk.RefreshChecksum();
                if (pk.HeldItem == i && new LegalityAnalysis(pk).Valid)
                    items.Add(n);
            }
        }
        output.WriteLine($"{g.Key}: {mons.Count} entries, {items.Count} held items, built");
        return new { game = g.Key, pkType = g.PkType, generated = DateTime.UtcNow.ToString("u"), mons, items };
    }

    private static string? FormItemName(ushort species, byte form, EntityContext context)
    {
        if (form == 0)
            return null;
        ushort item = 0;
        try { item = FormItem.GetItem(species, form); } catch { }
        if (item == 0 && species == (ushort)Species.Giratina && form == 1)
            item = context == EntityContext.Gen9 || context == EntityContext.Gen9a ? (ushort)1779 : (ushort)112; // Griseous Core / Orb
        if (item == 0)
            return null;
        var list = GameInfo.Strings.itemlist;
        return item < list.Length && !string.IsNullOrWhiteSpace(list[item]) ? list[item] : null;
    }

    private static readonly int[] LevelSteps = [5, 10, 15, 20, 25, 30, 40, 50, 60, 70, 75, 80, 90, 100];

    /// <summary>First level from <paramref name="start"/> upward that the bot really builds (checked with up to 4 builds).</summary>
    private static int ProveLevel<T>(string setNoLevel, int start) where T : PKM, new()
    {
        start = Math.Clamp(start, 1, 100);
        var candidates = new List<int> { start };
        candidates.AddRange(LevelSteps.Where(l => l > start).Take(3));
        foreach (var l in candidates)
            if (Try<T>($"{setNoLevel}\nLevel: {l}", out _) != null)
                return l;
        return 100;
    }

    private static readonly GameVersion[] TransferVersions =
    [
        GameVersion.SL, GameVersion.VL, GameVersion.ZA, GameVersion.SW, GameVersion.SH, GameVersion.BD, GameVersion.SP,
        GameVersion.PLA, GameVersion.GP, GameVersion.GE,
    ];

    /// <summary>Lowest encounter level of this exact species (native first, HOME sources if none), floored by its
    /// evolution level; and the lowest Alpha encounter level (Z-A). Same rules as pokecreator's GetMeta.</summary>
    private static (int Min, int AlphaMin) EncounterMinLevels<T>(Game g, ushort species, byte form) where T : PKM, new()
    {
        try
        {
            var pk = new T { Species = species, Form = form, Version = g.Versions[0] };
            var all = EncounterMovesetGenerator.GenerateEncounters(pk, ReadOnlyMemory<ushort>.Empty, g.Versions).ToList();
            if (all.Count == 0)
                all = EncounterMovesetGenerator.GenerateEncounters(pk, ReadOnlyMemory<ushort>.Empty, TransferVersions).ToList();
            var self = all.Where(e => e.Species == species).ToList();
            static bool IsAlphaEnc(IEncounterable e) => e is IAlphaReadOnly { IsAlpha: true };
            var normal = self.Where(e => !IsAlphaEnc(e)).ToList();
            var alpha = self.Where(IsAlphaEnc).ToList();
            int evoMin = EvolutionMinLevel(g.Context, species, form);
            int min = normal.Count > 0 ? normal.Min(e => (int)e.LevelMin) : self.Count > 0 ? self.Min(e => (int)e.LevelMin) : evoMin;
            if (evoMin > 1 && evoMin < min)
                min = evoMin;
            int alphaMin = alpha.Count > 0 ? alpha.Min(e => (int)e.LevelMin) : 0;
            return (Math.Max(1, min), alphaMin);
        }
        catch
        {
            return (1, 0);
        }
    }

    private static int EvolutionMinLevel(EntityContext context, ushort species, byte form)
    {
        try
        {
            var tree = EvolutionTree.GetEvolutionTree(context);
            var lineage = new HashSet<ushort>(tree.Reverse.GetPreEvolutions(species, form).Select(p => p.Species)) { species };
            int max = 1;
            foreach (var sp in lineage)
                foreach (var meth in tree.Forward.GetForward(sp, form).Span)
                {
                    if (!lineage.Contains(meth.Species))
                        continue;
                    int step = meth.Level > 0 ? meth.Level : (meth.LevelUp != 0 ? 2 : 0);
                    if (step > max)
                        max = step;
                }
            return max;
        }
        catch
        {
            return 1;
        }
    }

    private static readonly string[] AllBalls =
    [
        "Poke Ball", "Great Ball", "Ultra Ball", "Master Ball", "Safari Ball", "Fast Ball", "Level Ball", "Lure Ball", "Heavy Ball",
        "Love Ball", "Friend Ball", "Moon Ball", "Sport Ball", "Net Ball", "Dive Ball", "Nest Ball", "Repeat Ball", "Timer Ball",
        "Luxury Ball", "Premier Ball", "Dusk Ball", "Heal Ball", "Quick Ball", "Cherish Ball", "Dream Ball", "Beast Ball", "Strange Ball",
    ];

    /// <summary>Every ball the bot really builds this set in (ball names as the store shows them).</summary>
    private static List<string> ProveBalls<T>(string set) where T : PKM, new()
    {
        var result = new List<string>();
        foreach (var b in AllBalls)
            if (Try<T>($"{set}\nBall: {b}", out _) != null)
                result.Add(b == "Poke Ball" ? "Poké Ball" : b);
        return result;
    }

    /// <summary>[move name, minimum level] pairs; level 0 = learnable at any level.</summary>
    private static List<object[]> LegalMoves<T>(T main, T? plain, Game g, string basis) where T : PKM, new()
    {
        var result = new List<object[]>();
        var la = new LegalityAnalysis(main);
        var chain = la.Info.EvoChainsAllGens.Get(g.Context);
        var names = GameInfo.Strings.movelist;
        var all = LearnPossible.Get(main, la.EncounterOriginal, la.Info.EvoChainsAllGens, MoveSourceType.All);
        var notLevel = LearnPossible.Get(main, la.EncounterOriginal, la.Info.EvoChainsAllGens, MoveSourceType.All & ~MoveSourceType.LevelUp & ~MoveSourceType.Reminder & ~MoveSourceType.Evolve);
        var candidates = new HashSet<ushort>();
        for (ushort m = 1; m < all.Length; m++)
            if (all[m]) candidates.Add(m);
        if (plain != null && !ReferenceEquals(plain, main))
        {
            var lp = new LegalityAnalysis(plain);
            var a2 = LearnPossible.Get(plain, lp.EncounterOriginal, lp.Info.EvoChainsAllGens, MoveSourceType.All);
            for (ushort m = 1; m < a2.Length; m++)
                if (a2[m]) candidates.Add(m);
        }
        var learn = GameData.GetLearnSource(g.Versions[0]);
        foreach (var evo in chain)
        {
            try { foreach (var m in learn.GetEggMoves(evo.Species, evo.Form)) candidates.Add(m); } catch { }
        }
        foreach (var m in candidates.OrderBy(x => x))
        {
            if (m >= names.Length || string.IsNullOrWhiteSpace(names[m]))
                continue;
            if (Try<T>($"{basis}\n- {names[m]}", out _) == null)
                continue;
            int level = 0;
            if (m < notLevel.Length && !notLevel[m] && all.Length > m && all[m])
            {
                level = 100;
                foreach (var evo in chain)
                    if (learn.GetLearnset(evo.Species, evo.Form).TryGetLevelLearnMove(m, out var lv))
                        level = Math.Min(level, Math.Max(1, (int)lv));
            }
            result.Add([names[m], level]);
        }
        return result;
    }

    private static T? Try<T>(string set, out string error) where T : PKM, new() => StorePokemonBuilder<T>.Build(set, out error);

    private static string TypeName(byte t) => GameInfo.Strings.types[t];

    /// <summary>Species name the way Showdown writes it ("Tauros-Paldea-Aqua"), or null if it doesn't round-trip.</summary>
    private static string? ShowdownName(ushort species, byte form, EntityContext context)
    {
        var strings = GameInfo.Strings;
        var name = strings.specieslist[species];
        if (form != 0)
        {
            var f = ShowdownParsing.GetStringFromForm(form, strings, species, context);
            if (string.IsNullOrWhiteSpace(f))
                return null;
            name = $"{name}-{f}";
        }
        var set = new ShowdownSet(name);
        return set.Species == species && set.Form == form ? name : null;
    }
}
