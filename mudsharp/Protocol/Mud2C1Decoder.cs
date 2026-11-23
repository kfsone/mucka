using MudSharp.Models;
using System.Diagnostics;
using System.Text;

namespace MudSharp.Protocol;

/// <summary>
/// Decoder for the MUD2 proprietary C1 binary protocol (lead bytes 0x9B-0xFE).
/// All sequences end with the C255 terminator (0xFF 0xFF).
///
/// Color indexes mapping (internal, not ansi)
///   BLACK=0  RED=1  GREEN=2  YELLOW=3  BLUE=4  MAGENTA=5  CYAN=6  WHITE=7
///   LT_BLACK=8  LT_RED=9  LT_GREEN=10  LT_YELLOW=11  LT_BLUE=12  LT_MAGENTA=13  LT_CYAN=14  LT_WHITE=15
/// </summary>
internal sealed class Mud2C1Decoder
{
    private readonly MudStreamParser _parser;

    // One colour-stack entry: the style plus the semantic scopes this frame opened (C1Scope
    // doc explains the mechanism). Scope lifetime is frame lifetime - SettleScopes() reports
    // scopes whose frames have unwound. IsInitialise marks the frame C00 leaves at the bottom.
    // Code is the C1 code whose dispatch pushed the frame (StyledLine.Codes); null for C00's.
    private readonly record struct ColorFrame(TextStyle Style, C1Scope Opens, bool IsInitialise = false,
        C1Code? Code = null);

    // Color stack: tracks color history for bare FF FF pop()
    private readonly Stack<ColorFrame> _colorStack = new();

    // The code being dispatched, while it is.
    private C1Code? _dispatching;

    /// <summary>The C1 code of the innermost colour frame open, or null when none is but C00's: what
    /// text arriving now is held in (<see cref="StyledLine.Codes"/>).</summary>
    internal C1Code? OpenCode
        => _colorStack.Count > 0 && !_colorStack.Peek().IsInitialise ? _colorStack.Peek().Code : null;

    // Union of the Opens flags of every frame currently on the stack. Maintained by
    // Apply/MoveScopeToTop (set) and SettleScopes (recompute after unwinds).
    private C1Scope _activeScopes;

    /// <summary>True while a frame that opened <paramref name="scope"/> is still on the stack.</summary>
    internal bool HasScope(C1Scope scope) => (_activeScopes & scope) != 0;

    /// <summary>
    /// True while a colour frame other than C00's is on the stack - i.e. some C1 code's styling
    /// is in effect. Text arriving with nothing but the C00 initialise frame (or nothing at all)
    /// is plain, un-coded game output (the parser's plain-text-line Inventory hint keys off this).
    /// On the wire C00 arrives at the options menu and nothing pops its frame, so it is still at
    /// the bottom of the stack for the whole game.
    /// </summary>
    internal bool HasOpenColourFrame
        => _colorStack.Count > 1 || (_colorStack.Count == 1 && !_colorStack.Peek().IsInitialise);

    // C90 colour-catch depths: {C90}{C255} snapshots the stack depth here;
    // {C90}{C01}{C255} (colour throw) unwinds the stack back to the snapshot. The innermost
    // snapshot is also a floor for bare pops: mud2_FE4.txt says "When a catch is issued, the
    // entire colour stack is saved and a new stack is begun; when a throw is issued, the old
    // stack is reinstated", so a surplus FF FF inside a catch cannot unwind a frame (or the
    // C1 scope it opened) that was pushed before the catch.
    private readonly Stack<int> _catchDepths = new();

    // C95 line counter (how many newline-terminated lines remain to collect)
    private int _c95LinesRemaining;

    // The block being collected is 95 02 (account ID, priv level) rather than bare 95's five lines.
    private bool _c95AccountChange;

    // The first FF of the FF FF that closes a C95 block has been absorbed.
    private bool _c95CloseSeenFf;

    // After the C95-logout line's '\n', absorb the trailing 0xFF 0xFF color-terminator
    // that the server appends before returning to Normal.
    private bool _c95LogoutSeenNewline;

    // Which C11 sub-code opened the current StatusPhraseData capture. Set in Dispatch, read in
    // MatchStatusPhrase. The disabling family (11 00 / 11 01) covers blind/deaf/dumb/cripple/glow
    // - only glow is ours, so the bracketed phrase disambiguates it from the ailments.
    private enum C11Capture { EnhanceStart, EnhanceEnd, DisableStart, DisableEnd }
    private C11Capture _c11Capture;

    internal Mud2C1Decoder(MudStreamParser parser) { _parser = parser; }

    // -- Color index constants ----------------------------------------------
    private const int BLACK = 0, RED = 1, GREEN = 2, YELLOW = 3;
    private const int BLUE = 4, MAGENTA = 5, CYAN = 6, WHITE = 7;
    private const int LT_RED = 9, LT_GREEN = 10, LT_YELLOW = 11;
    private const int LT_BLUE = 12, LT_MAGENTA = 13, LT_CYAN = 14, LT_WHITE = 15;

    // The C09 frame's style. The 09 00 speaker frame holds the whole message; the quoted words
    // arrive in an inner 09 01 / 09 02 / 09 03 frame, and an act's or emote's text in an inner
    // 09 04 .. 09 10 frame, which is drawn as part of the speaker. The colours here are the
    // built-in ones; a span with a SpeechPart is drawn in that part's chat colour setting.
    private static TextStyle SpeechStyle(int count, byte b0)
    {
        if (b0 == 0x9B && count <= 1) return Style(YELLOW) with { Speech = SpeechPart.Speaker };
        return b0 switch
        {
            0x9C => Style(LT_YELLOW) with { Speech = SpeechPart.Shout },
            0x9D => Style(LT_YELLOW) with { Speech = SpeechPart.Say },
            0x9E => Style(LT_YELLOW) with { Speech = SpeechPart.Tell },
            >= 0x9F and <= 0xA5 => Style(YELLOW) with { Speech = SpeechPart.Speaker },
            _ => Style(LT_YELLOW),
        };
    }

    // -- Helpers ---------------------------------------------------------------

    /// <summary>
    /// Hint that parts of the player state may have changed (the debounced replacement
    /// for Clio's instant txfes). Suppressed inside FEW/FEI/FEX response contexts -
    /// codes there are part of a probe reply, not a state change.
    ///
    /// Hints are protocol FACTS ("this code implies X may have changed"); MudSession decides
    /// what to actually probe. Stat categories (AllStats subsets) do not fire off-cadence
    /// probes - inline text carries combat deltas and routine FES catches the rest; only
    /// Inventory/WhoList hints trigger reactive probes. Per-code classification (which probes
    /// a code can justify):
    ///   C00/C01 -> none | C02 room-enter -> FEI | C03 items -> FEI | C04/C05 creatures/players -> FEI
    ///   C06 -> none (announcements suffice) | C07/C08 combat -> stats(+FEI for weapon/guard)
    ///   C09 speakers -> FEW-relevant, but FEW rides every beat anyway | C11 spells -> stats
    ///   C13 -> none | C14 weather -> stats | C15..C17 -> none | C18 events -> stats
    ///   C19/C20 -> none.
    /// PLAIN text (no code at all) -> FEI, hinted by the PARSER at line finalisation
    /// (_plainTextOnLine): item-moving command responses ("You drop the sword.") are un-coded.
    /// </summary>
    private void Hint(StaleStats kinds)
    {
        if (_parser.InFewResponseContext || _parser.InFeiResponseContext || _parser.InFexResponseContext)
            return;
        _parser.EmitProbeHint(kinds);
    }

    private static AnsiColor Clr(int ourCode)
        => (AnsiColor)Math.Clamp(ourCode, 0, 15);

    private static TextStyle Style(int fg, int bg = BLACK)
        => new(Clr(fg), Clr(bg));

    private void Apply(int fg, int bg = BLACK, C1Scope opens = C1Scope.None)
        => Apply(Style(fg, bg), opens);

    // The deepest the colour stack grows, and the most colour catches kept. A stream that pushes
    // without popping would otherwise grow both without end.
    private const int ColorStackMaxDepth = 256;
    private const int CatchDepthMax = 64;

    private void Apply(TextStyle s, C1Scope opens = C1Scope.None)
    {
        // At the limit the stack is dropped whole, as C00's init_stack does, and the scopes its
        // frames held end with it.
        if (_colorStack.Count >= ColorStackMaxDepth)
        {
            _colorStack.Clear();
            _catchDepths.Clear();
            SettleScopes();
        }
        // The FIRST frame to open a scope owns it: a nested re-send of the same code (e.g. the
        // inner C09 around a quoted word inside a speaker message) must not re-anchor the scope
        // to the inner frame, or it would end at the inner pop - one level too early.
        opens &= ~_activeScopes;
        _colorStack.Push(new ColorFrame(s, opens, Code: _dispatching));
        _activeScopes |= opens;
        _parser.Ansi.SetStyle(s);
    }

    /// <summary>
    /// Attach <paramref name="scope"/> to the TOP stack frame, stripping it from any earlier
    /// frame first. For scopes whose open decision comes after the colour push (the C01 prompt
    /// gate) - and where, unlike Apply's first-frame-owns rule, a re-open means the previous
    /// container lost its pop and the NEW frame must own the scope (the stale frame would
    /// otherwise keep it alive until the next C00 reset).
    /// </summary>
    private void MoveScopeToTop(C1Scope scope)
    {
        if (_colorStack.Count == 0) return;
        var frames = _colorStack.ToArray();              // enumerates top-first
        _colorStack.Clear();
        for (int i = frames.Length - 1; i >= 0; i--)     // re-push bottom-first
            _colorStack.Push(frames[i] with { Opens = frames[i].Opens & ~scope });
        var top = _colorStack.Pop();
        _colorStack.Push(top with { Opens = top.Opens | scope });
        _activeScopes |= scope;
    }

