# Mucka.Input - the command box's sandbox

The command box has failed four ways, each from a change in the typing path:

1. a TwoWay binding round-trip, so a type-then-Enter faster than ~10 ms stranded the last character;
2. a clear that depended on a PropertyChanged chain, which raises nothing when the value is
   unchanged - so an empty read left typed text behind to be prepended to the next command;
3. a `tb.UpdateLayout()` inside `SelectionChanged`, i.e. a forced synchronous layout pass on every
   keystroke, which reordered when a character landed in `TextBox.Text` relative to the next key
   event and put `nne` on the wire when the owner typed `n`<Enter>`ne`<Enter>.
4. history recall driven off `PropertyChanged`, which `Set` does not raise for an unchanged value - so
   recalling an entry equal to the view model's copy moved the history index but never reached the
   box, and Up appeared to skip a line.

(2) and (4) share a cause: `PropertyChanged` is not raised for an unchanged value.
`RequestSetText` and `RequestClear` deliver unconditionally (`CommandInputTests`).

## Input surface

`IInputSurface` is the only route to the real control. This project has no MAUI reference, so no
code in it can reach a `TextBox`. Each rule below is tested off-device (`CommandInputTests`).

## The rules

| Rule | Enforced by |
|---|---|
| The box captures and enqueues. It does not interpret. | `CommandInput` has no parsing surface; `InputGate.LineReady` is the only exit |
| Nothing a consumer writes runs on a keystroke | `HotkeyRouter.Bind` dispatches via the gate; `BindImmediate` is the greppable exception |
| Enter empties the box before handing the line off | `CommandInput.AcceptLine`, in that order, unconditionally |
| Everything the player initiates keeps its order | one FIFO in `InputGate` - typed lines *and* hotkeys |
| Writes into the box cannot interleave with typing | `RequestSetText`/`RequestClear`/`RequestFocus` queue behind pending input |
| Two features cannot silently fight over one key | duplicate `Bind` throws at startup |
| What the box shows is asserted, not inferred from a value change | `RequestSetText`/`RequestClear` compare nothing and always deliver |
| One bad consumer cannot strand the queue | per-item try/catch in the drain, `Faulted` event |

## What does not belong here

Autocomplete, expansion, history, command parsing and anything that inspects a line as it is typed
belong behind `InputGate`.
