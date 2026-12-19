using System.Globalization;
using System.Text.RegularExpressions;

namespace Mucka.Commands;

/// <summary>One entry from the MUD Shell's numbered "personae available to you" list
/// (shown after sending "p" at the Option menu, right before "By what name...?").</summary>
/// <param name="Slot">1-based slot number, in the order the shell lists them.</param>
/// <param name="Name">Persona name, or null when <see cref="IsUnused"/> is true.</param>
/// <param name="IsUnused">True when this slot is free ("**Unused**") and can hold a new persona.</param>
public sealed record PersonaSlot(int Slot, string? Name, bool IsUnused);

/// <summary>One persona's summary line from the EXAMINE ("e") sub-shell listing.</summary>
public sealed record ExaminePersona(string Name, string Sex, int Score, int Played);

/// <summary>
/// Pure text-matching helpers for driving the MUD Shell (Option menu -> EXAMINE -> persona
/// selection/creation -> tearoom). No MAUI dependency so this is unit-testable in isolation
/// (see Mucka.Util.Tests, which takes Mucka.Commands as a project reference).
///
/// Until the client turns local formatting on, the MUD wraps all server text to the negotiated
/// terminal width and pads wrapped lines with a spurious "\r\0" before the real "\r\n", so every
/// landmark check here is done against text that
/// has first been run through <see cref="NormalizeWhitespace"/> (all runs of whitespace/NUL
/// collapsed to a single space) rather than matched against raw line boundaries.
/// </summary>
public static class ShellText
{
    /// <summary>Collapses all whitespace (including the embedded NUL wrap-padding byte) to single
    /// spaces and trims the ends, so landmark/phrase matching is agnostic to how the server wrapped
    /// a given line for the negotiated terminal width.</summary>
    public static string NormalizeWhitespace(string text) => MudSharp.Models.ServerText.Collapse(text);

    private static bool ContainsPhrase(string normalized, string phrase)
        => normalized.Contains(phrase, StringComparison.OrdinalIgnoreCase);