    // Clamp a raw C99 color byte to a color index: byte - 0x9B (C00 base)
    private static int C99Color(byte b) => Math.Clamp(b - 0x9B, 0, 15);

    // -- Sound helpers (Clio sound.c formula) ---------------------------------

    private static string SoundFile(int n1, int n2 = 255, int n3 = 255)
    {
        if (n3 == 255)
            return n2 == 255
                ? $"sounds/clio.{n1:D2}.wav"
                : $"sounds/clio.{n1:D2}{n2:D2}.wav";
        return $"sounds/clio.{n1:D2}{n2:D2}{n3:D2}.wav";
    }

    // Queued, not emitted: a C1 sound code precedes its line's text on the wire, and the parser
    // drops the queue when the finished line is a self action echo ("OK, you wave.") - see
    // MudStreamParser.FlushPendingLineSounds. Every other line path plays the queue at the
    // line's newline (or at a partial/prompt flush), i.e. within the same network packet.
    private void Sound(int n1, int n2 = 255, int n3 = 255)
        => _parser.QueueLineSound(SoundFile(n1, n2, n3));

    // -- Public entry point ----------------------------------------------------

    /// <summary>
    /// Pop the color stack (Clio pop() on bare FF FF).
    /// Restores the style that was active before the last push, if any.
    /// </summary>
    internal void PopColor()
    {
        _parser.FlushSpan();
        // Inside a colour catch the stack below the catch point belongs to the saved stack: a pop
        // with nothing left above the floor has nothing to unwind (the colour stays as it is).
        if (_catchDepths.Count > 0 && _colorStack.Count <= _catchDepths.Peek())
            return;
        if (_colorStack.Count > 0)
            _colorStack.Pop();
        if (_colorStack.Count > 0)
            _parser.Ansi.SetStyle(_colorStack.Peek().Style);
        // If stack is empty after pop, silently ignore (Clio: if (pop() == -1) { /* commented out */ })

        SettleScopes();

        // Restore style to default when the C1 color stack is fully unwound.
        // Clio ignores this case (pop() == -1, commented out), but we must explicitly reset
        // Ansi.CurrentStyle or subsequent text inherits the last C1 color (e.g. BLUE from
        // the wire prompt preamble, making command echoes appear in prompt color).
        if (_colorStack.Count == 0)
            _parser.Ansi.SetStyle(TextStyle.Default);
    }

    /// <summary>
    /// Scope bookkeeping after any stack unwind (bare FF FF pop, a C90 colour throw popping
    /// several frames at once, or the C00 init_stack reset): recompute which scopes are still
    /// open from the frames themselves and hand any that just ended to the parser, which owns
    /// the end-of-scope actions (flushing FE captures, closing the prompt container, ...).
    /// A scope ends exactly when the frame that opened it leaves the stack - inner nests
    /// returning to the same depth cannot close it early, and a throw or reset that unwinds
    /// several scopes at once closes them all in one call.
    /// </summary>
    private void SettleScopes()
    {
        C1Scope open = C1Scope.None;
        foreach (var frame in _colorStack)
            open |= frame.Opens;
        var closed = _activeScopes & ~open;
        _activeScopes = open;
        if (closed != C1Scope.None)
            _parser.OnC1ScopesClosed(closed);
    }

    /// <summary>
    /// C90+C01 colour throw: restore the colour stack to the depth recorded by the most
    /// recent colour catch (mud2_FE4.txt: "the colour stack is restored to what it was when the
    /// last colour catch was made"). Without this, rainbow wiz names (catch + per-letter
    /// C99 pushes + throw) leave the stack permanently too deep, so the FEW context never
    /// closes and all subsequent terminal output stays suppressed.
    /// </summary>
    private void ThrowToCatch()
    {
        if (_catchDepths.Count == 0) return;   // throw with no preceding catch: ignore
        int depth = _catchDepths.Pop();
        while (_colorStack.Count > depth)
            _colorStack.Pop();
        _parser.Ansi.SetStyle(_colorStack.Count > 0 ? _colorStack.Peek().Style : TextStyle.Default);
        SettleScopes();
    }

    /// <summary>
    /// Process one byte while in a C1-related parser state.
    /// Returns the next <see cref="ParserState"/>.
    /// </summary>
    internal ParserState ProcessByte(byte b, ParserState state, byte lead, List<byte> buf)
        => state switch
        {
            ParserState.C1Seq      => OnC1Seq(b, buf),
            ParserState.C1Data     => OnC1Data(b, buf),
            ParserState.C1Ff1      => OnC1Ff1(b, lead, buf),
            ParserState.FesData    => OnFesData(b, buf),
            ParserState.FesLineTail => OnFesLineTail(b),
            ParserState.FesLineEndPending => OnFesLineEndPending(b, buf),
            ParserState.FewPlayerData   => OnFewPlayerData(b, buf),
            ParserState.PresenceNameData => OnPresenceNameData(b, buf),
            ParserState.StatusPhraseData => OnStatusPhraseData(b, buf),
            ParserState.DreamwordData   => OnDreamwordData(b, buf),
            ParserState.C95Data    => OnC95Data(b, buf),
            ParserState.C95Close   => OnC95Close(b),
            ParserState.C95LogoutLine   => OnC95LogoutLine(b),
            _                      => ParserState.Normal,
        };

    internal void Reset()
    {
        _c95LinesRemaining = 0;
        _c95AccountChange = false;
        _c95CloseSeenFf = false;
        _c95LogoutSeenNewline = false;
        _colorStack.Clear();
        _catchDepths.Clear();
        _activeScopes = C1Scope.None;   // silent: disconnect fires no end-of-scope actions
    }

    /// <summary>
    /// Clear game-mode-specific color state without touching C95 counters.
    /// Called by MudStreamParser.ExitGameMode so the option-menu phase starts with a
    /// clean color stack rather than inheriting residual pushes from the game session.
    /// </summary>
    internal void ResetGameState()
    {
        _colorStack.Clear();
        _catchDepths.Clear();
        _activeScopes = C1Scope.None;   // silent: relog/logout fires no end-of-scope actions
    }

    // -- C1 sequence accumulation ----------------------------------------------

    private static ParserState OnC1Seq(byte b, List<byte> buf)
    {
        if (b == 0xFF) return ParserState.C1Ff1;
        buf.Add(b);
        return ParserState.C1Data;
    }

    private const int C1BufMaxBytes = 8192;

    private static ParserState OnC1Data(byte b, List<byte> buf)
    {
        if (b == 0xFF) return ParserState.C1Ff1;
        buf.Add(b);
        if (buf.Count > C1BufMaxBytes)
        {
            buf.Clear();
            return ParserState.Normal;
        }
        return ParserState.C1Data;
    }

    private ParserState OnC1Ff1(byte b, byte lead, List<byte> buf)
    {
        if (b == 0xFF)
        {
            // C255 complete - dispatch and clear buf. Every frame the dispatch pushes is that code's.
            _dispatching = C1Code.Of(lead, buf.Count > 0 ? buf[0] : C1Code.FirstLead);
            var next = Dispatch(lead, buf);
            _dispatching = null;
            buf.Clear();
            return next;
        }
        // False alarm: the first 0xFF was payload, keep accumulating
        buf.Add(0xFF);
        buf.Add(b);
        if (buf.Count > C1BufMaxBytes)
        {
            buf.Clear();
            return ParserState.Normal;
        }
        return ParserState.C1Data;
    }

    // -- FES data state (after C12+C08+C01+C255) -------------------------------

    // mud2_FE4.txt documents 14 FES fields (stamina ... "minutes to next reset"); the wire
    // carries a 15th, the weather character.
    private const int FesDocumentedFields = 14;
    private const int FesExpectedFields = 15;
    private const int FesMaxBufBytes = 1024;
    private const int C95MaxBufBytes = 4096;

    private ParserState OnFesData(byte b, List<byte> buf)
    {
        // The data line ends at the first '\r' or '\n' once all 15 fields are present (the
        // wire's trailing weather field); after exactly the documented 14 it waits on the next
        // significant byte to tell a missing weather from a wrap (see below).
        // Both checks are required: on narrow terminals the server wraps the line
        // mid-stream (the plain-text content is ~51 chars; a phone may be <52 cols
        // wide), so a line ending before all fields are present is a wrap - keep
        // collecting. And in client mode the server can end the line with a bare CR
        // ("\r\0") with the C255 pop, prompt container and FEW/FEI responses following
        // immediately - waiting for a '\n' would swallow them all into this buffer.
        if (b is (byte)'\r' or (byte)'\n')
        {
            int fields = FesFieldCount(buf);
            if (buf.Count < FesMaxBufBytes && fields < FesExpectedFields)
            {
                // Wrap point: substitute a separator so adjacent fields stay apart even
                // when the wrap is a plain CRLF without the telnet CR-NUL's NUL byte.
                // Duplicate separators are harmless (RemoveEmptyEntries).
                buf.Add((byte)' ');
                // Exactly the documented 14: either the end of a weatherless line or a wrap
                // just before the weather field - the next significant byte says which.
                return fields == FesDocumentedFields ? ParserState.FesLineEndPending : ParserState.FesData;
            }

            ParseAndEmitFes(buf);
            buf.Clear();
            Apply(WHITE, BLACK);
            return ParserState.FesLineTail;
        }
        buf.Add(b);
        if (buf.Count > FesMaxBufBytes)
        {
            ParseAndEmitFes(buf);
            buf.Clear();
            Apply(WHITE, BLACK);
            return ParserState.FesLineTail;
        }
        return ParserState.FesData;
    }

