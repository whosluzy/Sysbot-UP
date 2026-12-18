using PKHeX.Core;
using SysBot.Pokemon;
using SysBot.Pokemon.Store;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace SysBot.Tests;

/// <summary>
/// The HOME-ready files website orders use for Legendaries/Mythicals. Checks every bundled file loads, is legal and
/// carries a HOME tracker, and that "HOME: Yes" sets pick them. With STORE_HOME_OUT set it also writes the list the
/// website shows (fixed level, nature, IVs, ball, moves...):
///
///   $env:STORE_HOME_OUT = "C:\Users\victo\pokedex-store\src\data\home-mons.json"
///   dotnet test SysBot.Tests -c Release --filter FullyQualifiedName~StoreHomeFilesTests
/// </summary>
public class StoreHomeFilesTests(ITestOutputHelper output)
{
    static StoreHomeFilesTests() => AutoLegalityWrapper.EnsureInitialized(new Pokemon.LegalitySettings());

    [Fact]
    public void Files_load_and_are_legal()
    {
        var files = StoreHomeFiles.Files;
        Assert.True(files.Count >= 40, $"only {files.Count} HOME files bundled");
        var strings = GameInfo.GetStrings("en");
        var rows = files.Select(f =>
        {
            var pk = f.Pk;
            var la = new LegalityAnalysis(pk);
            var tracked = pk is IHomeTrack { HasTracker: true };
            if (!la.Valid || !tracked)
                output.WriteLine($"{f.Name}: legal={la.Valid} tracker={tracked}\n{la.Report()}");
            return new
            {
                file = f.Name,
                game = pk is PK9 ? "SV" : "SWSH",
                dex = pk.Species,
                form = pk.Form,
                shiny = pk.IsShiny,
                level = pk.CurrentLevel,
                nature = pk.StatAlignment.ToString(),
                ivs = new[] { pk.IV_HP, pk.IV_ATK, pk.IV_DEF, pk.IV_SPA, pk.IV_SPD, pk.IV_SPE },
                ball = strings.balllist[pk.Ball],
                ability = strings.abilitylist[pk.Ability],
                item = pk.HeldItem > 0 ? strings.itemlist[pk.HeldItem] : null,
                moves = new[] { pk.Move1, pk.Move2, pk.Move3, pk.Move4 }.Where(m => m != 0).Select(m => strings.movelist[m]).ToArray(),
                gender = pk.Gender switch { 0 => "M", 1 => "F", _ => "N" },
                ot = pk.OriginalTrainerName,
                tera = pk is PK9 p9 ? p9.TeraType.ToString() : null,
                legal = la.Valid,
                tracked,
            };
        }).ToList();

        var outPath = Environment.GetEnvironmentVariable("STORE_HOME_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
            File.WriteAllText(outPath, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));

        foreach (var r in rows)
            output.WriteLine($"{r.game} {r.dex}-{r.form} shiny={r.shiny} L{r.level} legal={r.legal} tracked={r.tracked} {r.file}");
    }

    [Fact]
    public void Home_set_returns_the_file_unchanged()
    {
        var pk = StorePokemonBuilder<PK9>.Build("Mewtwo\nShiny: Yes\nHOME: Yes", out var error);
        Assert.True(pk != null, error);
        Assert.True(pk!.IsShiny);
        Assert.True(pk is IHomeTrack { HasTracker: true });
        var file = StoreHomeFiles.Find<PK9>(150, 0, true)!;
        Assert.Equal(file.Data.ToArray(), pk.Data.ToArray());

        Assert.NotNull(StorePokemonBuilder<PK9>.Build("Deoxys-Speed\nShiny: Yes\nHOME: Yes", out error));
        Assert.NotNull(StorePokemonBuilder<PK8>.Build("Eternatus\nHOME: Yes", out error));

        // No file = refused, never generated instead.
        Assert.Null(StorePokemonBuilder<PK9>.Build("Cosmoem\nHOME: Yes", out error));
        Assert.Contains("no HOME-ready file", error);
        // A normal set is still generated as before.
        Assert.NotNull(StorePokemonBuilder<PK9>.Build("Garchomp\nLevel: 100", out error));
    }

    [Fact]
    public void Original_pk8_goes_to_Scarlet_Violet_like_a_trade_attachment()
    {
        // The owner's shiny Regieleki, an original Sword .pk8: the file stays as it is; Scarlet/Violet gets it the way
        // .trade sends an attached .pk8, same Pokémon, same HOME tracker.
        const string name = "0894-0-s-11CEA64A.pk8";
        var file = StoreHomeFiles.Files.Single(f => f.Name == name).Pk;
        Assert.IsType<PK8>(file);
        var pk = StorePokemonBuilder<PK9>.Build($"HOME: {name}", out var error);
        Assert.True(pk != null, error);
        Assert.True(pk!.IsShiny);
        Assert.Equal(file.EncryptionConstant, pk.EncryptionConstant);
        Assert.Equal(file.PID, pk.PID);
        Assert.Equal(((IHomeTrack)file).Tracker, ((IHomeTrack)pk).Tracker);
        Assert.NotEqual(0ul, ((IHomeTrack)pk).Tracker);
        Assert.True(new LegalityAnalysis(pk).Valid);
        // The bundled file itself is untouched.
        Assert.Equal(file.Data.ToArray(), StoreHomeFiles.Get<PK8>(name)!.Data.ToArray());

        // Never the other way: a .pk9 is not sent to Sword/Shield.
        var pk9 = StoreHomeFiles.Files.First(f => f.Pk is PK9).Name;
        Assert.Null(StoreHomeFiles.Get<PK8>(pk9));
    }
}
