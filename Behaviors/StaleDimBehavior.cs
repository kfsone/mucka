#if WINDOWS
using Microsoft.UI.Xaml.Hosting;
#endif
using Mucka.ViewModels;

namespace Mucka.Behaviors;

/// <summary>
/// Dims a side-panel section when its data goes stale, using a compositor opacity animation
/// (off the UI thread; Invariant #1). Restarted by <see cref="SidePanelViewModel"/>'s
/// FewRefreshed/FeiRefreshed events. The delay before dimming is a multiple of the configured FES
/// update interval; no dimming when the interval is 0. On a Mac the fade is a Core Animation
/// opacity animation (<c>MacLayerFade</c>). Set <see cref="Source"/> to "Few" (Online) or "Fei"
/// (Here/Carrying). No-op on Android.
/// </summary>
public sealed class StaleDimBehavior : Behavior<View>
{
    /// <summary>"Few" (Online list) or "Fei" (Here/Carrying lists).</summary>
    public string Source { get; set; } = "";

#if DESKTOP
    /// <summary>Hold-bright delay, in multiples of the FES update interval.</summary>
    private const double DelayIntervals = 1.5;

    /// <summary>Opacity a stale section fades to.</summary>
    private const float StaleOpacity = 0.70f;

    /// <summary>Duration of the fade to <see cref="StaleOpacity"/>.</summary>
    private const double FadeSeconds = 4;

    private View? _view;
    private SidePanelViewModel? _sp;
#if MACCATALYST
    private UIKit.UIView? _macHost;
#endif
#endif

    protected override void OnAttachedTo(View view)
    {
        base.OnAttachedTo(view);
#if DESKTOP
        _view = view;
        view.Loaded   += OnLoaded;
        view.Unloaded += OnUnloaded;
#endif
    }

    protected override void OnDetachingFrom(View view)
    {
#if DESKTOP
        view.Loaded   -= OnLoaded;
        view.Unloaded -= OnUnloaded;
        Unsubscribe();
#if MACCATALYST
        if (_macHost is not null) MacLayerFade.Release(_macHost);
        _macHost = null;
#endif
        _view = null;
#endif
        base.OnDetachingFrom(view);
    }

#if DESKTOP
    private void OnLoaded(object? sender, EventArgs e)
    {
        if (_view?.BindingContext is GameViewModel vm)
        {
            _sp = vm.SidePanel;
            Unsubscribe();
            if (Source == "Few") _sp.FewRefreshed += RestartDim;
            else if (Source == "Fei") _sp.FeiRefreshed += RestartDim;
        }
        RestartDim();   // start the countdown from the data already shown
    }

    private void OnUnloaded(object? sender, EventArgs e) => Unsubscribe();

    private void Unsubscribe()
    {
        if (_sp is null) return;
        _sp.FewRefreshed -= RestartDim;
        _sp.FeiRefreshed -= RestartDim;
    }

    private void RestartDim()
    {
#if MACCATALYST
        if (_view is null || Mucka.Rendering.MacAnimatedView.Of(_view.Handler) is not { } ui) return;
        if (!ReferenceEquals(_macHost, ui))
        {
            if (_macHost is not null) MacLayerFade.Release(_macHost);
            _macHost = ui;
        }
        var interval = (_view.BindingContext as GameViewModel)?.StatUpdateFrequency ?? 0;
        if (interval <= 0)
        {
            MacLayerFade.Set(ui, 1f);
            return;
        }
        MacLayerFade.Animate(ui, 1f, StaleOpacity, seconds: FadeSeconds, delaySeconds: interval * DelayIntervals);
#else
        if (_view?.Handler?.PlatformView is not Microsoft.UI.Xaml.UIElement el) return;
        var visual = ElementCompositionPreview.GetElementVisual(el);

        // The interval is read on each restart, so a config change applies at the next refresh.
        int freq = (_view.BindingContext as GameViewModel)?.StatUpdateFrequency ?? 0;
        if (freq <= 0)
        {
            // Heartbeat disabled: cancel any dim.
            visual.StopAnimation("Opacity");
            visual.Opacity = 1.0f;
            return;
        }

        var c = visual.Compositor;
        var dim = c.CreateScalarKeyFrameAnimation();
        dim.Target = "Opacity";
        // SetInitialValueBeforeDelay holds the first keyframe during the delay.
        dim.DelayTime = TimeSpan.FromSeconds(freq * DelayIntervals);
        dim.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
        dim.InsertKeyFrame(0f, 1.0f);
        dim.InsertKeyFrame(1f, StaleOpacity);
        dim.Duration = TimeSpan.FromSeconds(FadeSeconds);
        visual.StartAnimation("Opacity", dim);
#endif
    }
#endif
}