    // Absorb the remainder of the FES line ending after the parse checkpoint: the NUL of
    // the telnet CR-NUL pair, and the '\r'/'\n' when the server sends a full CRLF. Exits
    // at the '\n' (logical end of line) or hands back the first unrelated byte.
    private ParserState OnFesLineTail(byte b)
    {
        if (b is 0x00 or (byte)'\r')
            return ParserState.FesLineTail;
        if (b != '\n')
            _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // A line break after exactly 14 fields. The rest of the line ending (CR, NUL, LF, a space)
    // is absorbed; printable text next is the wrapped weather field, so collecting resumes;
    // anything else - on the wire the FF FF pop and the prompt container follow the FES line -
    // means the line was complete without it.
    private ParserState OnFesLineEndPending(byte b, List<byte> buf)
    {
        if (b is 0x00 or 0x20 or (byte)'\r' or (byte)'\n')
            return ParserState.FesLineEndPending;
        if (b is > 0x20 and < 0x7F)
        {
            buf.Add(b);
            return ParserState.FesData;
        }
        ParseAndEmitFes(buf);
        buf.Clear();
        Apply(WHITE, BLACK);
        _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // Number of space-separated fields in the visible ASCII portion of the FES buffer.
    private static int FesFieldCount(List<byte> buf)
    {
        bool skipNext = false;
        bool inField = false;
        int count = 0;
        foreach (var bv in buf)
        {
            if (skipNext) { skipNext = false; continue; }  // byte after 0xFE C99 marker
            if (bv == 0xFE) { skipNext = true; continue; }
            if (bv >= 0x9B || bv == 0xFF) continue;        // C1 leads and C255 bytes
            // NUL is a separator like space: it is the telnet CR-NUL residue at a wrap
            // point, and ParseAndEmitFes converts it to a space for field splitting.
            if (bv is 0x20 or 0x00)
            {
                if (inField) count++;
                inField = false;
            }
            else if (bv >= 0x21)
            {
                inField = true;
            }
        }
        if (inField) count++;
        return count;
    }

    // The most bytes of a player name (a WHO-list entry, a presence name) that are captured. What is
    // displayed is not cut.
    private const int PlayerNameMaxBytes = 128;

    // -- FEW player-name data state (after WHO-list color code + C255) --------

    private ParserState OnFewPlayerData(byte b, List<byte> buf)
    {
        if (b >= 0x20 && b < 0x7F)
        {
            // Inside a FEW probe response the names are machine data for the who-panel
            // only; everywhere else (login Players list, manual qw/who) they are part
            // of the visible output and must be displayed as well as captured.
            if (!_parser.InFewResponseContext)
                _parser.EmitChar((char)b);
            if (buf.Count < PlayerNameMaxBytes)
                buf.Add(b);
            return ParserState.FewPlayerData;
        }
        // A C1 colour sequence inside the name (e.g. the C90 catch + per-letter C99
        // colours + C90 throw of a rainbow wiz name): hand the partial name to the
        // parser so the remaining segments accumulate across the colour codes via
        // EmitChar; the name completes at the line's '\n'. 0xFF is NOT a continuation -
        // a bare FF FF pop is the normal end-of-name terminator (handled below).
        if (b >= 0x9B && b <= 0xFE)
        {
            _parser.BeginFewNameContinuation(
                Encoding.ASCII.GetString(buf.ToArray()),
                _parser.Ansi.CurrentStyle.Foreground);
            buf.Clear();
            _parser.QueueReprocessByte(b);
            return ParserState.Normal;
        }
        if (buf.Count > 0)
        {
            var name = Encoding.ASCII.GetString(buf.ToArray()).Trim();
            buf.Clear();
            if (name.Length > 0)
                _parser.EmitFewPlayer(name, _parser.Ansi.CurrentStyle.Foreground);
        }
        _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // -- Presence-name data state (after a C05 presence code) -----------------
    // The C05 presence variants (here/arriving/departing/visible/invisible/fleeing)
    // bracket a player name who is demonstrably online. Capture it - passing the text
    // through to the display unchanged - and hand it to the session so it can mark the
    // who list stale when the name is missing from its cache.

    private ParserState OnPresenceNameData(byte b, List<byte> buf)
    {
        if (b >= 0x20 && b < 0x7F)
        {
            _parser.EmitChar((char)b);
            if (buf.Count < PlayerNameMaxBytes)
                buf.Add(b);
            return ParserState.PresenceNameData;
        }
        // An embedded C1 colour sequence (e.g. a rainbow wiz name): abandon the
        // presence check - the text so far has already been displayed - and let the
        // colour code process normally.
        if (b >= 0x9B && b <= 0xFE)
        {
            buf.Clear();
            _parser.QueueReprocessByte(b);
            return ParserState.Normal;
        }
        if (buf.Count > 0)
        {
            var name = Encoding.ASCII.GetString(buf.ToArray()).Trim();
            buf.Clear();
            if (name.Length > 0)
                _parser.EmitPresenceName(name);
        }
        _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // -- Status-phrase data state (after a C11 enhance start/end code) --------
    // Accumulate the bracketed effect phrase while still displaying it normally (the
    // message is player-visible), then resolve it to a StatusEffectChange at the code's
    // terminating C255 / line ending.

    private ParserState OnStatusPhraseData(byte b, List<byte> buf)
    {
        if (b >= 0x20 && b < 0x7F)
        {
            _parser.EmitChar((char)b);   // keep the message on screen
            if (buf.Count < StatusPhraseMaxBytes)
                buf.Add(b);
            return ParserState.StatusPhraseData;
        }
        // The server wraps the phrase at the terminal width inside the bracket. Captured at 44
        // columns: A6 9D FF FF "You have suddenly and magically become" 0D 0D 0A "stronger!" FF FF.
        // The wrap is displayed as the normal state would display it, and read as one space.
        if (b is (byte)'\r' or (byte)'\n' or 0 && buf.Count is > 0 and < StatusPhraseMaxBytes)
        {
            _parser.EmitChar((char)b);
            if (buf[^1] != (byte)' ')
                buf.Add((byte)' ');
            return ParserState.StatusPhraseData;
        }
        if (buf.Count > 0)
        {
            var phrase = Encoding.ASCII.GetString(buf.ToArray());
            buf.Clear();
            var change = MatchStatusPhrase(phrase, _c11Capture);
            if (change is not null)
                _parser.EmitStatusEffect(change);
        }
        _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // A bracket that is never closed stops collecting here rather than reading on across lines.
    private const int StatusPhraseMaxBytes = 160;

    // -- Phrase tables (matched only inside a C11 bracket - bounded, never a stream scan) --

    // 11 02 enhance START: comparative-adjective phrases. Full needles are mutually distinct.
    private static readonly (string Needle, StatusEffectKind Kind, EffectSign Sign)[] StartPhrases =
    [
        ("stronger",    StatusEffectKind.Strength,  EffectSign.Buff),
        ("weaker",      StatusEffectKind.Strength,  EffectSign.Debuff),
        ("more adroit", StatusEffectKind.Dexterity, EffectSign.Buff),
        ("less adroit", StatusEffectKind.Dexterity, EffectSign.Debuff),
        ("fitter",      StatusEffectKind.Stamina,   EffectSign.Buff),
        ("less fit",    StatusEffectKind.Stamina,   EffectSign.Debuff),
    ];

    // 11 03 enhance END: "[Some of] your magical <noun> has worn off". Matched by noun.
    // ORDER MATTERS: "unfitness" contains "fitness", so it must be tested first.
    // Buff nouns follow no single rule: STR/DEX use the stat name (strength/dexterity) but
    // STA uses "fitness" (the refresh/drain spells are themed around fitness, not stamina).
    // All six confirmed from session captures.
    private static readonly (string Needle, StatusEffectKind Kind, EffectSign Sign)[] EndPhrases =
    [
        ("unfitness",   StatusEffectKind.Stamina,   EffectSign.Debuff), // confirmed (drain)
        ("fitness",     StatusEffectKind.Stamina,   EffectSign.Buff),   // confirmed (refresh)
        ("weakness",    StatusEffectKind.Strength,  EffectSign.Debuff), // confirmed (weaken)
        ("clumsiness",  StatusEffectKind.Dexterity, EffectSign.Debuff), // confirmed (clumsify)
        ("dexterity",   StatusEffectKind.Dexterity, EffectSign.Buff),   // confirmed (dex)
        ("strength",    StatusEffectKind.Strength,  EffectSign.Buff),   // confirmed (str)
    ];

    // Affliction START phrases (11 00, disabling), keyword-matched to supply a tooltip line.
    // "gone deaf"/"gone blind" confirmed; dumb/cripple wording is a guess - a miss just falls
    // back to the hardcoded tooltip, never mis-attributes.
    private static readonly (string Needle, StatusEffectKind Kind)[] AfflictionPhrases =
    [
        ("deaf",    StatusEffectKind.Deaf),
        ("blind",   StatusEffectKind.Blind),
        ("dumb",    StatusEffectKind.Dumb),
        ("cripple", StatusEffectKind.Crippled),
    ];

    /// <summary>
    /// Resolve a C11-bracketed phrase to a status-effect change, or null if it's not one we track
    /// (an ailment start/end, an unrecognised spell, etc.).
    /// </summary>
    private static StatusEffectChange? MatchStatusPhrase(string phrase, C11Capture capture)
    {
        var msg = phrase.Trim();

        // TARGET GATE. The C11 spell codes fire for an effect landing on ANYONE in the room -
        // NPCs and other players, not just us - and the phrase is the only target signal. Every
        // status icon we track is about the LOCAL player, so a spell cast on a mob must not light
        // one up. Self-phrases always begin "You " / "Your " (partial wear-offs "Some of your ");
        // effects on others read "The zombie1 is now less adroit!", "Someone has gone blind!", or
        // "<name> ... has become crippled!". All forms confirmed from session captures.
        if (!IsSelfPhrase(msg))
            return null;

        switch (capture)
        {
            // Disabling family: glow + the afflictions (blind/deaf/dumb/cripple). Glow's on/off is
            // ours ("glowing"); the icons for the afflictions are FES-driven, so their start is
            // surfaced for its tooltip line and their end (11 01) says nothing the FES flag does not
            // - with one exception, blindness, below.
            case C11Capture.DisableStart when phrase.Contains("glowing", StringComparison.Ordinal):
                return new StatusEffectChange(StatusEffectKind.Glow, EffectSign.Buff, EffectTransition.Started, msg);
            case C11Capture.DisableEnd when phrase.Contains("glowing", StringComparison.Ordinal):
                return new StatusEffectChange(StatusEffectKind.Glow, EffectSign.Buff, EffectTransition.FullyWoreOff, msg);
            // "You have suddenly and magically regained your sight!" (verbatim, 22 occurrences).
            // Reported although the icon does not need it, because the combat tracker's
            // anonymous-opponent rule turns on whether the PLAYER can see and this is the earliest
            // statement that sight is back - the FES flag agrees up to a heartbeat later. Keyed on
            // "sight": the affliction table's own needles describe the START wordings and none of
            // them appears in this sentence. The creature-side "The man has regained his
            // visibleness!" cannot reach here - it is not a self-phrase, and carries no "sight".
            case C11Capture.DisableEnd when phrase.Contains("sight", StringComparison.Ordinal):
                return new StatusEffectChange(StatusEffectKind.Blind, EffectSign.Buff, EffectTransition.FullyWoreOff, msg);
            case C11Capture.DisableStart:
                foreach (var (needle, kind) in AfflictionPhrases)
                    if (phrase.Contains(needle, StringComparison.Ordinal))
                        return new StatusEffectChange(kind, EffectSign.Buff, EffectTransition.Started, msg);
                return null;
            case C11Capture.DisableEnd:
                return null;   // deaf/dumb/cripple cleared - the FES flag hides the icon on its own

            case C11Capture.EnhanceStart:
                foreach (var (needle, kind, sign) in StartPhrases)
                    if (phrase.Contains(needle, StringComparison.Ordinal))
                        return new StatusEffectChange(kind, sign, EffectTransition.Started, msg);
                return null;

            case C11Capture.EnhanceEnd:
                foreach (var (needle, kind, sign) in EndPhrases)
                    if (phrase.Contains(needle, StringComparison.Ordinal))
                    {
                        // "Some of your magical X has worn off" = a level bled off but active;
                        // "Your magical X has worn off" = fully cleared.
                        var t = phrase.Contains("Some of", StringComparison.Ordinal)
                            ? EffectTransition.PartiallyWoreOff : EffectTransition.FullyWoreOff;
                        return new StatusEffectChange(kind, sign, t, msg);
                    }
                return null;

            default:
                return null;
        }
    }

    // The phrase describes an effect on the local player. Self-phrases begin "You " (starts:
    // "You have suddenly and magically become stronger!") or "Your " (wear-off: "Your magical
    // strength has worn off."); partial wear-offs begin "Some of your ". The trailing space
    // anchors a word boundary so a player named e.g. "Youssef" ("Youssef is now ...") is not
    // mistaken for "You".
    private static bool IsSelfPhrase(string trimmed)
        => trimmed.StartsWith("You ", StringComparison.Ordinal)
        || trimmed.StartsWith("Your ", StringComparison.Ordinal)
        || trimmed.StartsWith("Some of your ", StringComparison.Ordinal);

    // -- Dreamword data state (after C15+C00+C00+C255) ------------------------

    private ParserState OnDreamwordData(byte b, List<byte> buf)
    {
        if (b >= (byte)'a' && b <= (byte)'z' && buf.Count < 14)
        {
            buf.Add(b);
            return ParserState.DreamwordData;
        }

        // End of dreamword - emit and reprocess the terminating byte.
        // C (BLACK/CYAN) was already pushed onto the stack when we entered DreamwordData;
        // do NOT call Apply again or the stack will have an extra entry that the server's
        // subsequent \xFF\xFF pop cannot balance, leaving CYAN active for the rest of the line.
        if (buf.Count > 0)
        {
            var word = Encoding.ASCII.GetString(buf.ToArray());
            foreach (var ch in word)
                _parser.EmitChar(ch);
            _parser.EmitDreamwordChanged(word);
            buf.Clear();
        }
        _parser.QueueReprocessByte(b);
        return ParserState.Normal;
    }

    // -- C95 client-mode data (after C95+C255) ---------------------------------

    private ParserState OnC95Data(byte b, List<byte> buf)
    {
        buf.Add(b);
        if (buf.Count > C95MaxBufBytes)
        {
            buf.Clear();
            _c95LinesRemaining = 0;
            _c95AccountChange = false;
            return ParserState.Normal;
        }
        if (b == '\n' && --_c95LinesRemaining <= 0)
        {
            var data = Encoding.ASCII.GetString(buf.ToArray());
            buf.Clear();
            var lines = data.Split('\n');
            if (_c95AccountChange)
            {
                // 95 02: account ID, priv level
                _c95AccountChange = false;
                _ = int.TryParse(lines[1].TrimEnd('\r', '\0'), out int newPrivs);
                _parser.SetAccountInfo(lines[0].TrimEnd('\r', '\0'), newPrivs);
            }
            else
            {
                _parser.EmitClientMode(data);
                // Parse Rule A fields: licence, minclient, maxclient, account, privs
                if (lines.Length >= 5)
                {
                    var accountId = lines[3].TrimEnd('\r', '\0');
                    _ = int.TryParse(lines[4].TrimEnd('\r', '\0'), out int privs);
                    _parser.SetAccountInfo(accountId, privs);
                }
            }
            _c95CloseSeenFf = false;
            return ParserState.C95Close;
        }
        return ParserState.C95Data;
    }

    // The FF FF after a C95 block's last line closes the code. C95 pushes no colour frame, so
    // it must not reach PopColor, where it would unwind a frame pushed before the block. Every
    // bare 95 and 95 02 block on the wire ends this way; anything else is handed back.
    private ParserState OnC95Close(byte b)
    {
        if (!_c95CloseSeenFf)
        {
            if (b == 0xFF)
            {
                _c95CloseSeenFf = true;
                return ParserState.C95Close;
            }
            _parser.QueueReprocessByte(b);
            return ParserState.Normal;
        }
        _c95CloseSeenFf = false;
        if (b == 0xFF)
            return ParserState.Normal;
        // A lone FF: hand both bytes back as Normal would have read them.
        _parser.QueueReprocessByte(b);
        return ParserState.Ff1;
    }

    // -- C95 account-logout line (after C95+C03+C255) -------------------------

    private ParserState OnC95LogoutLine(byte b)
    {
        if (_c95LogoutSeenNewline)
        {
            // Absorb trailing 0xFF bytes (color-terminator) the server appends after the line.
            if (b == 0xFF) return ParserState.C95LogoutLine;
            _c95LogoutSeenNewline = false;
            _parser.QueueReprocessByte(b);
            return ParserState.Normal;
        }
        if (b == '\n')
        {
            _c95LogoutSeenNewline = true;
            return ParserState.C95LogoutLine;
        }
        return ParserState.C95LogoutLine;
    }

    // -- C1 dispatch -----------------------------------------------------------

    /// <summary>
    /// Dispatch based on the C1 lead byte and accumulated payload.
    /// All callers must clear <paramref name="buf"/> after this returns (done in OnC1Ff1).
    /// Returns the next ParserState (Normal, or a data-collection sub-state).
    /// </summary>
    private ParserState Dispatch(byte lead, List<byte> buf)
    {
        _parser.FlushSpan();

        // A missing trailing parameter reads as 00 (0x9B): the codes are hierarchical, so a bare
        // 09 is 09 00 "Speaker of a message", and MUD-FECodes.txt's handleCode takes the
        // param[1]==0 branch for it. Guards that must also match the bare form test `count <= 1`.
        int count = buf.Count;
        byte b0 = count > 0 ? buf[0] : (byte)0x9B;
        byte b1 = count > 1 ? buf[1] : (byte)0x9B;

        switch (lead)
        {
            // -- C00 (0x9B): init_stack -> reset to WHITE/BLACK -----------------
            // "Initialise. This is transmitted whenever a program is forked or terminated"
            // (MUD-FECodes.txt). On the wire it arrives at the options menu and its frame is
            // never popped, so it sits at the bottom of the stack all game; IsInitialise lets
            // HasOpenColourFrame read text under it as plain. C1 sequences do not advance the
            // display column, so _atLineStart is untouched here and everywhere else in
            // Dispatch - only text characters clear it.
            case 0x9B:
                _colorStack.Clear();
                _catchDepths.Clear();   // the catch floors index frames that no longer exist
                _colorStack.Push(new ColorFrame(Style(WHITE, BLACK), C1Scope.None, IsInitialise: true));
                _parser.Ansi.SetStyle(_colorStack.Peek().Style);
                SettleScopes();   // the reset ends every open scope, with end-of-scope actions
                return ParserState.Normal;

            // -- C01 (0x9C): the prompt family - BLUE or LT_BLUE --------------
            // Code 01 is "invisibility brackets around the prompt" (mud2_fe4 section codes):
            // {C01}{C255}                 -> BLUE/BLACK; in game mode this is the OUTER
            //                               container that wraps the ENTIRE prompt
            // {C01}{C01..C03}{C255}       -> LT_BLUE/BLACK + enter game mode; the inner
            //                               prompt core (01 01 wiz / 01 02 mortal / 01 03 wiz-set)
            // {C01}{C04}{C255}|{C01}{C05}{C255} -> BLUE/BLACK (snoop/aux prompt indicators)
            //
            // "The prompt" is contextual - it is everything inside the outer container,
            // not just the '*': '(*)' when invisible, plus snoop/rank indicators. The
            // outer push therefore opens the C1Scope.Prompt scope on its own frame; when
            // that frame unwinds, OnC1ScopesClosed shows/discards the capture per Clio's
            // prompt_allowed gate (telnet.l:438-444).
            case 0x9C:
            {
                bool isGameModeVariant = b0 is 0x9C or 0x9D or 0x9E;
                bool wasAlreadyInGameMode = _parser.InGameMode;
                Apply(isGameModeVariant ? LT_BLUE : BLUE, BLACK);
                if (isGameModeVariant)
                    _parser.EnterGameMode();
                if (wasAlreadyInGameMode)
                {
                    if (b0 == 0x9B)
                    {
                        // Bare {C01}{C255} (or 01 00): the outer prompt container. Capture until its frame
                        // pops. Re-entering while a container is still open means the previous
                        // one lost its pop - MoveScopeToTop re-anchors the scope to this frame
                        // and the parser restarts the capture.
                        MoveScopeToTop(C1Scope.Prompt);
                        _parser.EnterPromptContext();
                    }
                    else if (isGameModeVariant && !_parser.InPromptContext)
                    {
                        // Inner prompt core with no outer container: capture just this
                        // code's own extent so a bare {C01}{C02}{C255}*{C255} still gates.
                        MoveScopeToTop(C1Scope.Prompt);
                        _parser.EnterPromptContext();
                    }
                }
                return ParserState.Normal;
            }

            // -- C02 (0x9D): GREEN shades + game-mode entry --------------------
            // {C02}{C00}{C255} (or bare {C02}{C255}) -> BLACK/GREEN
            // {C02}{C01}{C255} -> LT_GREEN/BLACK + enter game mode
            // {C02}{C02}{C255} -> GREEN/BLACK
            case 0x9D:
                switch (b0)
                {
                    case 0x9B when count <= 1:
                        Apply(BLACK, GREEN);
                        _parser.NoteRoomIdFrame();
                        break;
                    case 0x9C when count == 1:
                        Apply(LT_GREEN, BLACK);
                        _parser.EnterGameMode();
                        // A "[id]" tag from the room-id task may already be on the line.
                        if (!_parser.AtLineStart && _parser.TryConsumeRoomIdPrefix())
                            _parser.SetLineStart();
                        // Fire RoomEntered if C02+C01 arrived at line start (column 0).
                        // This applies on game-entry too - the first C02+C01 from the server
                        // is the room-short line for the room the player logged in to.
                        // ClearLineStart() prevents a second consecutive C02+C01 on the same
                        // line from double-firing. SetPendingRoomShort() is read at '\n' emission
                        // to gate RoomShortReady - only fired for line-start room shorts.
                        if (_parser.AtLineStart)
                        {
                            _parser.ClearLineStart();
                            _parser.EmitRoomEntered();
                            _parser.SetPendingRoomShort();
                            // A new room means new room contents - refresh the Here list without
                            // waiting for the next FEI-carrying beat.
                            Hint(StaleStats.Inventory);
                        }
                        break;
                    case 0x9D when count == 1:
                        // C02.02 opens the room long-description scope, which lasts until this
                        // frame unwinds (see C1Scope).
                        Apply(GREEN, BLACK, opens: C1Scope.LongDesc);
                        break;
                    default:
                        Apply(WHITE, BLACK);
                        break;
                }
                return ParserState.Normal;

            // -- C03 (0x9E): CYAN / LT_CYAN (room/location variants) ----------
            // {C03}{C00..}{C255} (features, and bare {C03}{C255}) -> GREEN/BLACK
            // {C03}{C01..}{C255} (non-treasure)                  -> CYAN/BLACK
            // {C03}{C02..}{C255} / {C03}{C03..}{C255} (trinkets, treasure) -> LT_CYAN/BLACK
            case 0x9E:
                // C1Scope.ListedObject on every C03 variant: its only job is to mask an object's name
                // out of an enclosing creature sentence (see C1Scope.ListedObject), and an object is an
                // object whichever of the four classes it is in.
                if (b0 == 0x9B)                         Apply(GREEN,    BLACK, opens: C1Scope.ListedObject);
                else if (b0 == 0x9C)                    Apply(CYAN,     BLACK, opens: C1Scope.ListedObject);
                else                                    Apply(LT_CYAN,  BLACK, opens: C1Scope.ListedObject);
                // Items arriving (03 0x 02) or departing (03 0x 03) change the room
                // contents of the FEI inventory list.
                if (count == 2 && b0 is >= 0x9B and <= 0x9E && b1 is 0x9D or 0x9E)
                    Hint(StaleStats.Inventory);
                return ParserState.Normal;

            // -- C04 (0x9F): MAGENTA / LT_MAGENTA -----------------------------
            // {C04}{C00}{C06}{C255} -> MAGENTA/BLACK   + WHO-list creature name follows
            // {C04}{C01}{C06}{C255} -> LT_MAGENTA/BLACK + WHO-list wiz-creature name follows
            // {C04}{C01}{C255} or {C04}{C01}..{C255} -> LT_MAGENTA/BLACK
            // everything else -> MAGENTA/BLACK
            case 0x9F:
                // The presence variants (04 0x 01..05: here, arriving, departing, becoming visible,
                // becoming invisible) bracket a sentence about a creature IN THE ROOM. Captured so the
                // Here list can tell a creature from an object - see C1Scope.CreatureText. The WHO-list
                // variants (06..08) are excluded: they name creatures in a list, not in this room.
                Apply(b0 == 0x9C ? LT_MAGENTA : MAGENTA, BLACK,
                    opens: count == 2 && b0 is 0x9B or 0x9C && b1 is >= 0x9C and <= 0xA0
                        ? C1Scope.CreatureText
                        : C1Scope.None);
                // Creatures arriving/departing/(in)visible (04 0x 02..08) change the
                // room contents of the FEI inventory list.
                if (count == 2 && b0 is 0x9B or 0x9C && b1 is >= 0x9D and <= 0xA3)
                    Hint(StaleStats.Inventory);
                // 04 0x 05 - "Normal creatures becoming invisible". Tag the line, because MUD2 does
                // not stop reporting a creature it has made invisible, it stops NAMING it: every
                // subsequent combat line about it says "someone" instead. CombatTracker needs to
                // know this arrived to put the name back, and the code says so whatever the
                // sentence turns out to be. See LineKind.CreatureInvisible.
                if (count == 2 && b0 is 0x9B or 0x9C && b1 == 0xA0)
                    _parser.SetPendingKind(LineKind.CreatureInvisible);
                return count == 2 && b1 == 0xA1 ? ParserState.FewPlayerData : ParserState.Normal;

            // -- C05 (0xA0): RED / LT_RED / LT_YELLOW (combat/damage) ---------
            // {C05}{C00}{C06}{C255} -> RED/BLACK    + WHO-list mortal name follows
            // {C05}{C01}{C06}{C255} -> LT_RED/BLACK + WHO-list wiz name follows
            // {C05}{C00+variants}{C255} -> RED/BLACK (except C00+C09 -> LT_YELLOW)
            // {C05}{C01+variants}{C255} -> LT_RED/BLACK (except C01+C09 -> LT_YELLOW)
            case 0xA0:
                if (count == 2 && b1 == 0xA1)                    // C00/C01+C06: WHO-list player
                {
                    Apply(b0 == 0x9C ? LT_RED : RED, BLACK);
                    return ParserState.FewPlayerData;
                }
                if (count == 2 && b0 == 0x9B && b1 == 0xA4) Apply(LT_YELLOW, BLACK);  // C00+C09
                else if (count == 2 && b0 == 0x9C && b1 == 0xA4) Apply(LT_YELLOW, BLACK); // C01+C09
                else if (b0 == 0x9C) Apply(LT_RED, BLACK);
                else Apply(RED, BLACK);
                // Presence variants (05 0x: 01 here, 02 arriving, 03 departing, 04 visible,
                // 05 invisible, 10 fleeing) bracket the name of a player who is demonstrably
                // online - capture it for the who-list staleness check. All but "here" also
                // change the room's visible occupants, so the FEI room list is dirty too.
                if (count == 2 && b0 is 0x9B or 0x9C && b1 is 0x9D or 0x9E or 0x9F or 0xA0 or 0xA5)
                    Hint(StaleStats.Inventory);
                if (count == 2 && b0 is 0x9B or 0x9C
                    && b1 is 0x9C or 0x9D or 0x9E or 0x9F or 0xA0 or 0xA5
                    && _parser.InGameMode && !_parser.InFewResponseContext)
                    return ParserState.PresenceNameData;
                return ParserState.Normal;

            // -- C06 (0xA1): LT_BLUE (magical/special) + txfes ---------------
            // Exception: {C06}{C06}{C255} ("Something magical") -> LT_BLUE only, no txfes (Clio:581-584)
            // All other variants -> txfes (Clio:562-580)
            // All variants -> sound(6) (Clio sound.c)
            case 0xA1:
                Apply(LT_BLUE, BLACK);
                // No probe hint: C06 announcements (Clio txfes'd these) describe events that need
                // no negation by polling.
                // C06 C04 = "Auto reset initiated, you have 120 seconds to finish up" (Bartle: 06 04).
                // The reset is now precisely timed from this instant - signal the reset projection.
                if (count == 1 && b0 == 0x9F)
                    _parser.EmitAutoResetInitiated();
                // C06 C06 = "Something magical is happening." (Bartle: 06 06). On the wire this is
                // the reset LANDING, not another warning: in both timed captures it arrives at
                // warning + 119.995 s / + 119.997 s - i.e. exactly the 120 s the C06 C04 message
                // promised - as the last in-world line, immediately followed by "(Persona saved on
                // N)." and then, ~200 ms later, the "Option (H for help): " shell prompt. Two
                // observations; there is no third and no counter-example in the corpus, and Bartle's
                // own wording for the code is generic, so the consumer corroborates it against the
                // reset countdown rather than trusting it alone (see MudSession.OnWorldResetLanded).
                // Clio's own special-casing of this one C06 variant - the only one it does NOT
                // txfes - agrees that there is nothing left to ask the server about here.
                if (count == 1 && b0 == 0xA1)
                    _parser.EmitWorldResetLanded();
                Sound(6);
                return ParserState.Normal;

            // -- C07 (0xA2): RED/BLACK + stamina hint (isolated hits) --------
            // All C07 variants trigger txfes in Clio (telnet.l:587-620); isolated hits
            // change stamina, and the server usually follows with an inline "(sta/max)"
            // line - the debounced hint lets that update land before any probe.
            // Sound payload: count==0 -> 070000, count==1 -> 07NN, count==2 -> 07NNMM (Clio sound.c)
            case 0xA2:
                Apply(RED, BLACK);
                Hint(StaleStats.Stamina);
                switch (count)
                {
                    case 0: Sound(7, 0, 0); break;
                    case 1: Sound(7, b0 - 0x9B); break;
                    case 2: Sound(7, b0 - 0x9B, b1 - 0x9B); break;
                }
                return ParserState.Normal;

            // -- C08 (0xA3): RED / WHITE / BLACK+RED (combat/death) ------------
            // {C08}{C01}{C255}|{C08}{C03}{C255} -> LT_RED/BLACK + txfes
            // {C08}{C255}|{C08}{C00/C02/C04}{C255} -> RED/BLACK  (plain, NO txfes - Clio:633-636)
            // {C08}{C05..C07/C09}{C255} -> WHITE/BLACK
            // {C08}{C08}{C255} -> BLACK/RED + txfes
            // {C08}{C10..C12}{C255} -> RED/BLACK + txfes
            // {C08}{C13}{C255} -> BLACK/RED
            case 0xA3:
                switch (b0)
                {
                    case 0x9C or 0x9E:         Apply(LT_RED,  BLACK); break;  // C01, C03
                    case 0x9B or 0x9D or 0x9F: Apply(RED,     BLACK); break;  // C00, C02, C04
                    case 0xA0 or 0xA1 or 0xA2 or 0xA4: Apply(WHITE, BLACK); break; // C05,C06,C07,C09
                    case 0xA3:                 Apply(BLACK,   RED);   break;  // C08
                    case 0xA5 or 0xA6 or 0xA7: Apply(RED,    BLACK); break;  // C10,C11,C12
                    case 0xA8:                 Apply(BLACK,   RED);   break;  // C13
                    default:                   Apply(RED,     BLACK); break;
                }
                // C10/C11/C12 are the three fight ENDS (withdraw / flee / other). Tag the line, so
                // CombatTracker learns that a fight ended from the protocol rather than from the
                // sentence: every unmatched-wording bug in that file - a creature's failed flee, the
                // player's failed flee, "You can fight the wyvern no longer." naming a creature where
                // every capture had a pronoun - arrived correctly coded and was missed anyway. The
                // code cannot say WHICH creature, which is why the prose still matters; see
                // LineKind.FightEnd.
                if (count == 1 && b0 is 0xA5 or 0xA6 or 0xA7)
                    _parser.SetPendingKind(LineKind.FightEnd);
                // And the start, the same way: 08 "Fight starts", which arrives as 08 00 - see
                // LineKind.FightStart. This is what lets an opponent the player cannot see open
                // its own fight: "Someone is about to attack you." carries it like every other start.
                if (count <= 1 && b0 == 0x9B)
                    _parser.SetPendingKind(LineKind.FightStart);
                // Stamina hints: C00 (fight starts - 08 00 on the wire, or bare 08), C03 (they
                // hit you - usually followed by an inline "(sta/max)" that cancels the probe),
                // C05 (weapon change), C08 (you killed them), C10/C11/C12 (fight ends).
                // NOT C01/C02/C04 (your hits and misses either way don't change YOUR
                // stats - Clio txfes'd C01 but that just spammed probes every swing).
                // Inventory hints: C05 (weapon change), C06 (dropped guard) - the held
                // weapon shown in the FEI carry list may have changed.
                {
                    var hint = StaleStats.None;
                    if ((count <= 1 && b0 == 0x9B) || (count == 1 && b0 is 0x9E or 0xA0 or 0xA3 or 0xA5 or 0xA6 or 0xA7))
                        hint |= StaleStats.Stamina;
                    if (count == 1 && b0 is 0xA0 or 0xA1)
                        hint |= StaleStats.Inventory;
                    if (hint != StaleStats.None)
                        Hint(hint);
                }
                // C13: persona not updated (wiped) - zero the persona stats locally;
                // no probe will bring them back. Also fire the dedicated PersonaWiped event so
                // consumers can react to the unambiguous protocol signal instead of pattern-matching
                // the rendered "Not updating persona." text (which any player chat line could contain).
                if (count == 1 && b0 == 0xA8)
                {
                    _parser.EmitStatsUpdate(new GameStatsSnapshot(
                        Stamina: 0, Score: 0, Strength: 0, Dexterity: 0, CurrentMagic: 0));
                    _parser.EmitPersonaWiped();
                }
                // Sound: C01->0801, C03->0803 (Clio sound.c)
                if (b0 == 0x9C) Sound(8, 1);
                else if (b0 == 0x9E) Sound(8, 3);
                return ParserState.Normal;

            // -- C09 (0xA4): YELLOW / LT_YELLOW ------------------------------
            // {C09}{C255}|{C09}{C00}{C255} -> YELLOW/BLACK (the speaker frame: the whole message)
            // {C09}{C04..C10}{...}{C255} -> YELLOW/BLACK (act/emotion/affection/greeting text)
            // everything else, {C09}{C01/C02/C03}{C255} (shouted/said/told words) included
            //                    -> LT_YELLOW/BLACK; each frame also names its SpeechPart - see SpeechStyle
            // mud2_FE4.txt: "09 Speaker of a message." - the 09 family is shout/say/tell/act/emote/social.
            // Tag the line as Chat so the chat-view filter can show only these. To tighten the
            // filter to speech-only, gate on b0 (0x9C=shout, 0x9D=say, 0x9E=tell); to widen it to
            // wiz messages, add the same call under case 0xA5 (C10).
            case 0xA4:
                // The chat scope keeps LineKind.Chat (and the ContinuesChat tag) on the
                // continuation lines of a server-wrapped speaker message. Apply's
                // first-frame-owns rule keeps the scope anchored to the outer C09 when the
                // message nests an inner one (e.g. `says "<C09>oippoo</C09>"`), so the inner
                // pop cannot end it one level too early.
                Apply(SpeechStyle(count, b0), opens: C1Scope.Chat);
                _parser.SetPendingKind(LineKind.Chat);
                // C09+C03 (tell): select tell alert variant from the finished line text.
                if (count == 1 && b0 == 0x9E)
                    _parser.ArmPendingTellSound();
                return ParserState.Normal;

            // -- C10 (0xA5): BLACK+YELLOW / LT_RED+YELLOW ---------------------
            // {C10}{C255}|{C10}{C00/C03}{C255} -> BLACK/YELLOW
            // {C10}{C01/C02/C04}{C255} -> LT_RED/YELLOW (non-wireplay)
            case 0xA5:
                if (b0 == 0x9B || b0 == 0x9E) Apply(BLACK,  YELLOW);
                else                           Apply(LT_RED, YELLOW);
                return ParserState.Normal;

            // -- C11 (0xA6): LT_RED (spells/abilities) ------------------------
            // {C11}{C06}{C255}|{C11}{C09}{C255}|{C11}{C14}{C255} -> LT_RED, no txfes (Clio:675-685)
            // All other single-byte payload variants, and bare {C11}{C255} (= 11 00, "Disabling
            // spell starts") -> LT_RED + txfes + sound(11,NN) (Clio:687-713)
            case 0xA6:
                Apply(LT_RED, BLACK);
                if (count <= 1 && b0 is not (0xA1 or 0xA4 or 0xA9))
                {
                    // Spells starting/ending can change any stat or status flag.
                    Hint(StaleStats.AllStats);
                    Sound(11, b0 - 0x9B);
                }
                // -- Status-effect tracking (status-icons) ------------------------
                // The C11 family brackets spell start/end. The sub-code gives WHEN + the CLASS
                // of change but NOT the identity, so every case captures the bracketed phrase
                // and MatchStatusPhrase resolves it:
                //   11 00 (b0=0x9B) disabling starts | 11 01 (b0=0x9C) disabling ends
                //     - blind/deaf/dumb/cripple/glow all share these; only GLOW is ours, matched
                //       by phrase (FES flags cover the ailments). Without this gate, a deaf/etc.
                //       ending ("regained your hearing") wrongly cleared the glow icon.
                //   11 02 (b0=0x9D) enhancing starts | 11 03 (b0=0x9E) enhancing ends (wear-off)
                //     - all six stat spells collapse here; the phrase gives stat + direction.
                if (count <= 1)
                {
                    switch (b0)
                    {
                        case 0x9B: _c11Capture = C11Capture.DisableStart; return ParserState.StatusPhraseData;
                        case 0x9C: _c11Capture = C11Capture.DisableEnd;   return ParserState.StatusPhraseData;
                        case 0x9D: _c11Capture = C11Capture.EnhanceStart; return ParserState.StatusPhraseData;
                        case 0x9E: _c11Capture = C11Capture.EnhanceEnd;   return ParserState.StatusPhraseData;
                    }
                }
                return ParserState.Normal;

            // -- C12 (0xA7): WHITE/GREEN/YELLOW shades + FES packet ------------
            // {C12}{C255}|{C12}{C01..C03+variants}{C255} -> WHITE/BLACK
            // {C12}{C04/C05}{C255} -> GREEN/BLACK
            // {C12}{C06}{C255} -> YELLOW/BLACK
            // {C12}{C07}{C255} -> LT_YELLOW/BLACK
            // {C12}{C08}{C01}{C255} -> FE SCORE: FES data line follows
            // {C12}{C08}{C02}{C255} -> FE EXITS: FEX response context, exit line captured
            // {C12}{C08}{C03}{C255} -> FE INVENTORY: FEI response context, item lines captured
            // {C12}{C08}{C05}{C255} -> FE WHO: FEW response context, suppress display, capture names
            // {C12}{C08}{C04}{C255} (FE TEAM), {C12}{C08}{C06}{C255} (FE MAP) -> WHITE/BLACK
            // {C12}{C09}{C255} (EXITS), {C12}{C10}{C255} (MAP), anything else -> WHITE/BLACK
            case 0xA7:
                if (count == 2 && b0 == 0xA3 && b1 == 0x9C)
                {
                    // FES packet: C12+C08+C01+C255, data line follows (up to '\n')
                    // Color applied after parsing (WHITE/BLACK applied in OnFesData)
                    return ParserState.FesData;
                }
                if (count == 2 && b0 == 0xA3 && b1 == 0xA0)
                {
                    // FEW response: C12+C08+C05+C255 - suppress display output; FewPlayerReady
                    // still fires. The scope lasts until this frame unwinds.
                    Apply(WHITE, BLACK, opens: C1Scope.FewResponse);
                    _parser.BeginFewResponse();
                    return ParserState.Normal;
                }
                if (count == 2 && b0 == 0xA3 && b1 == 0x9D)
                {
                    // FEX response: C12+C08+C02+C255 - the exits follow while the scope is open, as
                    // ONE line of space-separated direction keywords (mud2_FE4.txt's example: "out
                    // swampward southwest south southeast northwest"); the consumer splits it.
                    Apply(WHITE, BLACK, opens: C1Scope.FexResponse);
                    _parser.BeginFexResponse();
                    return ParserState.Normal;
                }
                if (count == 2 && b0 == 0xA3 && b1 == 0x9E)
                {
                    // FEI response: C12+C08+C03+C255 - item lines (plain text) follow while the
                    // scope is open. "========" separates room items from carried items.
                    Apply(WHITE, BLACK, opens: C1Scope.FeiResponse);
                    _parser.BeginFeiResponse();
                    return ParserState.Normal;
                }
                switch (b0)
                {
                    case 0x9F or 0xA0: Apply(GREEN,    BLACK); break; // C04, C05
                    case 0xA1:         Apply(YELLOW,   BLACK); break; // C06
                    case 0xA2:         Apply(LT_YELLOW,BLACK); break; // C07
                    default:           Apply(WHITE,    BLACK); break;
                }
                return ParserState.Normal;

            // -- C13 (0xA8): WHITE / BLACK+WHITE ------------------------------
            // {C13}{C255}|{C13}..{C255} -> WHITE/BLACK  (except wireplay: BLACK/WHITE; skip wireplay)
            // {C13}{CNi}{CNj}{C255} -> sound(13,i) where i=buf[0]-0x9B (Clio sound.c)
            case 0xA8:
                Apply(WHITE, BLACK);
                if (count == 2) Sound(13, b0 - 0x9B);
                return ParserState.Normal;

            // -- C14 (0xA9): GREEN / BLACK+WHITE (weather/outdoor) + txfes ------
            // Most variants -> GREEN/BLACK + txfes; snow/frost -> BLACK/WHITE (non-wireplay)
            // C01 (snow): conditional txfes when weather changed from non-snow (Clio:833-843)
            // C02 (rain): conditional txfes when weather changed from non-rain (Clio:844-850)
            // C04 variants: NO txfes (sweather only, Clio:875-885)
            case 0xA9:
            {
                bool emitTxFes = false;
                if (count == 1)
                {
                    switch (b0)
                    {
                        case 0x9B: // C00 -> GREEN/BLACK + always txfes (Clio:832)
                            Apply(GREEN, BLACK);
                            emitTxFes = true;
                            break;
                        case 0x9C: // C01 -> snow BLACK/WHITE + conditional txfes (Clio:833-843)
                            Apply(BLACK, WHITE);
                            emitTxFes = _parser.CurrentWeather != 'S' && _parser.CurrentWeather != 'B';
                            break;
                        case 0x9D: // C02 -> rain GREEN/BLACK + conditional txfes (Clio:844-850)
                            Apply(GREEN, BLACK);
                            emitTxFes = _parser.CurrentWeather != 'R' && _parser.CurrentWeather != 'T';
                            break;
                        default:
                            Apply(GREEN, BLACK);
                            break;
                    }
                }
                else if (count == 2)
                {
                    bool isWhite = b1 == 0x9C || b1 == 0x9E; // C01 or C03 -> BLACK/WHITE
                    switch (b0)
                    {
                        case 0x9E: // C03+xx -> always txfes (Clio:852-873)
                            Apply(isWhite ? BLACK : GREEN, isWhite ? WHITE : BLACK);
                            emitTxFes = true;
                            break;
                        case 0x9F: // C04+xx -> NO txfes (sweather, Clio:875-885)
                            Apply(isWhite ? BLACK : GREEN, isWhite ? WHITE : BLACK);
                            break;
                        case 0xA0: // C05+xx -> always txfes (Clio:887-895)
                            Apply(b1 == 0x9C ? BLACK : GREEN, b1 == 0x9C ? WHITE : BLACK);
                            emitTxFes = true;
                            break;
                        case 0xA1: // C06+xx -> always txfes (Clio:897-899)
                            Apply(GREEN, BLACK);
                            emitTxFes = true;
                            break;
                        default:
                            Apply(GREEN, BLACK);
                            break;
                    }
                }
                else
                {
                    Apply(GREEN, BLACK);
                }
                if (emitTxFes)
                    Hint(StaleStats.AllStats);
                // Sound: C14+C03+C02+C255 -> rain on trees 140302 (Clio sound.c)
                if (count == 2 && b0 == 0x9E && b1 == 0x9D)
                    Sound(14, 3, 2);
                return ParserState.Normal;
            }

            // -- C15 (0xAA): BLACK+CYAN (dreamword) ---------------------------
            // {C15}{C00}{C00}{C255}[a-z]{1,14} -> dreamword set
            // {C15}{C00}{C01}{C255} -> dreamword cleared
            // everything else -> BLACK/CYAN
            case 0xAA:
                if (count == 2 && b0 == 0x9B && b1 == 0x9B)
                {
                    // Dreamword follows; color applied in OnDreamwordData
                    Apply(BLACK, CYAN);
                    return ParserState.DreamwordData;
                }
                if (count == 2 && b0 == 0x9B && b1 == 0x9C)
                {
                    // Dreamword cleared. No probe hint (Clio txfes'd this): the C15 code itself
                    // carries the change.
                    Apply(BLACK, CYAN);
                    _parser.EmitDreamwordChanged(null);
                    return ParserState.Normal;
                }
                Apply(BLACK, CYAN);
                return ParserState.Normal;

            // -- C16 (0xAB): LT_WHITE+BLUE (house messages) -------------------
            case 0xAB:
                Apply(LT_WHITE, BLUE);
                return ParserState.Normal;

            // -- C17 (0xAC): music -> WHITE/BLACK ------------------------------
            // mud2_FE4.txt: "17 Music off." / "17 01 Switch to music for ///to be implemented///";
            // MUD-FECodes.txt's handleCode has "case 17: // music!".
            case 0xAC:
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C18 (0xAD): WHITE + txfes (misc system messages) ------------
            // {C18}{C00..C06}{C255} -> WHITE/BLACK + txfes + sound(18,NN) (Clio telnet.l:944-957, sound.c)
            case 0xAD:
                Apply(WHITE, BLACK);
                if (count == 1 && b0 >= 0x9B && b0 <= 0xA1) // C00..C06
                {
                    Hint(StaleStats.AllStats);
                    Sound(18, b0 - 0x9B);
                }
                return ParserState.Normal;

            // -- C19 (0xAE): LT_WHITE+BLUE ------------------------------------
            case 0xAE:
                Apply(LT_WHITE, BLUE);
                return ParserState.Normal;

            // -- C20 (0xAF): background noise; C21 (0xB0) -> WHITE/BLACK -------
            // mud2_FE4.txt lists 20 00 "Cancel background noise (silence)." through 20 14 "Wind.";
            // MUD-FECodes.txt's handleCode has "case 20: // ambient sounds". Neither lists 21.
            case 0xAF or 0xB0:
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C89 (0xF4): stamina/score -> WHITE/BLACK ----------------------
            // mud2_FE4.txt: "89 00 00 Stamina.", "89 00 01 Maximum stamina.", "89 01 Score."
            // (catch/throw is C90). Terminated in 255 like every code (MUD-FECodes.txt), and it
            // brackets the number: F4 9B 9B FF FF FE 9D FF FF "97" FF FF FF FF on the wire.
            // A missing trailing parameter reads as 00, so a bare 89 or 89 00 is stamina.
            case 0xF4:
            {
                var field = b0 == 0x9C ? StatField.Score
                          : b0 == 0x9B && b1 == 0x9C ? StatField.MaxStamina
                          : b0 == 0x9B && b1 == 0x9B ? StatField.Stamina
                          : StatField.None;
                // First frame owns the scope (see Apply): a C89 nested inside an open one does not
                // restart the capture.
                bool opensStat = field != StatField.None && !HasScope(C1Scope.StatValue);
                Apply(WHITE, BLACK, opens: opensStat ? C1Scope.StatValue : C1Scope.None);
                if (opensStat)
                    _parser.BeginStatValue(field);
                return ParserState.Normal;
            }

            // -- C90 (0xF5): catch()/throw() - color-stack save/restore -----
            // {C90}{C255} or {C90}{C00}{C255} -> colour catch: record the stack depth as a floor;
            //                    NO colour change and NO push (mud2_FE4.txt: "90 Colour catch.
            //                    No colour change.")
            // anything else, e.g. {C90}{C01}{C255} -> colour throw: restore the stack to the last
            //                    catch point, undoing multiply-deep colour changes in a single
            //                    code (e.g. the per-letter C99 colours in rainbow wiz names).
            // The split is MUD-FECodes.txt's handleCode: "if((paramCount==1) || (param[1]==0))
            // { // catch" and everything else is the throw. Neither has a matching 255 pop.
            case 0xF5:
                if (b0 != 0x9B)
                    ThrowToCatch();
                else if (_catchDepths.Count < CatchDepthMax)
                    _catchDepths.Push(_colorStack.Count);
                return ParserState.Normal;

            // -- C94 (0xF9): snoop starts -> WHITE/BLACK -----------------------
            case 0xF9:
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C95 (0xFA): client-mode data block ---------------------------
            // {C95}{C255} (or 95 00) -> 5 lines: licence, min-level, max-level, account, privs
            // {C95}{C02}{C255}      -> account change: 2 lines, account ID and priv level
            //                          (mud2_FE4.txt: "It brackets the new account ID and the new
            //                          priv level.")
            // {C95}{C03}{C255}      -> account-logout notice (1 trailing line, silent)
            // Both collected blocks end with the FF FF that closes the code - see OnC95Close.
            case 0xFA:
                if (count <= 1 && b0 == 0x9B)
                {
                    _c95LinesRemaining = 5;
                    _c95AccountChange = false;
                    return ParserState.C95Data;
                }
                if (count == 1 && b0 == 0x9D)
                {
                    _c95LinesRemaining = 2;
                    _c95AccountChange = true;
                    return ParserState.C95Data;
                }
                if (count == 1 && b0 == 0x9E) // C03 -> account logout, transition to Options menu
                {
                    _parser.ExitGameMode();
                    return ParserState.C95LogoutLine;
                }
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C96 (0xFB): snoop ends -> WHITE/BLACK -------------------------
            case 0xFB:
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C97 (0xFC): snooped material -> WHITE/BLACK --------------------
            // Both docs list "97 ... Snooped material from the player using internal FE"
            // (mud2_FE4.txt: 97 oo nn, FE number oo*100+nn; MUD-FECodes.txt: 97 nn).
            case 0xFC:
                Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- C98 (0xFD): BLACK+BLUE or BLACK+MAGENTA ----------------------
            // {C98}.{C255}: even payload byte -> BLACK/BLUE, odd -> BLACK/MAGENTA
            // Do NOT set PromptAllowed here - PromptAllowed must only be set by real game
            // '\n' bytes so that the C01 prompt gate can distinguish a real prompt (which
            // follows game content) from a FES heartbeat (which arrives with PromptAllowed=false
            // because no game '\n' has occurred since the last prompt was displayed).
            case 0xFD:
                if (count == 1)
                {
                    if (b0 % 2 == 0) Apply(BLACK, BLUE);
                    else             Apply(BLACK, MAGENTA);
                }
                else
                {
                    Apply(WHITE, BLACK);
                }
                _parser.ShowPrompt();
                return ParserState.Normal;

            // -- C99 (0xFE): arbitrary color from payload bytes ---------------
            // {C99}{C99}{C255}    -> WHITE/BLACK
            // {C99}{fg}{bg}{C255} -> color (fg-155, bg-155)
            // {C99}{fg}{C255}     -> color (fg-155, BLACK)
            // {C99}{C255}         -> BLACK/BLACK (the missing fg reads as 00)
            // Color bytes are offset by 0x9B (155); index clamped to 0-15.
            case 0xFE:
                if (count == 1 && b0 == 0xFE)       // FE FE FF FF -> WHITE/BLACK (special reset)
                    Apply(WHITE, BLACK);
                else if (count == 2)
                    Apply(C99Color(b0), C99Color(b1));
                else if (count <= 1)
                    Apply(C99Color(b0), BLACK);   // bare 99 = 99 00: "99 Black on black."
                else
                    Apply(WHITE, BLACK);
                return ParserState.Normal;

            // -- Catchall: any unrecognised C1 lead byte -> WHITE/BLACK ---------
            default:
                Apply(WHITE, BLACK);
                return ParserState.Normal;
        }
    }

    // -- FES parsing -----------------------------------------------------------

    /// <summary>
    /// Parse the FES (Front-End Score) data line that follows C12+C08+C01+C255.
    ///
    /// Data format :
    /// Strip embedded C99 color markers (0xFE + 1 byte), then split by space:
    ///   [0]=sta [1]=msta [2]=str [3]=mstr [4]=dex [5]=mdex
    ///   [6]=mag [7]=mmag [8]=score [9]=blind [10]=deaf [11]=crippled
    ///   [12]=dumb [13]=reset(minutes) [14]=weather
    /// At least the 14 documented fields required; [14] weather is on the wire but not in
    /// mud2_FE4.txt, so it is optional. Score is a long (comma-free on server).
    /// </summary>
    private void ParseAndEmitFes(List<byte> rawBytes)
    {
        if (rawBytes.Count == 0) return;

        // Each numeric field in the FES payload may be prefixed by C1 color sequences
        // (e.g. C89+args+C255 or C99+1byte) that encode the display color for that stat.
        // Clio extracts scolor via strchr(yytext,'\376') (= 0xFE, the C99 marker) and then
        // finds the digit start with strpbrk (telnet.l:725-734). We do the same: build a
        // plain-ASCII copy for field splitting by extracting only printable ASCII bytes,
        // while separately capturing the C99 (0xFE + 1-byte) stamina color hint.
        byte? staColorHint = null;
        var textBytes = new List<byte>(rawBytes.Count);
        for (var i = 0; i < rawBytes.Count; i++)
        {
            var b2 = rawBytes[i];
            if (b2 == 0xFE && i + 1 < rawBytes.Count)
            {
                // C99 colour marker - record first occurrence as the stamina colour hint.
                // The byte following 0xFE is a C1 byte (0x9B + ANSI index); subtract 0x9B
                // to produce the 0-15 ANSI index expected by GameViewModel.AnsiToColor.
                if (staColorHint is null)
                    staColorHint = (byte)Math.Clamp(rawBytes[i + 1] - 0x9B, 0, 15);
                i++; // skip the color byte; do not emit either byte as text
                continue;
            }
            // Skip C1 leads (>= 0x9B) and IAC (0xFF).
            if (b2 >= 0x9B || b2 == 0xFF)
                continue;
            // NUL appears as a field separator inside FES (e.g. between deaf and crippled 'N'
            // fields). Emit as space so RemoveEmptyEntries keeps field indices correct.
            if (b2 == 0x00)
            {
                textBytes.Add((byte)' ');
                continue;
            }
            textBytes.Add(b2);
        }

        var text = Encoding.ASCII.GetString(textBytes.ToArray());
        var fields = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < FesDocumentedFields) return;

        int? sta   = int.TryParse(fields[0],  out int _sta)   ? _sta   : null;
        int? msta  = int.TryParse(fields[1],  out int _msta)  ? _msta  : null;
        int? str   = int.TryParse(fields[2],  out int _str)   ? _str   : null;
        int? mstr  = int.TryParse(fields[3],  out int _mstr)  ? _mstr  : null;
        int? dex   = int.TryParse(fields[4],  out int _dex)   ? _dex   : null;
        int? mdex  = int.TryParse(fields[5],  out int _mdex)  ? _mdex  : null;
        int? mag   = int.TryParse(fields[6],  out int _mag)   ? _mag   : null;
        int? mmag  = int.TryParse(fields[7],  out int _mmag)  ? _mmag  : null;
        // A malformed score is null like every other numeric field, and MergeStats keeps the last real one.
        long? score = long.TryParse(fields[8], System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out long _score) ? _score : null;
        bool blind    = fields[9]  == "Y";
        bool deaf     = fields[10] == "Y";
        bool crippled = fields[11] == "Y";
        bool dumb     = fields[12] == "Y";
        int? reset = int.TryParse(fields[13], out int _reset) ? _reset : null;
        // ' ' = no weather field; MudSession's merge keeps the previous weather for it.
        char weather  = fields.Length > 14 && fields[14].Length > 0 ? fields[14][0] : ' ';

        if (score > int.MaxValue || score < int.MinValue)
            Debug.WriteLine($"[Mud2C1Decoder] FES score {score} exceeds int32 range; clamping to {(score > int.MaxValue ? int.MaxValue : int.MinValue)}");
        int? clampedScore = score is long s ? (int)Math.Clamp(s, int.MinValue, int.MaxValue) : null;

        var snapshot = new GameStatsSnapshot(
            Stamina:      sta,
            MaxStamina:   msta,
            Score:        clampedScore,
            Strength:     str,
            MaxStrength:  mstr,
            Dexterity:    dex,
            MaxDexterity: mdex,
            CurrentMagic: mag,
            MaxMagic:     mmag,
            IsBlind:      blind,
            IsDeaf:       deaf,
            IsCrippled:   crippled,
            IsDumb:       dumb,
            Weather:      weather,
            TimeToReset:  reset,
            DreamWord:    _parser.CurrentDreamword,
            PersonaSaved: false,
            AccountId:    _parser.CurrentAccountId,
            Privs:        _parser.CurrentPrivs,
            StaminaColor: staColorHint
        ) { HasFesStats = true };
        if (weather != ' ')
            _parser.SetWeather(weather);
        _parser.EmitStatsUpdate(snapshot);
    }
}
