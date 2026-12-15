using PKHeX.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SysBot.Pokemon.Store;

/// <summary>
/// HOME-ready Legendary and Mythical Pokémon for website orders (Scarlet/Violet .pk9, Sword/Shield .pk8).
/// A Pokémon generated in a game it isn't native to (e.g. Arceus in Scarlet/Violet) can be traded but can never go
/// to Pokémon HOME. These files are real Pokémon that already carry a HOME tracker, so they can. They ship inside
/// this assembly (HomeFiles folder) and are sent exactly as they are: nothing is changed, not even the OT.
/// Only the website store uses them; Discord trades never do. An order names the exact file ("HOME: <file name>", the
/// customer picks one when a Pokémon has several, e.g. different events) and the bot sends it the way it sends a file
/// attached to .trade. Older orders say "HOME: Yes" and get the first file for that species, form and shininess.
/// </summary>
public static class StoreHomeFiles
{
    private const string Prefix = "HomeFiles.";
    private static readonly Lazy<IReadOnlyList<(string Name, PKM Pk)>> All = new(Load);

    public static IReadOnlyList<(string Name, PKM Pk)> Files => All.Value;

    private static IReadOnlyList<(string Name, PKM Pk)> Load()
    {
        var asm = typeof(StoreHomeFiles).Assembly;
        var list = new List<(string, PKM)>();
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order())
        {
            using var s = asm.GetManifestResourceStream(res);
            if (s == null)
                continue;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            PKM? pk = Path.GetExtension(res).ToLowerInvariant() switch
            {
                ".pk9" => new PK9(data),
                ".pk8" => new PK8(data),
                _ => null,
            };
            if (pk is { Species: > 0 })
                list.Add((res[Prefix.Length..], pk));
        }
        return list;
    }

    /// <summary>A copy of the HOME-ready file with this name (e.g. "0151-0-s-A3F0ED8E.pk9"), or null if there isn't one
    /// for this game.</summary>
    public static T? Get<T>(string name) where T : PKM
    {
        foreach (var (file, pk) in Files)
        {
            if (pk is T t && string.Equals(file, name, StringComparison.OrdinalIgnoreCase))
                return (T)t.Clone();
        }
        return null;
    }

    /// <summary>A copy of the HOME-ready file for this species, form and shininess, or null if there isn't one.</summary>
    public static T? Find<T>(ushort species, byte form, bool shiny) where T : PKM
    {
        foreach (var (_, pk) in Files)
        {
            if (pk is T t && t.Species == species && t.Form == form && t.IsShiny == shiny)
                return (T)t.Clone();
        }
        return null;
    }
}
