namespace Mucka.Input;

/// <summary>
/// Accept path, hotkey table and gate for the command box. A key press yields a completed line or a
/// hotkey action, queued on the gate's drain; a <see cref="HotkeyRouter.BindImmediate"/> action runs
/// on the keystroke. Consumers change the box through
/// <see cref="RequestSetText(string)"/>, <see cref="RequestClear"/> and <see cref="RequestFocus"/>,
/// which queue behind typed lines.
/// </summary>
public sealed class CommandInput
{
    private readonly IInputSurface _surface;
    private readonly InputGate _gate;
    private readonly HotkeyRouter _hotkeys;

    public CommandInput(IInputSurface surface, InputGate gate)
    {
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _hotkeys = new HotkeyRouter(gate);
    }

    /// <summary>Hotkey registration.</summary>
    public HotkeyRouter Hotkeys => _hotkeys;

    /// <summary>Gate every accepted line and hotkey action travels through; consumers subscribe to
    /// <see cref="InputGate.LineReady"/>.</summary>
    public InputGate Gate => _gate;

    /// <summary>Accepted lines with empty text. A bare Enter is a MUD2 action; an empty line is also
    /// what a failed read produces.</summary>
    public long EmptyLineCount { get; private set; }

    /// <summary>
    /// Feeds one key press in. Returns true when the key was owned and the caller suppresses the
    /// control's own handling of it.
    /// </summary>
    /// <param name="keyCode">Platform key code; see <see cref="Hotkey"/>.</param>
    /// <param name="isAcceptKey">True for the key that completes a line (Enter).</param>
    public bool HandleKey(int keyCode, InputModifiers modifiers, bool isAcceptKey)
    {
        if (isAcceptKey)
        {
            AcceptLine();
            return true;
        }
        return _hotkeys.Handle(keyCode, modifiers);
    }

    /// <summary>
    /// Reads the box, empties it, queues the line. The box is cleared on the surface, not through the
    /// bound view-model property: that setter raises nothing for an unchanged value. An empty line is
    /// accepted; a bare Enter is a MUD2 action.
    /// </summary>
    private void AcceptLine()
    {
        var line = _surface.Text;
        _surface.Clear();
        if (line.Length == 0)
            EmptyLineCount++;
        _gate.AcceptLine(line);
    }

    /// <summary>Queues text for the box with the caret at the end (history recall).</summary>
    public void RequestSetText(string text)
    {
        var value = text ?? string.Empty;
        _gate.Post(() => _surface.SetText(value, value.Length));
    }

    /// <summary>As <see cref="RequestSetText(string)"/>, with the caret at
    /// <paramref name="caretPosition"/> (a clicked name or reply prefix).</summary>
    public void RequestSetText(string text, int caretPosition)
    {
        var value = text ?? string.Empty;
        var caret = Math.Clamp(caretPosition, 0, value.Length);
        _gate.Post(() => _surface.SetText(value, caret));
    }

    /// <summary>Queues emptying the box (Escape).</summary>
    public void RequestClear() => _gate.Post(_surface.Clear);

    /// <summary>Queues returning keyboard focus to the box (Invariant #0).</summary>
    public void RequestFocus() => _gate.Post(_surface.Focus);
}
