using System.Text;
using System.Text.RegularExpressions;
using MudSharp.Combat;
using MudSharp.Models;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// A combat sentence as the server sends it: under the C1 code its kind carries on the wire. The
/// tracker reads these sentences only under their code (the server echoes a typed command uncoded),
/// so a fixture that stands for the game's own line builds it here rather than from bare text.
///
/// <para>The code for each shape is the one the wire table shows it under: 08 00 a fight start, 08 01
/// "You hit", 08 02 "You miss", 08 03 "hits you", 08 04 "misses you", 08 07 an offer to withdraw, 08 08
/// "You have killed", 08 09 "has killed you" and the death narrative, 08 10 a withdraw, 08 11 a flee,
/// 08 12 "You can fight ... no longer", 08 09 also "You feel your life ... concluding", 11 19 a
/// diagnose reading, 12 00 a health rung ("The rat looks fit."), 05 00 (10) a player seen fleeing,
/// 04 00 a creature fading, 05 00 a player fading and 11 00 "has become invisible!". Everything else
/// - weapon, guard and item lines, the poison death, "has just passed on", "woken up" - is sent with
/// no code and stays uncoded here.
/// <see cref="Uncoded"/> is the same sentence with no code.</para>
///
/// <para>The line's <see cref="LineKind"/> is what the parser makes of the code: FightStart for 08 00,
/// FightEnd for 08 10, 08 11 and 08 12, and CreatureInvisible for 04 00.</para>
/// </summary>
internal static class CombatWire
{
    private const string Who = ".+?";

    private static readonly (Regex Shape, int Family, int Sub)[] Shapes =
    [
        (new(@"^You attack .+\.$", RegexOptions.Compiled), 8, 0),
        (new($@"^{Who} is (?:looking at|glaring at|snarling at|moving towards|rushing at|advancing towards|approaching|staring at|about to attack) you.*$", RegexOptions.Compiled), 8, 0),
        (new(@"^You hit .+ \(.+\)\.$", RegexOptions.Compiled), 8, 1),
        (new(@"^You miss .+\.$", RegexOptions.Compiled), 8, 2),
        (new($@"^{Who} hits you(?: \(\d+/\d+\))?\.$", RegexOptions.Compiled), 8, 3),
        (new($@"^{Who} misses you\.$", RegexOptions.Compiled), 8, 4),
        (new(@"^(?:You offer to withdraw from your fight with .+|.+ offers to withdraw from your fight if you do likewise)\.$", RegexOptions.Compiled), 8, 7),
        (new(@"^You have killed .+\.$", RegexOptions.Compiled), 8, 8),
        (new(@"^(?:.+ has killed you|You have been killed by .+)\.$", RegexOptions.Compiled), 8, 9),
        (new(@"^(?:.+ withdraws from your fight, and so do you|You withdraw from your fight with .+)\.$", RegexOptions.Compiled), 8, 10),
        (new(@"^(?:(?:The .+|Someone|Something) has fled by (?:going|trying to go) \w+|You have fled by (?:going|trying to go) \w+)\.$", RegexOptions.Compiled), 8, 11),
        // A player seen leaving is in the presence family (05 00 10 "Mortals seen fleeing"), not 08 11.
        (new(@"^[A-Z].* has fled by (?:going|trying to go) \w+\.$", RegexOptions.Compiled), 5, 0),
        (new(@"^You can fight .+ no longer\.$", RegexOptions.Compiled), 8, 12),
        (new(@"^The .+ has a stamina lying between \d+ and \d+\.$", RegexOptions.Compiled), 11, 19),
        (new(@"^You feel your (?:life|vitality|very soul) [a-z][a-z ]{2,18}\.\.\.$", RegexOptions.Compiled), 8, 9),
        (new(@"^The .+ fades from view\.$", RegexOptions.Compiled), 4, 0),
        (new(@"^[A-Z].* fades from view\.$", RegexOptions.Compiled), 5, 0),
        (new(@"^.+ has become invisible!$", RegexOptions.Compiled), 11, 0),
    ];

    private static readonly C1Code HealthRung = new(12, 0);

    /// <summary>The code the server sends <paramref name="text"/> under, or null when it sends the
    /// sentence uncoded.</summary>
    public static C1Code? CodeOf(string text)
    {
        foreach (var (shape, family, sub) in Shapes)
            if (shape.IsMatch(text))
                return new C1Code(family, sub);
        return NpcHealthRungs.TryParse(text, out _, out _, out _) ? HealthRung : null;
    }

    private static LineKind KindOf(C1Code? code) => code switch
    {
        { Family: 8, Sub: 0 } => LineKind.FightStart,
        { Family: 8, Sub: 10 or 11 or 12 } => LineKind.FightEnd,
        { Family: 4, Sub: 0 } => LineKind.CreatureInvisible,
        _ => LineKind.Normal,
    };

    /// <summary>The line as the parser delivers it: the sentence's code on it, and the kind that code
    /// gives. A sentence the server sends uncoded has none.</summary>
    public static StyledLine Line(string text)
    {
        var code = CodeOf(text);
        return new StyledLine([new StyledSpan(text, TextStyle.Default)], kind: KindOf(code),
            codes: code is { } c ? [c] : []);
    }

    /// <summary>The sentence with no code and the plain kind. <c>IsEcho</c> is false: the parser sets it
    /// from the terminator, which a built line does not have.</summary>
    public static StyledLine Uncoded(string text) => new([new StyledSpan(text, TextStyle.Default)]);

    /// <summary>The sentence under the given codes and the plain kind: for a fixture that sends it under
    /// a code of its own choosing, such as a foreign family's.</summary>
    public static StyledLine Under(string text, params C1Code[] codes)
        => new([new StyledSpan(text, TextStyle.Default)], codes: codes);

    /// <summary>The line with an explicit <paramref name="kind"/> and the code its text carries: for a
    /// fixture that names the kind itself.</summary>
    public static StyledLine Line(string text, LineKind kind)
    {
        var code = CodeOf(text);
        return new StyledLine([new StyledSpan(text, TextStyle.Default)], kind: kind,
            codes: code is { } c ? [c] : []);
    }

    /// <summary>A line's bytes as the wire carries a coded sentence: the code, the text, a pop.</summary>
    public static string Frame(string text)
    {
        if (CodeOf(text) is not { } code)
            return text;
        var sb = new StringBuilder();
        sb.Append((char)(0x9B + code.Family)).Append((char)(0x9B + code.Sub)).Append((char)0xFF).Append((char)0xFF);
        sb.Append(text);
        sb.Append((char)0xFF).Append((char)0xFF);
        return sb.ToString();
    }

    /// <summary>How the server ends most of its lines (telnet): CR NUL CR LF. A bare CR LF ends the echo of
    /// a typed command and some server text (terminal-width notices, mail notice, banner and menu).</summary>
    public const string ServerEol = "\r\0\r\n";

    /// <summary>Every complete line of <paramref name="block"/> (each ending CR LF) that is a combat
    /// sentence, framed; the rest is left as it is. Each line ends in <see cref="ServerEol"/>. For a
    /// fixture that feeds text to a session.</summary>
    public static string Frames(string block)
    {
        var parts = block.Split("\r\n");
        for (var i = 0; i < parts.Length - 1; i++)
            parts[i] = Frame(parts[i]);
        return string.Join(ServerEol, parts);
    }
}
