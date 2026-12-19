namespace Mucka.Behaviors;

#if WINDOWS
using Xaml = Microsoft.UI.Xaml;
using XamlControls = Microsoft.UI.Xaml.Controls;
using XamlInput = Microsoft.UI.Xaml.Input;
using XamlMedia = Microsoft.UI.Xaml.Media;

/// <summary>
/// Enforces Invariant #0 on the game page by tree position, not by name. A new interactive element
/// needs no wiring. A list of element names is rejected (CLAUDE.md, Invariant #0).
///
/// <para>Layers, weakest-but-earliest first; any one holding is enough:</para>
/// <list type="number">
/// <item><description>Hover pre-emption: the element under the pointer and its ancestors are marked
/// non-focusable. The only layer that acts before the click. Observed: lazily created who-list rows
/// lost the refocus race, so the grab is prevented, not undone.</description></item>
/// <item><description>Full sweep: every realised element under the page, on a low-priority callback
/// after each click.</description></item>
/// <item><description>Focus veto: <c>GettingFocus</c>/<c>LosingFocus</c> on the window root cancel a
/// move away from the command box or redirect an incoming focus to it.</description></item>
/// <item><description>Refocus backstop: a pointer release refocuses the command box, then verifies at
/// low priority.</description></item>
/// </list>
///
/// <para>Exempt: the command box and its ancestors up to the page root;
/// <c>TextBox</c>/<c>RichEditBox</c>/<c>PasswordBox</c>/<c>AutoSuggestBox</c>, which are not
/// descended into (a real text field owns the keyboard, Invariant #0); and everything outside the
/// page subtree (flyouts, modal editors, the <c>$con</c> window). The ancestors stay untouched
/// because whether <c>AllowFocusOnInteraction=false</c> inherits to children is unverified. If it
/// does, denying them would stop a click placing the caret in the command box.</para>
///
/// <para>Windows only; the non-Windows branch of GamePage.FocusInput covers the other platforms.</para>
/// </summary>
internal sealed class FocusGuard : IDisposable
{
    // Window root; the routed focus and pointer events are hooked here.
    private readonly Xaml.UIElement _windowRoot;
    // The guarded subtree, GamePage's platform view. A callback because platform views can be
    // recreated.
    private readonly Func<Xaml.FrameworkElement?> _pageRoot;
    // The command box. A callback because it does not exist until the Entry's handler is built.
    private readonly Func<XamlControls.TextBox?> _commandBox;
    // True while something else owns the keyboard: scrollback (input hidden) or a modal editor.
    private readonly Func<bool> _suspended;
    // GamePage.FocusInput, the single refocus path.
    private readonly Action _refocus;

    private readonly XamlInput.PointerEventHandler _releasedHandler;
    private readonly XamlInput.PointerEventHandler _movedHandler;

    private object? _lastHovered;
    private bool _sweepQueued;
    private bool _disposed;

    /// <summary>
    /// Re-marks the page after the command box has been created or recreated. Called from GamePage's
    /// input-handler hook; nothing is marked until the box exists, because the chain to leave
    /// focusable is unknown.
    /// </summary>
    public void Refresh() => QueueSweep();

    public FocusGuard(
        Xaml.UIElement windowRoot,
        Func<Xaml.FrameworkElement?> pageRoot,
        Func<XamlControls.TextBox?> commandBox,
        Func<bool> suspended,
        Action refocus)
    {
        _windowRoot  = windowRoot;
        _pageRoot    = pageRoot;
        _commandBox  = commandBox;
        _suspended   = suspended;
        _refocus     = refocus;

        _windowRoot.GettingFocus += OnGettingFocus;
        _windowRoot.LosingFocus  += OnLosingFocus;
        // handledEventsToo: a tap consumed by a gesture recognizer never reaches an ordinary handler.
        _releasedHandler = new XamlInput.PointerEventHandler(OnPointerReleased);
        _movedHandler    = new XamlInput.PointerEventHandler(OnPointerMoved);
        _windowRoot.AddHandler(Xaml.UIElement.PointerReleasedEvent, _releasedHandler, handledEventsToo: true);
        _windowRoot.AddHandler(Xaml.UIElement.PointerMovedEvent,    _movedHandler,    handledEventsToo: true);

        // The page's platform children may not be realised yet; sweep once layout has run.
        QueueSweep();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _windowRoot.GettingFocus -= OnGettingFocus;
        _windowRoot.LosingFocus  -= OnLosingFocus;
        _windowRoot.RemoveHandler(Xaml.UIElement.PointerReleasedEvent, _releasedHandler);
        _windowRoot.RemoveHandler(Xaml.UIElement.PointerMovedEvent,    _movedHandler);
        _lastHovered = null;
    }

