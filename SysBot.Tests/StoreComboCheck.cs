using PKHeX.Core;
using SysBot.Pokemon.Store;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace SysBot.Tests;

/// <summary>
/// Builds a list of store Showdown sets (e.g. random "Build your own" combinations) with the bot's StorePokemonBuilder
/// and reports which fail and why. Skipped unless STORE_COMBO_IN is set.
///
///   $env:STORE_COMBO_IN = "C:\path\sets.json"   # JSON array of set strings
///   $env:STORE_COMBO_TYPE = "PK9"               # PK9 | PA9 | PK8 | PB8
///   dotnet test SysBot.Tests -c Release --filter FullyQualifiedName~StoreComboCheck --logger "console;verbosity=detailed"
/// </summary>
public class StoreComboCheck(ITestOutputHelper output)
{
    static StoreComboCheck() => SysBot.Pokemon.AutoLegalityWrapper.EnsureInitialized(new SysBot.Pokemon.LegalitySettings());

    [Fact]
    public void Run()
    {
        var file = Environment.GetEnvironmentVariable("STORE_COMBO_IN");
        if (string.IsNullOrWhiteSpace(file))
            return;
        var sets = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? [];
        var type = Environment.GetEnvironmentVariable("STORE_COMBO_TYPE") ?? "PK9";
        var failed = new List<(string Set, string Error)>();
        foreach (var set in sets)
        {
            string error = "";
            var ok = type switch
            {
                "PA9" => StorePokemonBuilder<PA9>.Build(set, out error) != null,
                "PK8" => StorePokemonBuilder<PK8>.Build(set, out error) != null,
                "PB8" => StorePokemonBuilder<PB8>.Build(set, out error) != null,
                _ => StorePokemonBuilder<PK9>.Build(set, out error) != null,
            };
            if (!ok)
                failed.Add((set, error));
        }
        output.WriteLine($"{type}: {sets.Count - failed.Count}/{sets.Count} built");
        foreach (var g in failed.GroupBy(f => f.Error).OrderByDescending(g => g.Count()))
            output.WriteLine($"  {g.Count()} x {g.Key}");
        foreach (var f in failed.Take(40))
            output.WriteLine($"--- {f.Error}\n{f.Set}");
        var outFile = Environment.GetEnvironmentVariable("STORE_COMBO_OUT");
        if (!string.IsNullOrWhiteSpace(outFile))
            File.WriteAllText(outFile, JsonSerializer.Serialize(failed.Select(f => new { set = f.Set, error = f.Error })));
    }
}