    /// <summary>The login banner's reset counter, verbatim: "This reset is number 127149."</summary>
    private static readonly System.Text.RegularExpressions.Regex ResetNumberLine =
        new(@"This reset is number (?<n>\d+)\.", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Which world epoch the far end is in, from the login banner.
    ///
    /// <para>A MUD2 reset takes the world down, rebuilds the database and logs everyone out, so a
    /// number from before one describes a different world: object positions, creature populations
    /// and every persona's standing are rebuilt. It is printed in the banner and nowhere else, and
    /// the banner is reprinted after a reset (see
    /// <see cref="TryParsePersonaSlots"/>'s reset capture), so it can be read again without a
    /// reconnect.</para>
    ///
    /// <para>Best-effort and the only source there is: a client that connects mid-epoch, or whose
    /// banner is skipped, simply does not know the number. Callers say "unknown" rather than
    /// guessing one.</para>
    /// </summary>
    public static bool TryParseResetNumber(string text, out long resetNumber)
    {
        resetNumber = 0;
        if (string.IsNullOrEmpty(text))
            return false;
        var m = ResetNumberLine.Match(text);
        return m.Success && long.TryParse(m.Groups["n"].Value, out resetNumber);
    }

    /// <summary>Any "(y/n)" confirmation prompt shown between login and the shell splash --
    /// e.g. "Skip the rest? (y/n)" (MOTD skip) or "...usurp...(y/n)" (kick an existing session).
    /// Guided login answers "y" to whichever of these actually appears.</summary>
    public static bool IsYesNoPrompt(string normalized) => ContainsPhrase(normalized, "(y/n)");

    /// <summary>The MOTD's pause before the banner. Captured from mud2.co.uk at the end of a notice:
    /// "*****************************\r\n\u001B[0;7mHit return.\u001B[0m\u001B[1;37;40m", with no line
    /// end after it. Matched as the whole line so notice prose that mentions it is not a pause.</summary>
    public static bool IsHitReturnPrompt(string normalized)
        => normalized.Equals("hit return.", StringComparison.OrdinalIgnoreCase);

    /// <summary>The "&lt;account&gt; logged in on &lt;tty&gt;." line - the splash/banner proper starts
    /// immediately after this (skipping over any MOTD/notice text and y/n prompt in between).</summary>
    public static bool IsLoggedInLine(string normalized) => ContainsPhrase(normalized, "logged in on");

    /// <summary>"[Checking mail...]" - the splash/banner ends immediately before this.</summary>
    public static bool IsCheckingMailLine(string normalized) => ContainsPhrase(normalized, "checking mail");

    private static readonly Regex MailWaitingLine = new(
        @"\[You have mail(?:: (?<n>[0-9]{1,6}) items?)?\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The login banner's mail verdict, printed on every login straight after "[Checking mail...]":
    /// "[You have mail: 1 item]" or "[You have no mail]". The shell never re-checks, so a login is the
    /// only time it is said. Only the singular has been observed in the wire log; the plural is
    /// matched on the same shape.
    ///
    /// <para>Returns the number of waiting items, 0 when the shell said "[You have no mail]" or said
    /// nothing at all (a banner that has not finished arriving, or an old one with no verdict).
    /// A "[You have mail]" with no count is reported as 1: something is waiting, and that is all it
    /// claims.</para>
    /// </summary>
    public static int MailItemsWaiting(string normalized)
    {
        var m = MailWaitingLine.Match(normalized);
        if (!m.Success)
            return 0;
        return m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture) : 1;
    }

    /// <summary>The server refusing the account and password. Captured from mudii.co.uk after a wrong
    /// password: "Incorrect account ID or password.\r\nType QUIT to quit.\r\nAccount ID: ".</summary>
    public static bool IsLoginRejectedLine(string normalized) => ContainsPhrase(normalized, "incorrect account id or password");

    /// <summary>The MUD Shell's top-level "Option (H for help):" prompt.</summary>
    public static bool IsShellOptionPrompt(string normalized) => ContainsPhrase(normalized, "option (h for help)");

    /// <summary>The EXAMINE sub-shell's "EXAMINE>" prompt.</summary>
    public static bool IsExaminePrompt(string normalized) => ContainsPhrase(normalized, "examine>");

    /// <summary>The persona-selection prompt shown after sending "p".</summary>
    public static bool IsPersonaNamePrompt(string normalized)
        => ContainsPhrase(normalized, "by what name shall i call you");

    /// <summary>The re-ask after the shell refused a name ('Sorry, I can't call you "P".' ->
    /// "What shall I call you instead?"). Still a name prompt, so the answer is a persona name.</summary>
    public static bool IsNameRejectedPrompt(string normalized)
        => ContainsPhrase(normalized, "what shall i call you instead");

    /// <summary>The Option menu's rejection of something it did not understand. Expected noise
    /// rather than an error: a bare CR draws one, and so does an unterminated FES probe that the
    /// shell was holding when we flushed it.</summary>
    public static bool IsOptionUnavailableLine(string normalized)
        => ContainsPhrase(normalized, "option unavailable");

    /// <summary>The Option-menu response shown while a reset is rebuilding the persona database.</summary>
    public static bool IsDatabaseStillInitialisingLine(string normalized)
        => ContainsPhrase(normalized, "the database is still initialising");

    /// <summary>Asynchronous notice that the reset-driven database rebuild has begun.</summary>
    public static bool IsDatabaseStartedInitialisingLine(string normalized)
        => ContainsPhrase(normalized, "the database has started initialising");

    /// <summary>Asynchronous notice that the reset-driven database rebuild has finished.</summary>
    public static bool IsDatabaseFinishedInitialisingLine(string normalized)
        => ContainsPhrase(normalized, "the database has finished initialising");

    /// <summary>"Creating new persona." confirmation line.</summary>
    public static bool IsCreatingPersonaLine(string normalized) => ContainsPhrase(normalized, "creating new persona");

    /// <summary>The new-persona "What sex do you wish to be?" prompt (answer with 'm', 'f', or 'q').</summary>
    public static bool IsSexPrompt(string normalized) => ContainsPhrase(normalized, "what sex do you wish to be");

    /// <summary>Permadeath/session-end landmark immediately before the shell drops back to Option.</summary>
    public static bool IsNotUpdatingPersonaLine(string normalized)
        => ContainsPhrase(normalized, "not updating persona");

    /// <summary>
    /// The server's farewell to a deliberate quit ("qq"), sent just before the Option menu prompt
    /// (see GameModeExitTests' captured byte sequence). This is the only signal distinguishing a
    /// player who chose to leave from one dropped by a reset or killed outright -- the client never
    /// sees the quit command itself, since it can arrive via an fkey, an alias, or a comma batch.
    ///
    /// Whole-line equality, NOT ContainsPhrase: every other landmark here matches shell output,
    /// where no other speaker exists, but this one is tested against in-game lines where a player
    /// can say anything. 'Ollie says "Cheerio!"' must not read as a quit.
    /// </summary>
    public static bool IsQuitFarewellLine(string normalized)
        => string.Equals(normalized, "Cheerio!", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The world reset landing, in words: MUD2's last in-world line before the server goes down
    /// (Mud2C1Decoder's C06 C06, which carries exactly this text).
    ///
    /// <para><b>Live code should use the C06 C06 signal, not this.</b> It exists for replaying a
    /// recorded wire log, where the code-sourced event is unavailable - MudSession corroborates that
    /// event against <c>DateTime.UtcNow</c>, so on historical bytes the check always fails and the
    /// event never fires. Without this, a reset-ended login reads as an ordinary death: the
    /// end-of-game summary that follows a reset is identical to the one a death prints.</para>
    ///
    /// <para>Whole-line, like the farewell: a player can say anything.</para>
    /// </summary>
    public static bool IsWorldResetLandingLine(string normalized)
        => string.Equals(normalized, "Something magical is happening.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// MUD2's end-of-game summary: "Overall, you scored 2,126 points this game." It is printed on the
    /// way out of the game whether the player quit or died, so on its own it says only that the game
    /// ended - pair it with <see cref="IsQuitFarewellLine"/> to tell which.
    ///
    /// <para>The verb is not matched: "scored" and "lost" follow whether the session netted a gain,
    /// and the wire corpus has quits printing each.</para>
    ///
    /// <para>Whole-line shape rather than <c>ContainsPhrase</c>, for the same reason the farewell is:
    /// this is tested against in-game lines, where another player can say anything.</para>
    /// </summary>
    public static bool IsGameSummaryLine(string normalized)
        => normalized.StartsWith("Overall, you ", StringComparison.OrdinalIgnoreCase)
        && normalized.EndsWith(" points this game.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses the numbered persona list out of the "personae available to you" block
    /// (normalized text, between "are:" and "by what name..."). Returns null if the landmark
    /// text isn't present yet (e.g. more output is still arriving).
    /// </summary>
    public static IReadOnlyList<PersonaSlot>? TryParsePersonaSlots(string normalized)
    {
        const string startMarker = "personae available to you are:";
        var startIdx = normalized.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
        if (startIdx < 0)
            return null;
        startIdx += startMarker.Length;

        var endIdx = normalized.IndexOf("by what name", startIdx, StringComparison.OrdinalIgnoreCase);
        if (endIdx < 0)
            return null;

        var body = normalized[startIdx..endIdx];
        // Slot numbers like "(1)" are always sequential in the order listed, so strip them
        // rather than parse them - simpler and immune to whitespace-mangled "( 1 )" variants.
        body = Regex.Replace(body, @"\(\s*\d+\s*\)", string.Empty);

        var slots = new List<PersonaSlot>();
        var slot = 0;
        foreach (var rawToken in body.Split(',', '.'))
        {
            var token = rawToken.Trim();
            if (token.Length == 0)
                continue;
            slot++;
            slots.Add(token.Equals("**Unused**", StringComparison.OrdinalIgnoreCase)
                ? new PersonaSlot(slot, null, true)
                : new PersonaSlot(slot, token, false));
        }

        return slots;
    }

    /// <summary>
    /// Computes the [start, end) line-index range of the real login splash/banner (ASCII logo
    /// etc) within a buffer captured from connection start through the first "Option (H for
    /// help):" prompt. The range starts right after the "&lt;account&gt; logged in on..." line --
    /// unless a "(y/n)" prompt (MOTD-skip, session-usurp, etc) appears before the banner, in which
    /// case it starts right after that prompt (and its bare "y"/"n" answer-echo line, if any)
    /// instead, discarding whatever MOTD/notice text came with it. A "Hit return." pause discards
    /// the notice the same way: the range starts after the last one. The range ends right before
    /// "[Checking mail...]". Returns null if there's nothing left in range (or the "logged in on"
    /// landmark was never seen).
    /// </summary>
    public static (int Start, int End)? ExtractSplashRange(IReadOnlyList<string> plainLines)
    {
        var start = 0;
        for (var i = 0; i < plainLines.Count; i++)
        {
            if (IsLoggedInLine(NormalizeWhitespace(plainLines[i])))
            {
                start = i + 1;
                break;
            }
        }

        for (var i = start; i < plainLines.Count; i++)
        {
            var normalized = NormalizeWhitespace(plainLines[i]);
            if (!IsYesNoPrompt(normalized))
                continue;
            start = i + 1;
            if (start < plainLines.Count && NormalizeWhitespace(plainLines[start]) is "y" or "n")
                start++;   // leftover echo of our answer to the prompt
            break;
        }

        for (var i = plainLines.Count - 1; i >= start; i--)
        {
            if (IsHitReturnPrompt(NormalizeWhitespace(plainLines[i])))
            {
                start = i + 1;
                break;
            }
        }

        var end = plainLines.Count;
        for (var i = start; i < plainLines.Count; i++)
        {
            if (IsCheckingMailLine(NormalizeWhitespace(plainLines[i])))
            {
                end = i;
                break;
            }
        }

        // Trim blank lines at either edge of the range.
        while (start < end && NormalizeWhitespace(plainLines[start]).Length == 0)
            start++;
        while (end > start && NormalizeWhitespace(plainLines[end - 1]).Length == 0)
            end--;

        return start < end ? (start, end) : null;
    }

    /// <summary>String-joined convenience wrapper over <see cref="ExtractSplashRange"/>, for
    /// callers (and tests) that only care about the extracted text, not styling.</summary>
    public static string? ExtractSplash(IReadOnlyList<string> lines)
    {
        var range = ExtractSplashRange(lines);
        if (range is null)
            return null;
        var (start, end) = range.Value;
        var splash = string.Join("\n", lines.Skip(start).Take(end - start)).Trim('\r', '\n', ' ');
        return splash.Length > 0 ? splash : null;
    }

    private static readonly Regex ExaminePersonaRegex = new(
        @"(?<name>[A-Za-z][A-Za-z']*)\s+Score:\s*(?<score>[\d,]+)\s+Played:\s*(?<played>\d+)\s+(?<sex>male|female)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Parses persona summary lines out of the EXAMINE ("e") sub-shell listing (normalized text).
    /// Safe to call incrementally on a growing buffer - returns whatever complete entries have
    /// arrived so far.
    /// </summary>
    public static IReadOnlyList<ExaminePersona> ParseExaminePersonae(string normalized)
    {
        var result = new List<ExaminePersona>();
        foreach (Match m in ExaminePersonaRegex.Matches(normalized))
        {
            // Shell text off the wire. The thousands separator is stripped by hand because the
            // server's is a comma whatever the reader's locale calls one. A figure that does not fit
            // an int is no persona line: the entry is left out rather than thrown on.
            if (!int.TryParse(m.Groups["score"].Value.Replace(",", string.Empty), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var score)
                || !int.TryParse(m.Groups["played"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out var played))
                continue;
            result.Add(new ExaminePersona(m.Groups["name"].Value, m.Groups["sex"].Value.ToLowerInvariant(), score, played));
        }
        return result;
    }
}
