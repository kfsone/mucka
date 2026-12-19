namespace Mucka.Input;

/// <summary>
/// The operations app code has on the native command box. App code sees this interface, not the
/// <c>TextBox</c>. Implementations are platform adapters: each member is a direct call on the
/// control, with no measuring, layout or logic; <see cref="Focus"/> may defer.
/// </summary>
public interface IInputSurface
{
    /// <summary>The control's current text.</summary>
    string Text { get; }

    /// <summary>
    /// Replaces the text and puts the caret at <paramref name="caretPosition"/>. Called via
    /// <see cref="CommandInput"/>.
    /// </summary>
    void SetText(string text, int caretPosition);

    /// <summary>Empties the control.</summary>
    void Clear();

    /// <summary>Returns keyboard focus to the control (Invariant #0). May defer; skipped when focus is
    /// already here.</summary>
    void Focus();
}
