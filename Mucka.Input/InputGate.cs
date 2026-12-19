namespace Mucka.Input;

/// <summary>
/// FIFO of player-initiated lines and actions. Items run on a posted callback, not on the keystroke
/// that produced them. Typed lines and hotkey actions (F-key, compass click, Ctrl macro, flee) share
/// the queue, so a hotkey cannot overtake an earlier typed command.
///
/// <para>The drain is posted, not idle-scheduled: it runs one dispatcher turn after the keystroke,
/// against a combat tick of <c>CombatTiming.TickMilliseconds</c>. UI thread only; the queue is
/// unlocked, since a lock on the typing path could be contended.</para>
/// </summary>
public sealed class InputGate
{
    private readonly Action<Action> _post;
    private readonly Queue<Action> _queue = new();
    private bool _drainPosted;
    private bool _draining;

    /// <param name="post">UI-thread dispatcher; tests inject a hand-drained list.</param>
    public InputGate(Action<Action> post)
        => _post = post ?? throw new ArgumentNullException(nameof(post));

    /// <summary>Raised on the drain once per accepted line, in typed order.</summary>
    public event Action<string>? LineReady;

    /// <summary>Raised when a queued item threw; the drain continues.</summary>
    public event Action<Exception>? Faulted;

    /// <summary>Lines accepted this session.</summary>
    public long AcceptedCount { get; private set; }

    /// <summary>Queues one completed line; called on the input path.</summary>
    public void AcceptLine(string line)
    {
        AcceptedCount++;
        Enqueue(() => LineReady?.Invoke(line));
    }

    /// <summary>Queues a player-initiated action behind whatever was typed first.</summary>
    public void Post(Action work) => Enqueue(work ?? throw new ArgumentNullException(nameof(work)));

    /// <summary>
    /// Runs everything queued on the calling thread. For code about to write to the socket directly
    /// that must not overtake a queued line; otherwise use <see cref="Post"/>. A call from inside a
    /// drain is ignored.
    /// </summary>
    public void Flush()
    {
        if (_draining)
            return;
        Drain();
    }

    private void Enqueue(Action work)
    {
        _queue.Enqueue(work);
        if (_drainPosted || _draining)
            return;
        _drainPosted = true;
        _post(Drain);
    }

    private void Drain()
    {
        _drainPosted = false;
        if (_draining)
            return;                 // Flush guards this too
        _draining = true;
        try
        {
            // Dequeue one at a time: an item may queue more (a client command that sends a line), and
            // those run at the back of this pass.
            while (_queue.Count > 0)
            {
                var work = _queue.Dequeue();
                // Per-item catch: a throwing item must not abandon the lines queued behind it.
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Faulted?.Invoke(ex);
                }
            }
        }
        finally
        {
            _draining = false;
        }
    }
}
