using PKHeX.Core;
using System;
using System.Linq;
using SysBot.Pokemon.Helpers;

namespace SysBot.Pokemon.Store;

/// <summary>
/// Builds the Pokémon for a store product from its Showdown set.
/// Uses the existing AutoLegalityWrapper path unchanged; on top of that it refuses any result that is not
/// exactly what the listing promised (shiny, nature), because the customer has already paid for it.
/// </summary>
public static class StorePokemonBuilder<T> where T : PKM, new()
{
    public static T? Build(string setText, out string error)
    {
        try
        {
            return BuildCore(setText, out error);
        }
        catch (Exception ex)
        {
            error = $"error: {ex.Message}";
            return null;
        }
    }

    private static T? BuildCore(string setText, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(setText))
        {
            error = "empty set";
            return null;
        }

        // Multi-line sets are parsed the same way the Discord front-end does.
        // (ShowdownUtil.ConvertToShowdown is for single-line Twitch input and drops Shiny/Nature from multi-line text.)
        var text = setText.Replace("\r\n", "\n").Trim();
        // "HOME: <file name>": the customer picked one of our HOME-ready files. It's sent exactly like a file attached to
        // .trade: no Showdown set is read or generated.
        var homeFile = HomeFileName(text);
        if (homeFile != null)
            return SendFile(StoreHomeFiles.Get<T>(homeFile), out error);
        // "HOME: Yes" (older orders): send the bundled HOME-ready file (Legendaries/Mythicals), never a generated one.
        var home = WantsHome(text);
        if (home)
            text = string.Join('\n', text.Split('\n').Where(l => !l.Trim().StartsWith("HOME:", StringComparison.OrdinalIgnoreCase)));
        var set = new ShowdownSet(text);
        if (set.Species == 0)
        {
            error = "unknown species";
            return null;
        }
        if (home)
            return BuildHome(set, out error);

        // GetTemplate consumes the extra lines ALM understands (e.g. "Ball:"), so check for leftovers afterwards.
        var template = AutoLegalityWrapper.GetTemplate(set);
        if (set.InvalidLines.Count > 0)
        {
            error = $"unreadable line '{set.InvalidLines[0].Value}'";
            return null;
        }
        var sav = AutoLegalityWrapper.GetTrainerInfo<T>();

        // "Egg (Species)" asks for an egg: ShowdownSet reads it as nickname "Egg" on that species.
        // Eggs use the same generator as the Discord egg command.
        var isEgg = set.Nickname.Equals("Egg", StringComparison.OrdinalIgnoreCase);
        PKM pkm;
        string result;
        if (isEgg)
        {
            pkm = AutoLegalityWrapper.GenerateEgg(sav, template, out var eggResult);
            result = eggResult.ToString();
        }
        else
        {
            pkm = sav.GetLegal(template, out result);
        }

