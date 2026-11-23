namespace MudSharp.Models;

/// <summary>
/// An ordered sequence of styled spans forming one line of MUD2 output.
/// IsPartial = true means no \n received yet (e.g. a login prompt) - rendered in-place, replaced when completed.
/// </summary>
public sealed class StyledLine
{
    public IReadOnlyList<StyledSpan> Spans { get; }
    public bool IsPartial { get; }

    /// <summary>Semantic class of this line, from the C1 code that introduced it. Drives the chat-view filter.</summary>
    public LineKind Kind { get; }

    /// <summary>
    /// True when this line continues the chat message of the previous line: its C09 colour scope
    /// was already open when the line started (the server soft-wrapped one speaker message across
    /// several '\n' lines without re-sending the code). Lets consumers treat the wrapped rows as
    /// one message - e.g. the chat colouring keeps its whose-message verdict across them - instead
    /// of guessing from the text.
    /// </summary>
    public bool ContinuesChat { get; }

    /// <summary>
    /// The C1 codes whose colour frames held this line's text, each once, in the order the text
    /// met them: for each run of text, the code of the innermost frame open when it arrived. Text
    /// in no frame but C00's (plain, un-coded output) adds none, so a line of it has none. Made by
    /// the parser; a line made anywhere else has none.
    /// </summary>
    public IReadOnlyList<C1Code> Codes { get; }

    /// <summary>The C1 family of a speaker message (mud2_FE4.txt, "09 Speaker of a message": say, shout,
    /// tell, act, emotion).</summary>
    private const int SpeakerFamily = 9;

    /// <summary>"12 06 Read/written words" (mud2_FE4.txt). In the wire table it brackets the labels and
    /// inscriptions of listed objects ("marked: ...", "labelled: ...") inside room and object lines.</summary>
    private static readonly C1Code ReadWrittenWords = new(12, 6);

    /// <summary>
    /// True when the line holds text a player can have typed: speech and emotes (by <see cref="Kind"/>
    /// or the speaker family in <see cref="Codes"/>) and read/written words (12 06). A player can type
    /// any sentence into these, so such a line is never taken as the game reporting an event. One span
    /// of that text in a line is enough: every prose reading of the whole line is refused.
    /// </summary>
    public bool IsPlayerAuthored
    {
        get
        {
            if (Kind == LineKind.Chat)
                return true;
            foreach (var code in Codes)
                if (code.Family == SpeakerFamily || code == ReadWrittenWords)
                    return true;
            return false;
        }
    }

    /// <summary>"99 ?? ??" absolute colours and "90" colour catch (mud2_FE4.txt). They colour a name
    /// inside a line and say nothing about what the line is.</summary>
    private static bool IsColourFamily(C1Code code) => code.Family is 90 or 99;

    /// <summary>
    /// True when the line ended in a bare CR LF: a CR with no CR or NUL before it. Observed: the
    /// server echoes a typed command that way and sends some of its own text that way (terminal-width
    /// notices, mail notice, banner and menu text). Most server lines end CR NUL CR LF (telnet) or
    /// CR CR LF. Made by the parser; a line made anywhere else is false.
    /// </summary>
    public bool IsEcho { get; }

    /// <summary>
    /// True when the line holds no C1 code that says what it is and did not end in a bare CR LF
    /// (<see cref="IsEcho"/>). Un-coded output is how the game sends the sentences that have no code.
    /// A line under any code of any other family is something else: a broadcast, a room list, a spell
    /// result. The colour families are ignored: in the wire table a genuine un-coded sentence carries
    /// one when a name in it is coloured (a rainbow persona or object name).
    /// </summary>
    public bool HasNoCode
    {
        get
        {
            if (IsEcho)
                return false;
            foreach (var code in Codes)
                if (!IsColourFamily(code))
                    return false;
            return true;
        }
    }

    private string? _plainText;

    public StyledLine(IReadOnlyList<StyledSpan> spans, bool isPartial = false, LineKind kind = LineKind.Normal,
        bool continuesChat = false, IReadOnlyList<C1Code>? codes = null, bool isEcho = false)
    {
        Spans = spans;
        IsPartial = isPartial;
        Kind = kind;
        ContinuesChat = continuesChat;
        Codes = codes ?? [];
        IsEcho = isEcho;
    }

    /// <summary>The same line with its spans replaced and every other fact kept - the one way to
    /// restyle a line without dropping what the parser knew about it.</summary>
    public StyledLine WithSpans(IReadOnlyList<StyledSpan> spans)
        => new(spans, IsPartial, Kind, ContinuesChat, Codes, IsEcho);

    // Cached: spans are immutable, and the '\n' hot path reads this several times per line
    // (line analyzer, sound triggers, room-short/too-dark checks) plus every consumer.
    public string PlainText => _plainText ??= string.Concat(Spans.Select(s => s.Text));
}
