namespace Mucka.Input;

/// <summary>Modifier state for a key press, platform-neutral.</summary>
[Flags]
public enum InputModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
}

/// <summary>
/// Key press as a binding sees it: the platform's key code as an opaque int, and the modifiers. A
/// private enum of every platform's keys is rejected: it would be a permanently incomplete
/// translation layer.
/// </summary>
public readonly record struct Hotkey(int KeyCode, InputModifiers Modifiers);

/// <summary>
/// Hotkey table. <see cref="Handle"/> answers synchronously whether a key is bound; a
/// <see cref="Bind"/> action runs on <see cref="InputGate"/>'s drain, in order with typed lines.
/// An unbound key costs one dictionary
/// miss.
/// </summary>
public sealed class HotkeyRouter
{
    private readonly InputGate _gate;
    private readonly Dictionary<Hotkey, Binding> _bindings = new();

    /// <summary>Key codes bound under any modifier combination; see <see cref="IsBoundKey"/>.</summary>
    private readonly HashSet<int> _boundKeyCodes = new();

    private readonly record struct Binding(string Name, Action Action, bool Immediate);

    public HotkeyRouter(InputGate gate)
        => _gate = gate ?? throw new ArgumentNullException(nameof(gate));

    /// <summary>Bindings currently registered. Diagnostic only.</summary>
    public int Count => _bindings.Count;

    /// <summary>Name of the last binding <see cref="Handle"/> matched. Diagnostic only.</summary>
    public string? LastMatched { get; private set; }

    /// <summary>Registers a hotkey whose action runs on the gate's drain.</summary>
    /// <param name="name">Diagnostic name; appears in the duplicate-registration error.</param>
    public void Bind(int keyCode, InputModifiers modifiers, string name, Action action)
        => Add(new Hotkey(keyCode, modifiers), new Binding(name, action, Immediate: false));

    /// <summary>
    /// Registers a hotkey whose action runs synchronously on the keystroke, so it is part of the typing
    /// path (Invariant #1). For an effect that must complete before the key event returns, where the
    /// control's default handling would otherwise see the old state. A separate method rather than a
    /// boolean parameter keeps uses greppable.
    /// </summary>
    public void BindImmediate(int keyCode, InputModifiers modifiers, string name, Action action)
        => Add(new Hotkey(keyCode, modifiers), new Binding(name, action, Immediate: true));

    private void Add(Hotkey key, Binding binding)
    {
        ArgumentNullException.ThrowIfNull(binding.Action);
        if (_bindings.TryGetValue(key, out var existing))
            throw new InvalidOperationException(
                $"Hotkey {key.Modifiers}+{key.KeyCode} is already bound to '{existing.Name}'; "
                + $"refusing to shadow it with '{binding.Name}'. Two features silently fighting over "
                + "one key is a bug the player experiences as the wrong thing happening.");
        _bindings[key] = binding;
        _boundKeyCodes.Add(key.KeyCode);
    }

    /// <summary>
    /// Removes a binding, and drops the key code from <see cref="IsBoundKey"/> when no other modifier
    /// combination uses it. A bound key is claimed by <see cref="Handle"/> and never reaches the
    /// control, so a feature the player can switch off must be unbound.
    /// </summary>
    public bool Unbind(int keyCode, InputModifiers modifiers)
    {
        if (!_bindings.Remove(new Hotkey(keyCode, modifiers)))
            return false;
        if (!_bindings.Keys.Any(k => k.KeyCode == keyCode))
            _boundKeyCodes.Remove(keyCode);
        return true;
    }

    /// <summary>
    /// True when the key code has a binding under any modifier combination. Lets the caller skip the
    /// per-modifier <c>GetKeyState</c> P/Invoke for plain typing.
    /// </summary>
    public bool IsBoundKey(int keyCode) => _boundKeyCodes.Contains(keyCode);

    /// <summary>
    /// Called on the input path. Returns true when a binding owns the key; the caller marks the event
    /// handled.
    /// </summary>
    public bool Handle(int keyCode, InputModifiers modifiers)
    {
        if (!_bindings.TryGetValue(new Hotkey(keyCode, modifiers), out var binding))
            return false;

        LastMatched = binding.Name;
        if (binding.Immediate)
            binding.Action();       // BindImmediate
        else
            _gate.Post(binding.Action);
        return true;
    }
}