    // -- Layer 1: hover pre-emption ------------------------------------------
    // Runs on every pointer move over the window; the fast path is one reference comparison
    // (Invariant #1). The chain is marked only when the pointer crosses onto a different element.
    private void OnPointerMoved(object sender, XamlInput.PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, _lastHovered)) return;
        _lastHovered = e.OriginalSource;
        DenyChain(e.OriginalSource as Xaml.DependencyObject);
    }

    // Walks up from the hovered element marking each ancestor non-focusable, stopping at the first
    // ancestor in the command box's chain. The walk runs bottom-up and meets a text field after
    // its template children, which need focus-on-interaction to place the caret, so IsGuarded
    // checks the whole chain for a text field before anything is marked.
    private void DenyChain(Xaml.DependencyObject? node)
    {
        // IsGuarded: node is inside the guarded subtree and not inside a text field. Without it a
        // node outside the subtree (a modal under the shared window root) never meets `root` and
        // the walk would continue into shared window chrome.
        if (_commandBox() is null || !IsGuarded(node)) return;
        var root = ResolveRoot();
        if (root is null) return;
        var boxChain = CommandBoxAncestors();

        for (var d = node; d is not null; d = XamlMedia.VisualTreeHelper.GetParent(d))
        {
            if (boxChain.Contains(d)) return;
            if (d is Xaml.FrameworkElement fe) Deny(fe);
            if (ReferenceEquals(d, root)) return;
        }
    }

    // -- Layer 2: the full sweep ---------------------------------------------
    // Coalesced onto a low-priority callback, which runs after pending input and layout work.
    private void QueueSweep()
    {
        if (_disposed || _sweepQueued) return;
        _sweepQueued = true;
        _windowRoot.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _sweepQueued = false;
            if (!_disposed) Sweep();
        });
    }

    private void Sweep()
    {
        var root = ResolveRoot();
        if (root is null) return;
        // Nothing is marked until the command box exists; Refresh() runs when it appears.
        if (_commandBox() is null) return;
        var boxChain = CommandBoxAncestors();
        // The page root is in boxChain and is skipped there.
        DenySubtree(root, boxChain, depth: 0);
    }

    private static void DenySubtree(Xaml.DependencyObject node, HashSet<Xaml.DependencyObject> boxChain, int depth)
    {
        // Depth cap against runaway recursion; a visual tree has no cycles. Who-list rows sit about 18
        // XAML levels down and each MAUI element expands to several platform elements; a reachable cap
        // would stop the sweep before those rows.
        if (depth > 256) return;

        int count = XamlMedia.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = XamlMedia.VisualTreeHelper.GetChild(node, i);
            if (child is Xaml.FrameworkElement fe)
            {
                // A text field and its template are left alone: the parts inside a TextBox need
                // focus-on-interaction to place the caret.
                if (IsTextInput(fe)) continue;
                if (!boxChain.Contains(child)) Deny(fe);
            }
            DenySubtree(child, boxChain, depth + 1);
        }
    }

    private static void Deny(Xaml.FrameworkElement fe)
    {
        // Read before write; the sweep re-runs and most elements are already denied.
        if (fe.AllowFocusOnInteraction) fe.AllowFocusOnInteraction = false;
        // Tab would otherwise move focus out of the command box.
        if (fe is XamlControls.Control c && c.IsTabStop) c.IsTabStop = false;
    }

    // -- Layer 3: the focus veto ---------------------------------------------
    // A move away from the command box is cancelled; an incoming focus that is not the box is
    // redirected to it. TryCancel can return false; layer 4 follows up.
    private void OnGettingFocus(Xaml.UIElement sender, XamlInput.GettingFocusEventArgs args)
    {
        if (_suspended()) return;
        var box = _commandBox();
        if (box is null) return;
        if (ReferenceEquals(args.NewFocusedElement, box)) return;
        // Only the page is policed; flyouts, modal editors, the $con window and the title bar own
        // their focus.
        if (!IsGuarded(args.NewFocusedElement)) return;

        if (ReferenceEquals(args.OldFocusedElement, box) && args.TryCancel())
            return;
        args.TrySetNewFocusedElement(box);
    }

    // Cancels focus leaving the command box for no element.
    private void OnLosingFocus(Xaml.UIElement sender, XamlInput.LosingFocusEventArgs args)
    {
        if (_suspended()) return;
        var box = _commandBox();
        if (box is null) return;
        if (!ReferenceEquals(args.OldFocusedElement, box)) return;
        if (args.NewFocusedElement is null) args.TryCancel();
    }

    // -- Layer 4: the refocus backstop ---------------------------------------
    private void OnPointerReleased(object sender, XamlInput.PointerRoutedEventArgs e)
    {
        // Marks whatever the click built or revealed.
        QueueSweep();

        if (_suspended()) return;
        _refocus();
        // Verify after WinUI has settled its post-click focus; a single deferred refocus can lose
        // that race (observed with the lazily created who-list rows).
        _windowRoot.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || _suspended()) return;
            var box = _commandBox();
            // XamlRoot is null once the element leaves the live tree; GetFocusedElement(null) throws.
            if (box?.XamlRoot is null) return;
            if (!ReferenceEquals(XamlInput.FocusManager.GetFocusedElement(box.XamlRoot), box))
                _refocus();
        });
    }

    // -- Shared helpers ------------------------------------------------------

    /// <summary>
    /// The guarded subtree: GamePage's platform view when it is an ancestor of the command box,
    /// otherwise the topmost element below the window root on the command box's chain.
    /// </summary>
    private Xaml.FrameworkElement? ResolveRoot()
    {
        var declared = _pageRoot();
        var box = _commandBox();
        // No box yet: use the declared view.
        if (box is null) return declared;
        if (declared is not null && IsWithin(box, declared)) return declared;

        Xaml.FrameworkElement? top = box;
        for (Xaml.DependencyObject? d = box; d is not null; d = XamlMedia.VisualTreeHelper.GetParent(d))
        {
            if (ReferenceEquals(d, _windowRoot)) break;
            if (d is Xaml.FrameworkElement fe) top = fe;
        }
        return top;
    }

    private static bool IsWithin(Xaml.DependencyObject node, Xaml.DependencyObject ancestor)
    {
        for (var d = node; d is not null; d = XamlMedia.VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    /// <summary>
    /// True when <paramref name="target"/> is inside the guarded page subtree and is not a real
    /// text field (nor inside one). Anything else is left to own its focus.
    /// </summary>
    private bool IsGuarded(object? target)
    {
        var root = ResolveRoot();
        if (root is null || target is not Xaml.DependencyObject node) return false;

        for (var d = node; d is not null; d = XamlMedia.VisualTreeHelper.GetParent(d))
        {
            if (d is Xaml.FrameworkElement fe && IsTextInput(fe)) return false;
            if (ReferenceEquals(d, root)) return true;
        }
        return false;   // never reached the page root
    }

    /// <summary>
    /// The command box and every ancestor up to the page root. Computed on each call because a
    /// recreated platform view invalidates a cached chain.
    /// </summary>
    private HashSet<Xaml.DependencyObject> CommandBoxAncestors()
    {
        var chain = new HashSet<Xaml.DependencyObject>();
        var root = ResolveRoot();
        for (Xaml.DependencyObject? d = _commandBox(); d is not null; d = XamlMedia.VisualTreeHelper.GetParent(d))
        {
            chain.Add(d);
            if (ReferenceEquals(d, root)) break;
        }
        return chain;
    }

    /// <summary>
    /// A real text field: the one thing Invariant #0 allows to hold the keyboard.
    /// </summary>
    private static bool IsTextInput(Xaml.FrameworkElement fe) =>
        fe is XamlControls.TextBox
           or XamlControls.RichEditBox
           or XamlControls.PasswordBox
           or XamlControls.AutoSuggestBox;
}
#endif