        if (pkm is not T pk)
        {
            error = $"wrong format ({pkm.GetType().Name})";
            return null;
        }
        if (pk.Species != set.Species)
        {
            error = "species could not be generated";
            return null;
        }
        if (!pk.CanBeTraded())
        {
            error = "blocked from trading";
            return null;
        }
        if (!new LegalityAnalysis(pk).Valid)
        {
            error = result == "Timeout" ? "generation timed out" : "not legal";
            return null;
        }
        if (set.Shiny && !pk.IsShiny)
        {
            error = "can't be shiny legally (shiny-locked)";
            return null;
        }
        // Neutral natures (Hardy, Docile, Serious, Bashful, Quirky) have the same effect: a neutral mint is always
        // "Serious", so any neutral result is what the customer asked for.
        if (set.Nature != Nature.Random && pk.StatAlignment != set.Nature && !(IsNeutral(set.Nature) && IsNeutral(pk.StatAlignment)))
        {
            error = $"nature came out {pk.StatAlignment}, not {set.Nature}";
            return null;
        }
        if (set.Form != pk.Form)
        {
            error = $"form came out {pk.Form}, not {set.Form}";
            return null;
        }
        if (isEgg && !pk.IsEgg)
        {
            error = "can't be traded as an egg";
            return null;
        }
        if (WantsAlpha(text) && pk is not IAlphaReadOnly { IsAlpha: true })
        {
            error = "can't be an Alpha legally";
            return null;
        }
        if (!isEgg && set.Level is > 0 and <= 100 && pk.CurrentLevel != set.Level)
        {
            error = $"level came out {pk.CurrentLevel}, not {set.Level}";
            return null;
        }
        if (pk is ITeraType tera && set.TeraType != MoveType.Any && tera.TeraType != set.TeraType)
        {
            error = $"Tera type came out {tera.TeraType}, not {set.TeraType}";
            return null;
        }
        if (RequestedBall(text) is { } ball && !SameName(BallName(pk.Ball), ball))
        {
            error = $"ball came out {BallName(pk.Ball)}, not {ball}";
            return null;
        }
        if (set.Ability >= 0 && pk.Ability != set.Ability)
        {
            error = "requested ability isn't available legally";
            return null;
        }
        // Custom builds: the customer picked these, so the result must have them exactly.
        if (!isEgg && set.Gender is 0 or 1 && pk.Gender != set.Gender)
        {
            error = $"gender came out {(pk.Gender == 0 ? "male" : pk.Gender == 1 ? "female" : "genderless")}";
            return null;
        }
        if (!isEgg && set.HeldItem > 0 && pk.HeldItem != set.HeldItem)
        {
            error = "requested held item couldn't be given";
            return null;
        }
        if (!isEgg)
        {
            foreach (var move in set.Moves)
            {
                if (move != 0 && !pk.HasMove(move))
                {
                    error = $"can't know {GameInfo.GetStrings("en").movelist[move]} legally with these choices";
                    return null;
                }
            }
        }
        return pk;
    }

    /// <summary>The HOME-ready file for this species/form/shininess, unchanged. Fails (never generates) if there isn't one,
    /// because the customer was promised a Pokémon that can go to HOME.</summary>
    private static T? BuildHome(ShowdownSet set, out string error)
    {
        error = string.Empty;
        var pk = StoreHomeFiles.Find<T>(set.Species, set.Form, set.Shiny);
        if (pk == null)
        {
            error = "no HOME-ready file for this Pokémon";
            return null;
        }
        if (!pk.CanBeTraded())
        {
            error = "blocked from trading";
            return null;
        }
        if (!new LegalityAnalysis(pk).Valid)
        {
            error = "HOME-ready file is not legal";
            return null;
        }
        return pk;
    }

    /// <summary>The file named by a "HOME: <file name>" line (anything but "Yes"), else null.</summary>
    private static string? HomeFileName(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("HOME:", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = line["HOME:".Length..].Trim();
            if (name.EndsWith(".pk9", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pk8", StringComparison.OrdinalIgnoreCase))
                return name;
        }
        return null;
    }

    /// <summary>The checks .trade runs on an attached file (Discord Helpers.AddTradeToQueueAsync): blocked from trading,
    /// blocked held item, and legal (a nickname-only problem is fixed by clearing the nickname). Nothing else is changed.</summary>
    private static T? SendFile(T? pk, out string error)
    {
        error = string.Empty;
        if (pk == null)
        {
            error = "no such HOME-ready file";
            return null;
        }
        if (!pk.CanBeTraded())
        {
            error = "blocked from trading";
            return null;
        }
        if (TradeExtensions<T>.IsItemBlocked(pk))
        {
            error = "held item can't be traded";
            return null;
        }
        var la = new LegalityAnalysis(pk);
        if (!la.Valid && la.Results.Any(r => r.Identifier is CheckIdentifier.Nickname))
        {
            var clone = (T)pk.Clone();
            _ = clone.ClearNickname();
            var laNick = new LegalityAnalysis(clone);
            if (laNick.Valid)
            {
                pk = clone;
                la = laNick;
            }
        }
        if (!la.Valid)
        {
            error = "HOME-ready file is not legal";
            return null;
        }
        return pk;
    }

    private static bool WantsHome(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            if (raw.Trim().Replace(" ", "").Equals("HOME:Yes", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>"Alpha: Yes" (what the store sends; Auto-Legality builds a real Alpha encounter from it) or the older
    /// ".IsAlpha=True" form. Either way the result must really be an Alpha.</summary>
    private static bool WantsAlpha(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Replace(" ", "");
            if (line.Equals(".IsAlpha=True", StringComparison.OrdinalIgnoreCase) || line.Equals("Alpha:Yes", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Natures that raise and lower the same stat (index / 5 == index % 5).</summary>
    private static bool IsNeutral(Nature n) => (int)n < 25 && (int)n / 5 == (int)n % 5;

    private static string? RequestedBall(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Ball:", StringComparison.OrdinalIgnoreCase))
                return line[5..].Trim();
        }
        return null;
    }

    private static string BallName(byte ball)
    {
        var list = GameInfo.GetStrings("en").balllist;
        return ball < list.Length ? list[ball] : ball.ToString();
    }

    /// <summary>"Poke Ball" == "Poké Ball" == "poke"; "Master Ball" == "Master".</summary>
    private static bool SameName(string a, string b)
    {
        static string Norm(string s) => s.ToLowerInvariant().Replace("é", "e").Replace(" ball", "").Replace(" ", "").Trim();
        return Norm(a) == Norm(b);
    }
}
