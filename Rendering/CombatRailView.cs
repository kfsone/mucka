using MudSharp.Combat;
using Mucka.Terminal;
using Mucka.ViewModels;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using SkiaSharp.Views.Maui.Controls;
using Mucka.Combat;

namespace Mucka.Rendering;

/// <summary>
/// The Combat Rail's render surface (docs/combat-rail-spec.md). Live content is laid out from the
/// bottom edge upward. Slot geometry is computed once per size change and held; an indicator changes
/// state in place and live elements do not resize or reflow.
///
/// <para>Invariant #1: repaints only when <see cref="Live"/> changes, with no timer (on WinUI
/// <c>SKXamlCanvas</c> paints on the UI thread). Continuous motion (tick sweep, pulse, glow) belongs
/// to the Composition layer behind this canvas (<c>PulseLayer</c>).</para>
///
/// <para>Invariant #0: no gesture recognizers, mounted <c>InputTransparent</c>.</para>
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The paints and fonts live as long as the view does, and nothing disposes a MAUI view; a Dispose here would never be called.")]
public sealed class CombatRailView : SKCanvasView
{
    // ---- Geometry (logical units; the canvas is scaled to these at paint time) -------------
    // GamePage.xaml.cs sizes the host Border's WidthRequest from CombatRailResize, the same number
    // RailWidthFor returns, so the design space maps 1:1 onto the Border's dp content area. OnPaintSurface's own `scale` carries the DPI
    // factor on top: e.Info.Width is in physical pixels (IgnorePixelScaling is not set).
    /// <summary>Design width for the stats setting; <see cref="CombatRailResize"/> owns the numbers,
    /// shared with the Border's WidthRequest and the window arithmetic.</summary>
    internal static float RailWidthFor(bool showStats) => (float)CombatRailResize.ContentWidthDp(showStats);
    private const float Pad = 10f;

    /// <summary>Whether the two stat rows and the exchange spark are drawn. False also narrows the
    /// panel - the host re-sizes the Border and the window off the same setting.</summary>
    public bool ShowStats
    {
        get => _showStats;
        set
        {
            if (_showStats == value) return;
            _showStats = value;
            InvalidateSurface();
        }
    }
    private bool _showStats = true;

    private float RailWidth => RailWidthFor(_showStats);
    private float Content => RailWidth - (Pad * 2);

    /// <summary>
    /// A live opponent's slot, sized so five live slots fit the shortest realistic rail.
    /// <c>Mucka.Combat.RailSlotGeometry.Capacity</c> owns the slot-count arithmetic. EVIDENCE: five
    /// slots cover 1268 of 1275 encounters in the clog corpus.
    /// </summary>
    private const float SlotHeight = 76f;
    private const float SlotGap = 5f;

    // ---- the tile ----
    //
    // The tile draws a full-width bar, so all four text lines get the tile's whole width. Every
    // offset below is from the tile's own top and fixed, not measured from the text above it.
    private const float TileNameBaseline = 14f;
    private const float TileHealthBaseline = 29f;
    private const float TileBarTop = 34f;
    private const float TileBarFillHeight = 6f;
    private const float TileBarLaneTop = 41f;
    private const float TileBarLaneHeight = 2f;
    /// <summary>The tile's two stat rows, named by position: the direction each row carries depends on
    /// whose badge it is (see DrawStatRow).</summary>
    private const float TileUpperBaseline = 56f;
    private const float TileLowerBaseline = 71f;

    /// <summary>
    /// The spark's baseline: below the bar's band, clear of the tile's bottom edge. The canvas has no
    /// clip.
    /// </summary>
    private const float TileSparkCentre = 59f;

    /// <summary>The same on the player's tile, which also has the magic strip to clear.</summary>
    private const float PlayerSparkCentre = 64f;

    /// <summary>The magic strip, drawn on the player's tile under the stamina bar, with notches at the
    /// quarters.</summary>
    private const float PlayerMagTop = 45f;
    private const float PlayerMagHeight = 2f;
    private const float PlayerUpperBaseline = 61f;
    private const float PlayerLowerBaseline = 76f;
    private const float PlayerTileHeight = 81f;

    // The stat row's four fixed columns and the spark after them, so the two rows of a tile and every
    // tile line up.
    private const float StatMarkWidth = 14f;
    private const float StatTotalWidth = 88f;
    private const float StatShapeWidth = 96f;
    private const float StatDptWidth = 52f;
    private const float StatMarkLeft = Pad;
    private const float StatTotalLeft = StatMarkLeft + StatMarkWidth;
    private const float StatShapeLeft = StatTotalLeft + StatTotalWidth;
    private const float StatDptLeft = StatShapeLeft + StatShapeWidth;
    private const float SparkLeft = StatDptLeft + StatDptWidth + 4f;
    private float SparkWidth => Pad + Content - SparkLeft;

    // Inside the blow-shape group: three fixed slots and two separators. The outer two figures are
    // drawn a size down, so the slots are positioned, not measured; mixed sizes would shift the
    // group's centre between the two rows.
    private const float ShapeLowWidth = 30f;
    private const float ShapeSepWidth = 6f;
    private const float ShapeHighWidth = 24f;
    private const float ShapeLowLeft = StatShapeLeft;
    private const float ShapeSep1Left = ShapeLowLeft + ShapeLowWidth;
    private const float ShapeHighLeft = ShapeSep1Left + ShapeSepWidth;
    private const float ShapeSep2Left = ShapeHighLeft + ShapeHighWidth;
    private const float ShapeMeanLeft = ShapeSep2Left + ShapeSepWidth;

    /// <summary>One swing's slot in the spark, and the width of the mark in it. Mark height is
    /// <see cref="RailReadout.SparkBarHeight"/>, with the cap it saturates at.</summary>
    private const float SparkPitch = 5.5f;
    private const float SparkBarWidth = 3f;

    /// <summary>
    /// One ending's row in the top-anchored dead strip, which grows downward: rows append at the
    /// bottom, one per ending, ordered by <c>EndedUtc</c> (see
    /// <see cref="Mucka.Combat.CombatEndingOrder"/>), so two rows never swap position. The live stack
    /// is bottom-anchored.
    ///
    /// <para>Each row has two lines: name and outcome, exchange summary and kill award. This is the
    /// strip's row pitch, which <c>RailSlotGeometry.PlanDeadStrip</c> budgets in; the two sub-lines are
    /// <see cref="DeadSubLineHeight"/> apart within it.</para>
    ///
    /// <para>See <see cref="DrawDeadStrip"/> and <c>SidePanelViewModel.BuildDeadStripHistory</c>.</para>
    /// </summary>
    private const float DeadLineHeight = 24f;

    /// <summary>
    /// Vertical allowance of the dead strip's grouping separators: a dotted line marks a boundary
    /// between encounters, a solid line a boundary between resets. This is the extra space reserved
    /// between two rows for the line and its clearance, not the stroke width; <see cref="DeadLineHeight"/>'s
    /// own slack is not enough for a stroke to clear the glyphs either side. The two kinds share one
    /// height.
    ///
    /// <para><see cref="Mucka.Combat.RailSlotGeometry.PlanDeadStrip"/> takes the same heights as
    /// parameters. <see cref="Mucka.Combat.RailSlotGeometry.SeparatorBetween"/> decides what counts as
    /// a boundary for both the drawing and that arithmetic.</para>
    /// </summary>
    private const float DeadStripEncounterSeparatorHeight = 6f;
    private const float DeadStripResetSeparatorHeight = 6f;

    /// <summary>The encounter table above the tick gauge: a heading row, reserved and painted on hover,
    /// and the value row under it. Reserved so that hover does not push the rail down.</summary>
    private const float EncounterHeadingHeight = 13f;
    private const float EncounterValueHeight = 15f;
    private const float EncounterRowHeight = EncounterHeadingHeight + EncounterValueHeight;
    private const float EncounterRowGap = 4f;

    /// <summary>The bottom block: the player's tile plus the encounter table under it. One figure
    /// because RailSlotMetrics measures the opponent stack against it and GamePage's float overlay
    /// uses the same metrics.</summary>
    private const float BottomRowHeight = PlayerTileHeight + EncounterRowGap + EncounterRowHeight;
    private const float TickRowHeight = 30f;

    // ---- the bottom-up chain ----
    //
    // Order from the panel's bottom edge upward: the player's tile, the tick gauge, the encounter
    // table, the opponent stack. Each offset below is of a row's bottom edge above the panel's.
    //
    // The flee pill rides the tick gauge and carries the stamina reading and what leaving costs at
    // it, directly against the player's own stamina bar.
    private const float PlayerTileBottomOffset = Pad;
    private const float TickRowBottomOffset = PlayerTileBottomOffset + PlayerTileHeight;
    private const float EncounterBottomOffset = TickRowBottomOffset + TickRowHeight + EncounterRowGap;
    private const float TickTrackHeight = 5f;

    /// <summary>Width reserved at the right end of the tick row for the metronome toggle, taken out of
    /// the track so the row's geometry is the same whether or not the toggle is on (spec rule 3).</summary>
    private const float MetronomeReserve = 26f;

    private float TickTrackWidth => Content - MetronomeReserve;

    /// <summary>The tempo border's inset inside an opponent slot and around the player's device, and
    /// its stroke. Both are fixed; only the dash changes with a fight's rate.</summary>
    private const float FrameStroke = 1.2f;

    /// <summary>The flee pill, at the top of the tick row above the player's tile. Reserved whether or
    /// not it is drawn (rule 3).</summary>
    private const float PillHeight = 20f;
    /// <summary>Top inset of the pill within the tick row. With <see cref="TickRowDrop"/> and
    /// <see cref="PillHeight"/> it must keep the pill's lower edge inside the row, clear of the panel's
    /// bottom padding.</summary>
    private const float PillTopInset = 4f;

    /// <summary>The pill's fixed width: the chip carries a stamina figure and a price as well as the
    /// word and the key.
    ///
    /// <para>It is the floor on the panel's width: centred in <see cref="Content"/> at the stats-off
    /// width it leaves a margin each side. No other single fixed width in the rail is this large (the
    /// stat row's columns total more but are drawn only when stats are on, which excludes the narrow
    /// panel).</para>
    ///
    /// <para>Centred over the tick gauge, which it covers only while showing.</para>
    /// </summary>
    private const float PillWidth = 220f;
    private float PillLeft => Pad + ((Content - PillWidth) / 2f);

    /// <summary>The pill is the floating dreamword chip's treatment in reds: a filled chip with a
    /// bright 2dp border and white bold text. Geometry matches that chip: corner radius 10, 2dp
    /// stroke, about 10dp of horizontal padding.
    ///
    /// <para>These are the panel's only colours not derived from <c>TerminalTheme.Palette</c> (section
    /// 11): <c>#FF0000</c> is a pure red the Campbell palette does not contain (its bright red is
    /// <c>#E74856</c>).</para></summary>
    private static readonly SKColor PillFill = new(0x3E, 0x18, 0x1C);
    private static readonly SKColor PillEdge = new(0xFF, 0x00, 0x00);
    private static readonly SKColor PillText = new(0xFF, 0xFF, 0xFF);
    private const float PillStroke = 2f;
    private const float PillRadius = 10f;

    /// <summary>How far the whole chip is knocked back in the quiet state. Rule 3 lists intensity as a
    /// way for an indicator to change state in place, so the chip keeps one shape across its three
    /// visible states: the escalation is brightness and motion, not geometry.</summary>
    private const float PillQuietWash = 0.55f;

    /// <summary>Upper bound on opponent slots: the roster's row cap
    /// (<see cref="ParticipantRoster.MaxRows"/>). Excess opponents go to the overflow row
    /// (<see cref="DrawOverflowRow"/>), live or dead.</summary>
    private const int MaxSlots = ParticipantRoster.MaxRows;

    // ---- Palette: Campbell by index, so the rail and the terminal never drift -------------
    private static readonly SKColor Ink = TerminalTheme.Palette[7];
    private static readonly SKColor InkBright = TerminalTheme.Palette[15];
    private static readonly SKColor InkDim = TerminalTheme.Palette[8];
    private static readonly SKColor Hostile = TerminalTheme.Palette[9];

    /// <summary>What a `diagnose` figure dims to once older than
    /// <see cref="RosterRow.StaminaReadStaleAfterSeconds"/>. Alpha rather than a palette step, which
    /// would land on the tone the wound phrase beside it uses.</summary>
    private const byte StaleReadAlpha = 0xB2;
    private static readonly SKColor Caution = TerminalTheme.Palette[11];
    /// <summary>Score gained on a dead-strip row where the gain is the whole story (a creature that
    /// broke off and paid for it). The same green <see cref="SurvivalTone"/> gives a Commanding
    /// fight.</summary>
    private static readonly SKColor Reward = TerminalTheme.Palette[10];
    /// <summary>How far up its ladder an opponent still is. One hue for every creature and rung: the
    /// fill's length carries the position and the notches the steps. The player's own bar is
    /// ratio-coloured because it agrees with the status strip about a number the game prints; nothing
    /// prints an opponent's.</summary>
    private static readonly SKColor Vitality = TerminalTheme.Palette[6];
    private static readonly SKColor VitalityStale = new(0x3d, 0x55, 0x59);

    /// <summary>The bar's unfilled track (the whole ladder). The player's own bar uses the same value
    /// for its track.</summary>
    private static readonly SKColor SealTrack = Dim(TerminalTheme.Palette[8], 0.30f);

    // The spent slice's fade is computed at paint time in DrawPlayerBar from
    // Mucka.Combat.TickStaminaLoss.FadeFactor (peak, then a one-tick linear fade).

    /// <summary>The track drawn for a species nothing is known about. Bright enough to read (3.8:1 on
    /// <see cref="PanelGround"/>), unlike the near-invisible greys of the rest of the panel's chrome: this is the most dangerous state on
    /// the slot.</summary>
    private static readonly SKColor SealUnknown = Dim(TerminalTheme.Palette[7], 0.55f);

    /// <summary>The panel's ground, for the notches that cut the bar into rung steps. Matches
    /// GamePage.xaml's Border background; the canvas clears to transparent and composites over it, so
    /// a notch in this colour reads as a gap in the bar.</summary>
    private static readonly SKColor PanelGround = new(0x10, 0x16, 0x18);

    /// <summary>
    /// The two rDPT prediction bands: the next landed blow, and the one after it.
    ///
    /// <para>Red means the enemy elsewhere on this panel (the creature's weapon and damage figures);
    /// here it marks the player's own progress. Position disambiguates: everything in the lane beyond
    /// the fill is where the next blow lands, whoever throws it, in the same two-lane grammar on every
    /// bar. Every other red on the panel is text inside a slot.</para>
    /// </summary>
    private static readonly SKColor PredictNext = TerminalTheme.Palette[9];
    private static readonly SKColor PredictAfter = TerminalTheme.Palette[3];

    /// <summary>The tempo frame around an engaged widget. Neutral: its message is its dash density, so
    /// it has no hue. Its brighter sibling <see cref="FrameAccent"/> is the exception.
    /// </summary>
    private static readonly SKColor FrameTone = Dim(TerminalTheme.Palette[7], 0.42f);

    /// <summary>
    /// The same frame, brighter. Worn by two widgets at once: the player's own device, and the single
    /// live opponent <see cref="MudSharp.Combat.ReachAggregate.GreatestThreatForAccent"/> names.
    ///
    /// <para><c>ReachAggregate.GreatestThreat</c> picks the one live opponent the player's prediction
    /// lanes (<c>CombatLiveView.YourNextBlow</c>/<c>YourBlowAfter</c>) project their damage bracket
    /// from; the selection runs on every refresh. This accent is the only on-screen indication of which
    /// creature was picked.</para>
    ///
    /// <para>Brightness, not hue: cyan means the creature being hit (the target bar), which a group
    /// fight can separate from the creature feeding the prediction lanes; red is the rDPT lane's.</para>
    ///
    /// <para>It never appears alone: below two live opponents, out of combat, or through the grace
    /// window both frames use <see cref="FrameTone"/>.</para>
    /// </summary>
    private static readonly SKColor FrameAccent = Dim(TerminalTheme.Palette[7], 0.75f);
    private static readonly SKColor Magic = new(0x8F, 0x84, 0xEE);        // purple, shaded blue
    private static readonly SKColor Rule = Dim(TerminalTheme.Palette[8], 0.40f);

    /// <summary>
    /// The novelty marks, on names only (a creature's, and the player's weapon).
    ///
    /// <para>Orange is off-palette: Campbell has no orange, and its near misses are used on this panel
    /// (the second prediction band, <see cref="Caution"/>, <see cref="Hostile"/>), so a mark sharing a
    /// hue with a band or a damage figure would be read as belonging to it.</para>
    ///
    /// <para>Red is <see cref="Hostile"/> itself: everything on this panel drawn in it is a fact about
    /// the enemy, and "you have fought this and never finished it" is one. Position (name column vs
    /// weapon column) and the halo separate it from the NPC-weapon text on the same row.</para>
    /// </summary>
    internal static readonly SKColor NoveltyUnfought = new(0xF0, 0x88, 0x3E);
    private static readonly SKColor NoveltyUndefeated = TerminalTheme.Palette[9];

    /// <summary>
    /// The glow: the same text drawn once underneath in a blurred pass, so a marked name reads as lit.
    ///
    /// <para>Static: the canvas never animates (Invariant #1), and this repaints only when frame state
    /// changes. It is distinct from the client's other "glow", the C11 buff/debuff overlay in the
    /// status strip; different subject and surface, no shared code.</para>
    /// </summary>
    private static readonly SKMaskFilter NoveltyHalo = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.6f);

    private static SKColor? NoveltyColor(NoveltyMark mark) => mark switch
    {
        NoveltyMark.Unfought => NoveltyUnfought,
        NoveltyMark.Undefeated => NoveltyUndefeated,
        _ => null,
    };

    /// <summary>Draws <paramref name="text"/> in its novelty colour with a halo behind it, or in
    /// <paramref name="plain"/> with no halo when there is no mark. One extra DrawText per marked
    /// string.</summary>
    private void DrawMarkedText(
        SKCanvas canvas, string text, float x, float baseline, SKTextAlign align, SKFont font,
        SKColor plain, NoveltyMark mark)
    {
        if (NoveltyColor(mark) is not SKColor lit)
        {
            _text.Color = plain;
            canvas.DrawText(text, x, baseline, align, font, _text);
            return;
        }

        _text.Color = lit.WithAlpha(0xB0);
        _text.MaskFilter = NoveltyHalo;
        canvas.DrawText(text, x, baseline, align, font, _text);
        _text.MaskFilter = null;

        _text.Color = lit;
        canvas.DrawText(text, x, baseline, align, font, _text);
    }

    private static SKColor Dim(SKColor c, float k)
        => new((byte)(c.Red * k), (byte)(c.Green * k), (byte)(c.Blue * k), c.Alpha);

    /// <summary>Pushes a colour <paramref name="k"/> of the way toward another, keeping its alpha; see
    /// <see cref="DrawPlayerBar"/>'s just-lost slice.</summary>
    private static SKColor Tint(SKColor c, SKColor toward, float k)
        => new(
            (byte)(c.Red + ((toward.Red - c.Red) * k)),
            (byte)(c.Green + ((toward.Green - c.Green) * k)),
            (byte)(c.Blue + ((toward.Blue - c.Blue) * k)),
            c.Alpha);

    /// <summary>
    /// Mixes a colour toward another, then rescales it to the original's brightness so only the hue
    /// changes (the dead strip's outcome tint). Brightness pulls the eye; holding it gives a
    /// difference that reads once the strip is looked at, without giving the strip a reason to be
    /// looked at. A settled ending does not outrank a live opponent.
    ///
    /// <para>Rec.601 luma (<see cref="Luma"/>).</para>
    /// </summary>
    private static SKColor HueOnly(SKColor c, SKColor toward, float k)
    {
        var r = c.Red + ((toward.Red - c.Red) * k);
        var g = c.Green + ((toward.Green - c.Green) * k);
        var b = c.Blue + ((toward.Blue - c.Blue) * k);

        var mixed = Luma(r, g, b);
        var scale = mixed > 0f ? Luma(c.Red, c.Green, c.Blue) / mixed : 1f;

        return new SKColor(
            (byte)Math.Clamp(r * scale, 0f, 255f),
            (byte)Math.Clamp(g * scale, 0f, 255f),
            (byte)Math.Clamp(b * scale, 0f, 255f),
            c.Alpha);
    }

    private static float Luma(float r, float g, float b) => (0.299f * r) + (0.587f * g) + (0.114f * b);

    /// <summary>How far <see cref="OutcomeTint"/> mixes toward the palette hue before
    /// <see cref="HueOnly"/> restores the brightness. High enough that the hue survives dilution by the
    /// grey it starts from; the restored brightness means the mix costs no extra attention.</summary>
    private const float OutcomeTintMix = 0.65f;

    /// <summary>How far a live colour is knocked back once the fight is over: enough to read as
    /// recorded, with the value's hue kept.</summary>
    private const float SpentWash = 0.45f;

    /// <summary>
    /// Clio's colorcode() ladder, ported so the stamina bar agrees with the status strip at the top of
    /// the window. Not the player's flee thresholds, which drive the alarm and not the readout's
    /// colour.
    /// </summary>
    private static SKColor RatioColor(int value, int max)
    {
        if (value <= 0 || max <= 0)
            return TerminalTheme.Palette[10];
        var ratio = value * 100 / max;
        if (ratio >= 100) return TerminalTheme.Palette[10];
        if (ratio >= 76) return TerminalTheme.Palette[2];
        if (ratio >= 36) return TerminalTheme.Palette[11];
        if (ratio >= 16) return TerminalTheme.Palette[3];
        if (ratio >= 6) return TerminalTheme.Palette[1];
        return TerminalTheme.Palette[9];
    }

    // ---- Paints, built once. The paint handler allocates nothing. -------------------------
    private readonly SKPaint _fill = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _stroke = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
    private readonly SKPaint _text = new() { IsAntialias = true };
    /// <summary>Scratch path for <see cref="DrawDirectionMark"/>, <c>Reset()</c> before each mark
    /// rather than allocated per call (it runs twice per tile). Not held past the <c>DrawPath</c> call
    /// that consumes it.</summary>
    private readonly SKPath _arcPath = new();
    /// <summary>Scratch path for <see cref="DrawMetronomeToggle"/>, used like
    /// <see cref="_arcPath"/>.</summary>
    private readonly SKPath _metronomeBodyPath = new();
    private readonly SKFont _nameFont = new(SKTypeface.Default, 13.5f);
    /// <summary>A live creature's name, bold; falls back to the regular cut where the platform has no
    /// bold face, as <see cref="_pillFont"/> does. A resolved row keeps <see cref="_nameFont"/>: the
    /// dead strip is a record.</summary>
    private readonly SKFont _nameBoldFont = new(
        SKTypeface.FromFamilyName(SKTypeface.Default.FamilyName, SKFontStyle.Bold) ?? SKTypeface.Default, 13.5f);
    /// <summary>The wound phrase and the stat rows. Monospace and tabular: equal digit advances line
    /// the figures up inside the fixed column groups.</summary>
    private readonly SKFont _rungFont = new(SKTypeface.FromFamilyName("Cascadia Mono") ?? SKTypeface.Default, 12f);
    /// <summary>The blow-shape group's outer two figures, and the ghost labels. The same face as the
    /// stat row so the digits align, two points down to mark the central figure.</summary>
    private readonly SKFont _statSmallFont = new(
        SKTypeface.FromFamilyName("Cascadia Mono") ?? SKTypeface.Default, 10f * SmallTextScale);

    /// <summary>The swap mark on the alternate-weapon line.</summary>
    private const string SwapGlyph = Mucka.Core.Glyph.Swap;

    /// <summary>
    /// A face that has <see cref="SwapGlyph"/>, or null.
    ///
    /// <para>Segoe UI (what <see cref="SKTypeface.Default"/> resolves to on Windows) does not carry
    /// U+1F5D8, so any of the fonts above would draw a tofu box.
    /// <see cref="SKFontManager.MatchCharacter(int)"/> asks the platform which installed face carries
    /// it. Null when none does; the alternate-weapon line then draws its name and key without the
    /// mark.</para>
    /// </summary>
    private readonly SKFont? _swapFont = MakeSwapFont();

    private static SKFont? MakeSwapFont()
    {
        var typeface = SKFontManager.Default.MatchCharacter(0x1F5D8);
        return typeface is null ? null : new SKFont(typeface, 12f);
    }
    private readonly SKFont _weaponFont = new(SKTypeface.Default, 13f);
    /// <summary>Multiplies the rail's smallest text. On a Mac the rail is the same width in layout
    /// units but SF draws smaller than Segoe UI.</summary>
#if MACCATALYST
    private const float SmallTextScale = 1.25f;
#else
    private const float SmallTextScale = 1f;
#endif
    private readonly SKFont _smallFont = new(SKTypeface.Default, 10f * SmallTextScale);
    /// <summary>The dead strip's recent-ending cut: the size of <see cref="_smallFont"/>, bold; falls
    /// back to the regular cut where the platform has no bold face, as <see cref="_pillFont"/>
    /// does.</summary>
    private readonly SKFont _smallFontBold = new(
        SKTypeface.FromFamilyName(SKTypeface.Default.FamilyName, SKFontStyle.Bold) ?? SKTypeface.Default, 10f * SmallTextScale);
    /// <summary>The flee pill's text. Bold like the dreamword chip's word, and smaller than the weapon
    /// line's because the chip carries four things (word, stamina, price, key) and the worst realistic
    /// string ("Flee 105 (-2.1k)" plus "^F") has to fit the pill with padding. Falls back to the
    /// regular cut where the platform has no bold face.</summary>
    private readonly SKFont _pillFont = new(
        SKTypeface.FromFamilyName(SKTypeface.Default.FamilyName, SKFontStyle.Bold) ?? SKTypeface.Default, 12f);

    // ---- Dash effects, built on first use and reused. Invariant #1. -----------------------
    //
    // A dash effect is a native Skia object behind a finalizable wrapper. Creating one with
    // SKPathEffect.CreateDash() in the paint handler on every paint is an allocation storm
    // (Invariant #1), and dropping the reference without Dispose leaves the native side to the
    // finalizer queue.
    //
    // Built lazily and nulled (not just disposed) in ReleaseDashEffects, so a view whose handler is
    // torn down and rebuilt recreates them; a readonly field disposed at teardown would be a
    // use-after-free on the next paint (see OnHandlerChanged).
    //
    // Assigning one to SKPaint.PathEffect does not transfer ownership: the paint takes its own
    // reference, and setting the property to null releases only that.
    private SKPathEffect? _dashResetRule;   // 1 on, 3 off - the dead strip's reset separator
    private SKPathEffect? _dashOverflow;    // 3 on, 3 off - the overflow row's frame
    private SKPathEffect? _dashUnseen;      // 3 on, 5 off - the unseen badge's still frame
    private SKPathEffect? _dashHalfLink;    // 1 on, 2 off - the half-link underline (see HalfLinkInk)

    private SKPathEffect DashResetRule => _dashResetRule ??= SKPathEffect.CreateDash([1f, 3f], 0f);
    private SKPathEffect DashOverflow  => _dashOverflow  ??= SKPathEffect.CreateDash([3f, 3f], 0f);
    private SKPathEffect DashUnseen    => _dashUnseen    ??= SKPathEffect.CreateDash([3f, 5f], 0f);
    private SKPathEffect DashHalfLink  => _dashHalfLink  ??= SKPathEffect.CreateDash([1f, 2f], 0f);

    /// <summary>Cap on the tempo-dash cache before it is emptied. The two tempo sites take dash lengths
    /// from a continuous function of an observed hit rate (<c>DamagePrediction.Tempo</c>), so unlike
    /// the fixed patterns above they cannot be named fields; the set of patterns is small at any
    /// instant but changes as a fight progresses, and an uncapped dictionary would grow over a long
    /// session.</summary>
    private const int MaxTempoDashes = 32;

    private readonly Dictionary<(float Dot, float Gap), SKPathEffect> _tempoDashes = new();

    /// <summary>The dash for one swing tempo, reused when that exact pattern recurs. On overflow the
    /// whole cache is disposed and dropped: the patterns in play move together, so the old set is
    /// stale as a set.</summary>
    private SKPathEffect TempoDash(float dot, float gap)
    {
        var key = (dot, gap);
        if (_tempoDashes.TryGetValue(key, out var cached))
            return cached;
        if (_tempoDashes.Count >= MaxTempoDashes)
        {
            foreach (var stale in _tempoDashes.Values)
                stale.Dispose();
            _tempoDashes.Clear();
        }
        var effect = SKPathEffect.CreateDash([dot, gap], 0f);
        _tempoDashes[key] = effect;
        return effect;
    }

    /// <summary>Hands every cached dash back to Skia and forgets it. Called from
    /// <see cref="OnHandlerChanged"/> when the handler goes away. Safe to call repeatedly and on a
    /// view that paints again: the accessors above rebuild on demand.</summary>
    private void ReleaseDashEffects()
    {
        // Detach first: the paint may still be holding a reference to one of these.
        _stroke.PathEffect = null;
        _dashResetRule?.Dispose();
        _dashResetRule = null;
        _dashOverflow?.Dispose();
        _dashOverflow = null;
        _dashUnseen?.Dispose();
        _dashUnseen = null;
        _dashHalfLink?.Dispose();
        _dashHalfLink = null;
        foreach (var effect in _tempoDashes.Values)
            effect.Dispose();
        _tempoDashes.Clear();
    }

    private CombatLiveView _live = CombatLiveView.Idle;

    public CombatRailView()
    {
        InputTransparent = true;
    }

    /// <summary>The frame state to draw. Repaints only when <paramref name="value"/> is structurally
    /// different from the previous frame.
    ///
    /// <para><c>ReferenceEquals</c> alone never matches here: <c>Mucka.Combat.CombatFrameComposer.Compose</c>
    /// allocates a fresh <see cref="CombatLiveView"/> on every refresh (a <c>with</c>-expression in
    /// the idle branch, <c>new</c> in the two in-combat branches), including the 1 Hz anti-idle tick
    /// (Invariant #1). <c>ReferenceEquals</c> stays ahead of the value compare as a fast path; the idle
    /// branch's <c>with</c>-expression often reuses the instance.</para>
    ///
    /// <para>Member-wise equality is not automatically structural. <see cref="CombatLiveView"/> is a
    /// record and <c>RosterPlan</c> a record struct, but <c>RosterPlan.Rows</c> is an
    /// <c>IReadOnlyList&lt;RosterRow&gt;</c>, which the synthesized compare checks by reference.
    /// <c>RosterPlan</c> declares its own element-wise <c>Equals</c>. The collection members of
    /// <see cref="CombatLiveView"/>, and what keeps each one equal, are listed in that record's
    /// remarks; a new one needs the same treatment, or the rail repaints every refresh.</para>
    /// </summary>
    public CombatLiveView Live
    {
        get => _live;
        set
        {
            if (ReferenceEquals(_live, value) || _live == value)
                return;
            _live = value;
            InvalidateSurface();
        }
    }

    public static readonly BindableProperty SidePanelProperty = BindableProperty.Create(
        nameof(SidePanel), typeof(SidePanelViewModel), typeof(CombatRailView), null,
        propertyChanged: OnSidePanelChanged);

    public SidePanelViewModel? SidePanel
    {
        get => (SidePanelViewModel?)GetValue(SidePanelProperty);
        set => SetValue(SidePanelProperty, value);
    }

    private static void OnSidePanelChanged(BindableObject bindable, object oldValue, object newValue)
    {
        var view = (CombatRailView)bindable;
        if (oldValue is SidePanelViewModel old)
            old.PropertyChanged -= view.OnSidePanelPropertyChanged;
        if (newValue is SidePanelViewModel fresh)
        {
            fresh.PropertyChanged += view.OnSidePanelPropertyChanged;
            view.Live = fresh.Live;
        }
    }

    private void OnSidePanelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SidePanelViewModel.Live) or null && sender is SidePanelViewModel vm)
            Live = vm.Live;
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
        // Unsubscribes on handler loss: a surface that stayed subscribed after its host was destroyed
        // drew into torn-down objects (RO_E_CLOSED).
        if (Handler is null)
        {
            if (SidePanel is { } vm)
                vm.PropertyChanged -= OnSidePanelPropertyChanged;
            // The native dashes are released too; a handler can return, and the accessors rebuild
            // them (see ReleaseDashEffects).
            ReleaseDashEffects();
        }
    }

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var scale = e.Info.Width / RailWidth;
        canvas.Save();
        canvas.Scale(scale);

        var height = e.Info.Height / scale;
        var live = _live;

        // Everything is placed from the bottom edge upward (see the offsets above for the order).
        DrawPlayerTile(canvas, height - PlayerTileBottomOffset - PlayerTileHeight, live);
        DrawTickRow(canvas, height - TickRowBottomOffset - TickRowHeight, live);
        DrawEncounterTable(canvas, height - EncounterBottomOffset - EncounterRowHeight, live);
        _deadRowBands.Clear();
        DrawOpponents(canvas, height, live);
        DrawEndingCard(canvas, height, live);

        canvas.Restore();
    }

    /// <summary>
    /// Opponent slots, filled from the bottom upward. The slot count comes from the available height,
    /// so a taller window shows more of the fight; it is recomputed on resize, not on a combat event.
    /// </summary>
    private void DrawOpponents(SKCanvas canvas, float height, CombatLiveView live)
    {
        if (!live.HasEncounter)
            return;

        var rows = live.Roster.Rows;

        // Live opponents only, bottom-anchored. Capacity, the overflow rule and every row's y come from
        // RailSlotGeometry: GamePage's float overlay places a number over the rectangle this loop
        // draws, so one copy of the arithmetic serves both.
        //
        // Counted on live opponents, not the published row list: the roster caps its rows at
        // ParticipantRoster.MaxRows, so deciding overflow on rows.Count would hide the tail at any
        // height that fits the capped list. One opponent is one slot: an unseen badge takes as many as
        // the unseen opponents it stands for (RosterRow.SlotSpan), and RosterPlan.LiveCount counts
        // them that way.
        var liveSlots = live.Roster.LiveCount;
        var overflow = liveSlots > RailSlotGeometry.Capacity(SlotMetrics, height);

        var threatRow = GreatestThreatRow(live);
        var hoveredValueTop = float.NaN;
        var usedSlots = 0;
        var shownRows = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (RailSlotGeometry.RowPlacement(SlotMetrics, height, rows, i, liveSlots)
                is not (double top, int span))
                break;
            // Every live row gets its own prediction, from per-creature brackets and pool estimates,
            // not just the current target.
            DrawOpponentSlot(canvas, (float)top, rows[i], i == threatRow, span);
            if (i == NpcValueHoverRow && rows[i].Value is not null)
                hoveredValueTop = (float)top;
            usedSlots += span;
            shownRows++;
        }
        var y = (float)RailSlotGeometry.SlotTop(SlotMetrics, height, usedSlots);

        // The overflow row is a tail of the live roster, so it sits directly above the last live slot,
        // not with the dead. Compact like the dead strip: one line of text does not need a slot's
        // height.
        if (overflow)
        {
            y += SlotHeight - OverflowRowHeight;
            DrawOverflowRow(canvas, y, rows, shownRows, live.Roster);
        }

        var stack = RailSlotGeometry.LiveStackHeight(
            SlotMetrics, usedSlots, overflow ? OverflowRowHeight : 0);
        DrawDeadStrip(
            canvas, (float)RailSlotGeometry.DeadStripBottom(SlotMetrics, height, stack),
            live.DeadStripHistory);

        // Drawn last, over every tile and the strip, so a readout the pointer holds open is not
        // overdrawn by the row below it. It covers its own tile's two damage rows (the tile being
        // interrogated), as the encounter tip covers the tick gauge.
        if (!float.IsNaN(hoveredValueTop))
        {
            var row = rows[NpcValueHoverRow];
            DrawTipChip(
                canvas,
                $"{row.Name} is worth {row.Value} points if killed",
                hoveredValueTop + TileHealthBaseline + 6f,
                Pad, Content);
        }
    }

    /// <summary>
    /// The settled dead: every combat ending this session, one row each, in a compact top-anchored
    /// strip.
    ///
    /// <para>The strip grows downward when an NPC dies, since the change carries information. The live
    /// stack below is bottom-anchored and sized from the full rail height, so a death cannot move it.
    /// When the two regions meet, the dead strip gives.</para>
    ///
    /// <para>One row per ending, session-scoped, except that a row absorbs the flights of that
    /// creature directly before it, drawn as retry marks after the word
    /// (<see cref="CombatEndingCoalescer"/>). <paramref name="history"/> is chronological, oldest
    /// first; <see cref="SidePanelViewModel.BuildDeadStripHistory"/> stitches the session archive to
    /// the current encounter's endings and coalesces them, so this method lays rows out and truncates
    /// from the front when more than fit.</para>
    ///
    /// <para>Every <see cref="FightOutcome"/> gets its own row and word
    /// (<see cref="RailReadout.OutcomeWord"/>); a slight tint marks the off-nominal endings
    /// (<see cref="OutcomeTint"/>) without replacing the word.</para>
    ///
    /// <para>Truncation drops the oldest: when more endings exist than the available height shows, the
    /// top row becomes a dimmed "+N earlier" marker and the newest entries fill the rest.</para>
    /// </summary>
    private void DrawDeadStrip(SKCanvas canvas, float floor, IReadOnlyList<CombatEnding> history)
    {
        _deadBandsHistory = history;
        if (history.Count == 0)
            return;

        var startY = Pad + DeadLineHeight;
        // Row-count/truncation arithmetic lives in RailSlotGeometry so Mucka.Util.Tests can pin it
        // (this class is an SKCanvasView). See RailSlotGeometry.PlanDeadStrip for the capacity-1 rule
        // (show the newest ending rather than a marker with nothing under it). The separator heights
        // are the constants this method draws with, so the plan and the paint agree.
        var plan = RailSlotGeometry.PlanDeadStrip(
            floor, startY, DeadLineHeight,
            DeadStripEncounterSeparatorHeight, DeadStripResetSeparatorHeight, history);

        var y = startY;
        if (plan.ShowMarker)
        {
            _text.Color = InkDim;
            canvas.DrawText(
                "+" + plan.HiddenCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + " earlier",
                Pad, y, SKTextAlign.Left, _smallFont, _text);
            y += DeadLineHeight;
        }

        var nowUtc = DateTime.UtcNow;
        for (var i = plan.ShownStart; i < history.Count; i++)
        {
            var ending = history[i];
            // "Recent" is a window off the game's own tick (DeadStripRecentWindowMs). A null EndedUtc
            // reads as not recent; no timestamp is invented.
            var age = ending.EndedUtc is DateTime endedUtc ? (nowUtc - endedUtc).TotalMilliseconds : double.MaxValue;
            var isRecent = age >= 0 && age < DeadStripRecentWindowMs;
            var font = isRecent ? _smallFontBold : _smallFont;

            // Two lines per ending: the creature and what it cost above, how it ended and what it cost
            // the player below. The exchange summary is where a finished fight's figures survive; its
            // tile is gone.
            var nameBaseline = y - DeadSubLineHeight;
            _deadRowBands.Add(new DeadRowBand(nameBaseline - DeadRowAscent, y + DeadRowDescent, i));

            _text.Color = Ink;
            canvas.DrawText(
                Ellipsize(ending.Label, DeadNameWidth, font), Pad, nameBaseline, SKTextAlign.Left,
                font, _text);

            var outcomeColor = ending.Outcome == FightOutcome.Died ? Hostile : OutcomeTint(InkDim, ending.Outcome);
            var outcomeWord = Ellipsize(RailReadout.OutcomeWord(ending.Outcome), DeadNameWidth, font);
            _text.Color = outcomeColor;
            canvas.DrawText(outcomeWord, Pad, y, SKTextAlign.Left, font, _text);
            if (ending.Retries > 0)
                DrawRetryMarks(canvas, Pad + font.MeasureText(outcomeWord), y, ending.Retries, outcomeColor);

            // The score MUD2 announced against this ending, when one was paired to it; never a zero
            // (see CombatEnding.ScoreAwarded: the pairing is an inference, and null means no
            // announcement). Three tones:
            //   a kill      +205   amber, the panel's award colour
            //   it fled     +158   green: it got away and paid
            //   you fled    -438   dimmed red, a price already paid rather than an alarm; full
            //                      Hostile on this strip is for the player's death
            // The sign is carried in the value, so the label and the tone cannot disagree.
            if (ending.ScoreAwarded is int award && award != 0)
            {
                _text.Color = award < 0
                    ? HostileDim
                    : ending.Outcome == FightOutcome.CFled ? Reward : Caution;
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                canvas.DrawText(
                    (award < 0 ? "-" : "+") + Math.Abs(award).ToString(culture),
                    Pad + DeadNameWidth + DeadScoreWidth, nameBaseline, SKTextAlign.Right,
                    _statSmallFont, _text);
            }

            DrawDeadExchange(canvas, nameBaseline, ending.Dealt, inbound: true, byPlayer: true);
            DrawDeadExchange(canvas, y, ending.Taken, inbound: false, byPlayer: false);

            // The grouping separator, if any, goes between this row and the next shown one: not above
            // the topmost shown row or below the newest. RailSlotGeometry.SeparatorBetween is the call
            // PlanDeadStrip's budgeting made for this pair.
            if (i < history.Count - 1)
            {
                var kind = RailSlotGeometry.SeparatorBetween(ending, history[i + 1]);
                if (kind != DeadStripSeparatorKind.None)
                {
                    var allowance = kind == DeadStripSeparatorKind.Reset
                        ? DeadStripResetSeparatorHeight
                        : DeadStripEncounterSeparatorHeight;
                    DrawDeadStripSeparator(canvas, y, allowance, kind);
                    y += DeadLineHeight + allowance;
                    continue;
                }
            }
            y += DeadLineHeight;
        }
    }

    /// <summary>
    /// One grouping line between two dead-strip rows: <see cref="DeadStripSeparatorKind.Encounter"/>
    /// (1px dotted, <c>TerminalTheme.Palette[3]</c>, the amber the off-nominal outcome tint uses) or
    /// <see cref="DeadStripSeparatorKind.Reset"/> (2px solid, <see cref="Ink"/>). Centered in the
    /// <paramref name="allowance"/> reserved for it, the figure
    /// <c>RailSlotGeometry.PlanDeadStrip</c> budgeted this boundary against.
    /// </summary>
    private void DrawDeadStripSeparator(
        SKCanvas canvas, float rowY, float allowance, DeadStripSeparatorKind kind)
    {
        // In the allowance: just below the row that has finished, above the next row's first line. A
        // row is two lines and extends upward from rowY.
        var lineY = rowY + DeadRowDescent + (allowance / 2f);
        if (kind == DeadStripSeparatorKind.Reset)
        {
            _stroke.Color = Ink;
            _stroke.StrokeWidth = 2f;
            _stroke.StrokeCap = SKStrokeCap.Butt;
            canvas.DrawLine(Pad, lineY, Pad + Content, lineY, _stroke);
            _stroke.StrokeWidth = 1f;
            return;
        }

        _stroke.Color = TerminalTheme.Palette[3];
        _stroke.StrokeWidth = 1f;
        _stroke.StrokeCap = SKStrokeCap.Round;
        _stroke.PathEffect = DashResetRule;
        canvas.DrawLine(Pad, lineY, Pad + Content, lineY, _stroke);
        _stroke.PathEffect = null;
        _stroke.StrokeCap = SKStrokeCap.Butt;
    }

    /// <summary>How long an ending stays drawn in bold: four combat ticks
    /// (<see cref="Mucka.Combat.CombatTiming.TickMilliseconds"/>). Four is the generous end: missing a
    /// recent ending reads as it having already faded from notice.</summary>
    private static readonly double DeadStripRecentWindowMs = Mucka.Combat.CombatTiming.TickMilliseconds * 4.0;

    /// <summary>
    /// The dead strip's tint over <see cref="FightOutcome"/>: a slight yellow marks the endings where
    /// the creature was not cleanly killed, a slight red a player flee. Only the outcome word is
    /// recoloured, never the name beside it, and the word (MUD2's own vocabulary) is never replaced.
    /// <see cref="HueOnly"/> keeps the tint from turning into brightness.
    ///
    /// <para>Yellow: <see cref="FightOutcome.CFled"/> and <see cref="FightOutcome.CFledFail"/> (the
    /// creature left alive); <see cref="FightOutcome.Withdraw"/> (a mutual withdraw);
    /// <see cref="FightOutcome.NoMore"/> (no kill line printed and nothing credited; see its doc
    /// comment); <see cref="FightOutcome.EndOther"/> (the game closed the fight without saying why);
    /// <see cref="FightOutcome.Interrupted"/> (the client ended the encounter because the world went
    /// away: reset, logout, room change, exit); <see cref="FightOutcome.FateUnseen"/> (a Creature still
    /// inside the unseen group when the encounter closed, its ending unstated).</para>
    ///
    /// <para>Red: <see cref="FightOutcome.UFled"/> and <see cref="FightOutcome.UFledFail"/>, the
    /// player's own flee, successful or not (a failed attempt is charged too; see UFledFail's doc
    /// comment).</para>
    ///
    /// <para><see cref="FightOutcome.Kill"/> gets no tint. <see cref="FightOutcome.Died"/> (the player's
    /// permadeath) is excluded and stays full <see cref="Hostile"/> at the call site.</para>
    /// </summary>
    private static SKColor OutcomeTint(SKColor baseColor, FightOutcome outcome) => outcome switch
    {
        FightOutcome.CFled or FightOutcome.CFledFail or FightOutcome.Withdraw
            or FightOutcome.NoMore or FightOutcome.EndOther or FightOutcome.Interrupted
            or FightOutcome.FateUnseen
            => HueOnly(baseColor, TerminalTheme.Palette[3], OutcomeTintMix),
        FightOutcome.UFled or FightOutcome.UFledFail
            => HueOnly(baseColor, TerminalTheme.Palette[9], OutcomeTintMix),
        _ => baseColor,
    };

    /// <summary>The gap between an ending's two lines: the name on the upper line, the outcome word
    /// under it.</summary>
    private const float DeadSubLineHeight = 11f;

    /// <summary>How far the small font's descenders reach below a dead-strip baseline. Places the
    /// grouping separator clear of the row above it; approximate, since it only has to keep a 1px line
    /// out of a "g".</summary>
    private const float DeadRowDescent = 4f;

    /// <summary>How far the small font's capitals reach above a dead-strip baseline - the top of a
    /// row's hover band. Approximate like <see cref="DeadRowDescent"/>.</summary>
    private const float DeadRowAscent = 9f;

    /// <summary>One dead-strip row as last painted, in canvas units: its vertical extent and which
    /// ending in the history it drew.</summary>
    private readonly record struct DeadRowBand(float Top, float Bottom, int Index);

    /// <summary>The dead-strip rows the last paint drew, and the history it drew them from - what
    /// <see cref="DeadStripRowAt"/> answers against, so the row it names is the row on screen. Both
    /// written and read on the UI thread; refilled every paint without reallocating.</summary>
    private readonly List<DeadRowBand> _deadRowBands = new();
    private IReadOnlyList<CombatEnding>? _deadBandsHistory;

    /// <summary>The room an ending's left column takes; the name and the outcome word under it are
    /// ellipsized against it, so a long name does not run into the exchange summary opposite.</summary>
    private const float DeadNameWidth = 104f;
    private const float DeadScoreWidth = 44f;

    /// <summary>The overflow row's height: one line of text, so a line's worth rather than a live
    /// slot's, as for the dead strip.</summary>
    private const float OverflowRowHeight = 22f;

    /// <summary>The overflow row's text baseline, down from the row's top edge. All three of its
    /// texts sit on it.</summary>
    private const float OverflowBaseline = 15f;

    /// <summary>The "+N" count's left edge, in from <see cref="Pad"/>.</summary>
    private const float OverflowCountLeft = 10f;

    /// <summary>The names column: it starts <see cref="OverflowNamesLeft"/> in from
    /// <see cref="Pad"/>, clear of the "+N" count, and is ellipsized to end
    /// <see cref="OverflowNamesRightInset"/> short of the content's right edge.</summary>
    private const float OverflowNamesLeft = 42f;
    private const float OverflowNamesRightInset = 10f;

    /// <summary>The "N alive" figure's right edge, in from the content's right edge. It is
    /// right-aligned and nearer the edge than <see cref="OverflowNamesRightInset"/>, so a names
    /// string ellipsized to the full column width runs underneath it.</summary>
    private const float OverflowAliveRightInset = 8f;

    /// <summary>The corner radius of every tile-sized rectangle: the opponent slots, the player's
    /// tile, the overflow row, and the unseen badge's and tempo frames drawn around a slot.</summary>
    private const float TileCornerRadius = 5f;

    /// <summary>The gap between the bottom row's top edge and the lowest opponent slot; the geometry
    /// published to the float overlay reads the same number as the paint path.</summary>
    private const float SlotsGap = 6f;

    /// <summary>
    /// This panel's slot-layout constants for <see cref="RailSlotGeometry"/>, which owns the
    /// arithmetic and none of the numbers, so there is one copy.
    /// </summary>
    public static RailSlotMetrics SlotMetricsFor(bool showStats) => new(
        RailWidth: RailWidthFor(showStats), Pad: Pad, SlotHeight: SlotHeight, SlotGap: SlotGap,
        SlotsGap: SlotsGap, BottomRowHeight: BottomRowHeight, TickRowHeight: TickRowHeight,
        PlayerTileHeight: PlayerTileHeight, MaxSlots: MaxSlots);

    private RailSlotMetrics SlotMetrics => SlotMetricsFor(_showStats);

    /// <summary>
    /// Where roster row <paramref name="rosterIndex"/> is drawn, in dp from the panel
    /// content box's top-left, or null when that row has no slot of its own (it is in the overflow
    /// tail, or the panel has not been measured). Same contract and same reason as
    /// <see cref="TickTrackDp"/>: this canvas lays itself out in its design space
    /// (<see cref="RailWidthFor"/>) and scales it, so anything positioned in real dp needs the same
    /// factor.
    /// </summary>
    public static RailRect? OpponentSlotDp(
        double panelWidthDp, double panelHeightDp, int rosterIndex, int participantCount,
        bool showStats)
        => RailSlotGeometry.OpponentSlotDp(
            SlotMetricsFor(showStats), panelWidthDp, panelHeightDp, rosterIndex, participantCount);

    /// <summary>Where live roster row <paramref name="rosterIndex"/> of <paramref name="rows"/> is drawn,
    /// in dp from the panel content box's top-left, span and all - the rectangle the unseen badge's
    /// marquee rings. The caller's rows rather than this canvas's own <c>Live</c>, so a consumer
    /// reacting to the view model's republish is placed against the roster it is reacting to whether
    /// or not this canvas's binding has caught up. Null when the row has no pane of its own.</summary>
    public RailRect? RowRectDp(
        double panelWidthDp, double panelHeightDp, IReadOnlyList<RosterRow> rows, int rosterIndex, int liveCount)
        => RailSlotGeometry.RowRectDp(SlotMetrics, panelWidthDp, panelHeightDp, rows, rosterIndex, liveCount);

    /// <summary>Where the player's own tile is drawn, in dp from the panel content box's top-left.</summary>
    public static RailRect PlayerTileDp(double panelWidthDp, double panelHeightDp, bool showStats)
        => RailSlotGeometry.PlayerTileDp(SlotMetricsFor(showStats), panelWidthDp, panelHeightDp);

    /// <summary>
    /// The top-left corner a damage float starts from, in dp, not a pane to centre on; the float rises
    /// out of the badge from here.
    ///
    /// <para>Just right of the name as drawn, level with it:</para>
    /// <code>
    ///   Fred  -1
    ///   Jabberwocky427 -2
    /// </code>
    /// <para>so the number sits against its name, which gives up a straight column (floats step in and
    /// out with the name's length). Operator choice: beside the name is the only reliably empty space a
    /// badge has. Centring on the pane put the number on the wound phrase and the ladder bar; the
    /// pane's left edge put it on the name's glyphs; a fixed column past the widest name stranded it by
    /// the weapon.</para>
    ///
    /// <para>An instance method: x depends on the measured width of a string in a font, and both the
    /// font and the roster live here. The same <see cref="Ellipsize"/> call and bold-on-damage rule the
    /// name is drawn with keep the measurement and the drawing in step.</para>
    ///
    /// <para>Null when the row has no pane of its own. Returns a zero-size rect: a point.</para>
    /// </summary>
    /// <param name="rosterIndex"><see cref="Mucka.Combat.RailFloat.PlayerAnchor"/> for the player's
    /// own tile, which carries the persona name in the same place under the same rules.</param>
    public RailRect? FloatOriginDp(
        double panelWidthDp, double panelHeightDp, int rosterIndex, int participantCount)
    {
        if (panelWidthDp <= 0 || panelHeightDp <= 0)
            return null;

        float top;
        string name;
        bool tookDamage;
        if (rosterIndex == Mucka.Combat.RailFloat.PlayerAnchor)
        {
            top = (float)PlayerTileDp(panelWidthDp, panelHeightDp, _showStats).Top;
            name = _live.PlayerName ?? string.Empty;
            tookDamage = _live.PlayerTookDamageThisTick;
        }
        else
        {
            var rows = _live.Roster.Rows;
            if (RailSlotGeometry.RowRectDp(
                    SlotMetrics, panelWidthDp, panelHeightDp, rows, rosterIndex, participantCount)
                is not RailRect slot)
                return null;
            top = (float)slot.Top;
            // The unseen badge is titled "Unseen", and its floats sit beside that title.
            name = rows[rosterIndex].IsUnseen ? (AnonymousOpponent.Subject(rows[rosterIndex].Name) ?? rows[rosterIndex].Name) : rows[rosterIndex].Name;
            tookDamage = rows[rosterIndex].TookDamageThisTick;
        }

        var k = panelWidthDp / RailWidthFor(_showStats);
        var font = tookDamage ? _nameBoldFont : _nameFont;
        // Ellipsized first, exactly as DrawOpponentSlot and the player tile do: past SlotNameWidth
        // the name stops growing and so must this.
        var drawn = font.MeasureText(Ellipsize(name, SlotNameWidth, font));
        return new RailRect(
            (TileTextLeft + drawn + FloatNameGap) * k, top + (FloatOriginTop * k), 0, 0);
    }

    /// <summary>The breathing room between the name and the number beside it.</summary>
    private const float FloatNameGap = 8f;

    /// <summary>A float's top edge within its pane: the name row, so the rise carries it up and out of
    /// the badge.</summary>
    private const float FloatOriginTop = 2f;

    /// <summary>One opponent: the ladder bar, the name, and the game's wound phrase, verbatim in the
    /// terminal's monospace so it matches what the player just read in the scroll.</summary>
    private void DrawOpponentSlot(SKCanvas canvas, float y, RosterRow row, bool isGreatestThreat, int span = 1)
    {
        // A Creature's row is one slot. An unseen badge is as many as the unseen opponents it stands
        // for (RosterRow.SlotSpan, clamped by RailSlotGeometry.RowPlacement to what fits): operator
        // rule, the badge's size is the count. Its standard tile content sits in the top slot's worth;
        // the slots below list who it stands for.
        var height = (float)RailSlotGeometry.RowHeight(SlotMetrics, span);
        _fill.Color = row.IsCurrentTarget
            ? new SKColor(0x61, 0xd6, 0xd6, 0x14)
            : new SKColor(0xff, 0xff, 0xff, 0x08);
        canvas.DrawRoundRect(Pad, y, Content, height, TileCornerRadius, TileCornerRadius, _fill);

        // The current target is marked inside its own slot, not by being bigger (a size change moves
        // everything around it). Drawn for the target only: the non-target bar was Rule on the panel's
        // ground (contrast 1.36:1), too faint to mark anything, and occupied the strip the badge now
        // needs.
        if (row.IsCurrentTarget)
        {
            _fill.Color = TerminalTheme.Palette[14];
            canvas.DrawRect(Pad, y, 3f, height, _fill);
        }

        // The engagement's frame carries the same dash-density language as its prediction bands:
        // solid when blows are landing, decaying to dotted when not. Its rectangle is the slot's own,
        // so only the dash changes. The unseen badge has its own frame instead: the tempo of blows on
        // "something" says nothing about any one Creature it stands for.
        if (row.IsUnseen)
            DrawUnseenFrame(canvas, Pad, y, Content, height);
        else
            DrawTempoFrame(canvas, Pad, y, Content, height, row.YourTempo, isGreatestThreat);

        // Line 1: the creature and what it is holding.
        //
        // Bold only on a tick this creature took a blow on: in a pack, which of them is being worked
        // on. See Mucka.Combat.TickDamageEmphasis for the rule and the carry-forward behind the flag.
        //
        // The unseen badge's title is AnonymousOpponent.GroupAsSubject.
        var nameFont = row.TookDamageThisTick ? _nameBoldFont : _nameFont;
        var title = row.IsUnseen ? (AnonymousOpponent.Subject(row.Name) ?? row.Name) : row.Name;
        DrawMarkedText(
            canvas, Ellipsize(title, SlotNameWidth, nameFont), TileTextLeft, y + TileNameBaseline,
            SKTextAlign.Left, nameFont,
            row.IsCurrentTarget ? InkBright : Ink, row.Novelty);

        if (row.IsUnseen)
            DrawUnseenList(canvas, y, span, row.UnseenLabel!);

        // What this creature is fighting with, right-aligned opposite its name: a per-participant fact
        // belongs on the participant, not in the player's own weapon column.
        //
        // Blank when unknown, not "unarmed". RosterRow.NpcWeapon is the weapon it has announced, and
        // its only source is the "has started to use the X to fight!" line, which a creature that
        // walked in already armed never prints. "unarmed" would turn an unknown into a measured claim
        // on the readout that decides whether a fight is survivable (rule 5 inverted). The client
        // cannot tell empty hands from silence, so the slot stays reserved and empty. The badge's name
        // row carries its list instead; a weapon "something" announced cannot be pinned on one of them.
        if (!row.IsUnseen && row.NpcWeapon is { Length: > 0 } npcWeapon)
        {
            _text.Color = Hostile;
            canvas.DrawText(
                Ellipsize(CombatComposition.DisplayName(npcWeapon), SlotWeaponWidth, _weaponFont),
                TileTextRight, y + TileNameBaseline, SKTextAlign.Right, _weaponFont, _text);
        }

        // Line 2: the game's own words.
        DrawWoundPhrase(canvas, TileTextLeft, y + TileHealthBaseline, row);

        // The ladder: the rungs and the two prediction lanes, as a bar (see DrawVitalityBar).
        DrawVitalityBar(
            canvas, y + TileBarTop, Pad, Content, row.Vitality, row.NextBlow, row.BlowAfter,
            Vitality, row.IsHealthStale);

        // The exchange: what the player has done to it, what it has done back, and the timeline of
        // the swings. An opponent's tile shows what it is taking on top (the player's blows, white)
        // and what it deals underneath (its own, red); see DrawStatRow for why position and colour
        // answer different questions.
        DrawStatRow(canvas, y + TileUpperBaseline, row.Dealt, inbound: true, byPlayer: true);
        DrawStatRow(canvas, y + TileLowerBaseline, row.Taken, inbound: false, byPlayer: false);
        // Only the spark answers to the stats switch. The two damage rows are the badge's own figures
        // and stay either way: they run from StatMarkLeft to StatDptLeft + StatDptWidth, inside the
        // narrow content width as well as the wide one. The spark, from SparkLeft to the right edge,
        // is what the extra width buys.
        if (_showStats)
            DrawSpark(canvas, y + TileSparkCentre, row.Exchange, subjectIsPlayer: false);

        // The current-target stripe is redrawn last, over the ladder: the bar spans the tile's full
        // width from x=Pad, where the stripe sits, and the bar's fill would punch part of it out.
        if (row.IsCurrentTarget)
        {
            _fill.Color = TerminalTheme.Palette[14];
            canvas.DrawRect(Pad, y, 3f, height, _fill);
        }
    }

    /// <summary>
    /// The unseen badge's frame: a still dashed edge in the caution colour, on every platform. The
    /// operator's marquee (dots stepping along the edge just outside this frame) is not drawn here,
    /// as this canvas never animates (Invariant #1); on Windows it is a Composition sibling,
    /// <c>UnseenMarquee</c>, ringing the rectangle <see cref="RowRectDp"/> reports for the row.
    /// </summary>
    private void DrawUnseenFrame(SKCanvas canvas, float x, float y, float width, float height)
    {
        var inset = UnseenStroke / 2f;
        _stroke.Color = Caution;
        _stroke.StrokeWidth = UnseenStroke;
        _stroke.StrokeCap = SKStrokeCap.Butt;
        _stroke.PathEffect = DashUnseen;
        canvas.DrawRoundRect(x + inset, y + inset, width - UnseenStroke, height - UnseenStroke, TileCornerRadius, TileCornerRadius, _stroke);
        _stroke.PathEffect = null;
        _stroke.StrokeWidth = 1f;
    }

    private const float UnseenStroke = 2f;

    /// <summary>
    /// Who the unseen badge stands for: its <see cref="RosterRow.UnseenLabel"/>, one entry per slot of
    /// its height. The first entry sits on the name row, right-aligned where a Creature's weapon goes;
    /// each further entry gets the slot below, on that slot's name baseline. The entries are the
    /// parked Creatures by name, then one <see cref="ParticipantRoster.UnknownMark"/> per participant
    /// nobody has named (a badge holding the parked rat3 and two unnamed participants reads "rat3",
    /// "???", "???" under its title). The first slot's worth is otherwise the ordinary tile; the
    /// exchange rows and spark are the unseen group's fight. The named entries below are dim: they are
    /// the client's bookkeeping, not anything the game said.
    /// </summary>
    private void DrawUnseenList(SKCanvas canvas, float y, int span, string label)
    {
        var entries = label.Split(", ");
        var pitch = (float)RailSlotGeometry.SlotPitch(SlotMetrics);
        // More entries than slots: the badge was clamped to what fits (RailSlotGeometry.RowPlacement)
        // and says so - on the name row when that is the only row it has, else in its last slot.
        var clipped = entries.Length - span;
        var clippedMark = "+" + clipped.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var head = clipped > 0 && span == 1 ? entries[0] + " " + clippedMark : entries[0];
        _text.Color = Caution;
        canvas.DrawText(
            Ellipsize(head, SlotWeaponWidth, _weaponFont),
            TileTextRight, y + TileNameBaseline, SKTextAlign.Right, _weaponFont, _text);
        for (var i = 1; i < entries.Length && i < span; i++)
        {
            var slotTop = y + (i * pitch);
            _stroke.Color = Rule;
            canvas.DrawLine(TileTextLeft, slotTop - (SlotGap / 2f), TileTextRight, slotTop - (SlotGap / 2f), _stroke);
            _text.Color = entries[i] == ParticipantRoster.UnknownMark ? Caution : InkDim;
            canvas.DrawText(
                Ellipsize(entries[i], SlotNameWidth, _nameFont),
                TileTextLeft, slotTop + TileNameBaseline, SKTextAlign.Left, _nameFont, _text);
            if (i == span - 1 && clipped > 0)
            {
                _text.Color = Caution;
                canvas.DrawText(clippedMark, TileTextRight, slotTop + TileNameBaseline, SKTextAlign.Right, _nameFont, _text);
            }
        }
    }

    /// <summary>
    /// Room for the creature's name and for the weapon opposite it. Both fixed, not measured off the
    /// content: a name allowed to grow into the weapon's space would move the weapon.
    ///
    /// <para>There are no per-row damage figures: how hard a creature hits is the two rDPT lanes on the
    /// player's own bar, how fast the fight goes is the tempo frame, and how much of the creature is
    /// left is the badge.</para></summary>
    private const float SlotNameWidth = 168f;
    private const float SlotWeaponWidth = 152f;
    private const float TileInset = 6f;
    private const float TileTextLeft = Pad + TileInset;
    private float TileTextRight => Pad + Content - TileInset;

    /// <summary>Room for the game's wound phrase on the row below. Wider than the name's: the only
    /// thing to its right on that row is the damage pair, which starts further over than the weapon
    /// does. The longest phrase in NpcHealthRungs ("superficially injured") fits.</summary>
    private float SlotPhraseWidth => Content - (TileInset * 2f);

    /// <summary>
    /// The game's own words about this creature, verbatim, under its name: the wound phrase, and the
    /// <c>diagnose</c> band beside it when one has been taken.
    ///
    /// <para>The phrase stays although the bar carries a number-shaped reading, and is the only reading
    /// when the bar has none. It is MUD2's own vocabulary, what the player just read in the scroll,
    /// and per individual where the bar's track is per species.</para>
    ///
    /// <para>It fades and stays: after <see cref="RosterRow.StaleAfterSeconds"/> it is drawn dim, with
    /// no timestamp and no words about age, for the rest of the engagement. A creature re-engaged long
    /// after breaking off starts without one
    /// (<c>CombatStatsAggregator.HealthCarriesAcrossDisengagementSeconds</c>).</para>
    ///
    /// <para>The diagnose band is the one exception to the no-absolute-figures rule. Every stamina
    /// figure the estimator produces stays under the hood because the player cannot check it, whereas
    /// MUD2 printed the diagnose number to them. What is drawn is that number carried forward by the
    /// damage landed since (about this individual, no species model in it, the arithmetic the seal
    /// beside it fills to); the printed pair alone stops being true on the next blow. It is drawn
    /// brighter than the phrase because it is a measurement, right-aligned so a long phrase ellipsizes
    /// into the gap.</para>
    ///
    /// <para>The figure has its own fade on its own clock. Landed blows keep it current; regeneration,
    /// which MUD2 never announces, is not accounted for. It dims to <see cref="StaleReadAlpha"/> once
    /// the probe is older than <see cref="RosterRow.StaminaReadStaleAfterSeconds"/> and stays there;
    /// it does not key on the wound phrase's staleness, a different claim.</para>
    /// </summary>
    private void DrawWoundPhrase(SKCanvas canvas, float x, float baseline, RosterRow row)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        if (row.StaminaRead is { } read)
        {
            // The printed pair is the fallback for the one case the arithmetic refuses: the player has
            // out-dealt even the probe's upper end and the Creature is still standing, so the aged band
            // contradicts itself. The game's own sentence survives there; never a zero, which would
            // render a live Creature as measured empty (NpcStaminaReading.Current).
            var (low, high) = read.TryCurrent(out var agedLow, out var agedHigh)
                ? (agedLow, agedHigh)
                : (read.PrintedLow, read.PrintedHigh);
            var band = low.ToString(culture) + "-" + high.ToString(culture);
            _text.Color = row.IsStaminaReadStale ? InkBright.WithAlpha(StaleReadAlpha) : InkBright;
            canvas.DrawText(band, x + SlotPhraseWidth, baseline, SKTextAlign.Right, _rungFont, _text);
        }

        // What killing it is worth, after the rung word, in the slot the player's tile uses for their
        // stamina figure, at its own fixed origin so it does not move as the phrase changes length.
        //
        // A bare number where the player's badge shows "(61/105)" could be read as the creature's
        // stamina, a figure this panel never implies it knows. Four things separate them: it is never
        // a fraction, it is gold rather than the condition's tone, it carries its unit
        // ("{value}pts", tooltip "{id} is worth {value} points if killed"), and a hover readout says
        // the whole sentence.
        //
        // Null is "never probed" and draws nothing; zero is a legal answer (the ox) and draws. See
        // FightAccumulator.Value.
        if (row.Value is int value)
        {
            var points = Ellipsize(value.ToString(culture) + "pts", NpcValueWidth, _rungFont);
            _text.Color = TerminalTheme.Palette[3];
            canvas.DrawText(points, x + NpcValueLeft, baseline, SKTextAlign.Left, _rungFont, _text);

            // The half link's dotted underline, drawn at rest rather than on hover (unlike the
            // encounter headings'): it is the figure's only sign that a readout is behind it. See
            // HalfLinkInk; the idiom is the client's.
            _stroke.Color = HalfLinkInk;
            _stroke.PathEffect = DashHalfLink;
            canvas.DrawLine(
                x + NpcValueLeft, baseline + 2f,
                x + NpcValueLeft + _rungFont.MeasureText(points), baseline + 2f, _stroke);
            _stroke.PathEffect = null;
        }

        if (row.HealthPhrase is not { Length: > 0 } raw)
            return;

        _text.Color = row.IsHealthStale ? InkDim : Ink;
        canvas.DrawText(
            Ellipsize(NpcHealthRungs.Label(raw), NpcPhraseWidth, _rungFont),
            x, baseline, SKTextAlign.Left, _rungFont, _text);
    }

    /// <summary>
    /// Room for a creature's wound phrase, and where its value sits after it.
    ///
    /// <para>Fixed rather than shared out like the player tile's word column: this line has no
    /// alt-weapon group on its right, only the diagnose band, right-aligned at the far edge. Sized to
    /// clear the longest phrase NpcHealthRungs produces ("superficially injured") rather than truncate
    /// the game's own words, the last thing on the tile that may be traded for space.</para>
    ///
    /// <para>Both fixed, so neither moves when the other's content changes.</para>
    /// </summary>
    private const float NpcPhraseWidth = 156f;
    private const float NpcValueLeft = NpcPhraseWidth + 4f;

    /// <summary>Room for the value and its unit: five digits plus "pts" in the rung font. EVIDENCE: the
    /// highest observed value is the levelled thief at 1400. The diagnose band's worst case,
    /// right-aligned at the tile's far edge, still starts to the right of where this ends.</summary>
    private const float NpcValueWidth = 58f;

    /// <summary>The value's hover box, relative to its text baseline: how far above the baseline it
    /// starts and how tall it is. The drawn extent (rung font cap height, dotted underline) plus slack
    /// either side.</summary>
    private const float NpcValueBoxLift = 11f;
    private const float NpcValueBoxHeight = 15f;

    /// <summary>
    /// The rung ladder as a horizontal bar, filling from the left with what is left.
    ///
    /// <para>A ladder, not a stamina bar: every creature has the same number of rungs
    /// (<c>NpcHealthRungs.Rungs</c>); a giant's rungs are worth more stamina and are labelled with
    /// different words. The bar is notched into rungs and the boundary is how far up that ladder the
    /// creature has been driven. The estimator's absolute figures stay under the hood, placing the
    /// boundary more finely inside the rung the descriptor gave; none is drawn.</para>
    ///
    /// <para>The boundary's two sides differ: hard on the near side (the creature has at least that
    /// much) and a fade beyond it. Averaging them into one edge would turn what the game said into a
    /// number it never gave. A <c>diagnose</c> probe, the one direct measurement MUD2 offers, earns a
    /// bright tick at the hard edge; it is the exception to the no-absolute-figures rule because the
    /// game printed that number to the player.</para>
    ///
    /// <para>An unmet creature draws full, not empty and not absent: empty reads as nearly dead and
    /// absent as safe, while a creature nobody has a reading on is the most dangerous thing standing in
    /// the room. It is an ordinary state: the player swings at one creature at a time, so in a pack
    /// every other tile sits here. It is drawn in <see cref="SealUnknown"/> with a mark in it.</para>
    ///
    /// <para>The wound phrase beside the bar is the bind between the bar and the words MUD2 printed, and
    /// the last thing on the tile that may be traded for space (see
    /// <see cref="DrawWoundPhrase"/>).</para>
    ///
    /// <para>The plan comes from <see cref="StaminaSeal.Plan"/>, shared with the player's own bar so the
    /// two agree about where a boundary is. Its arcs are degrees clockwise from the top with the lit
    /// portion running to 360; <c>RailReadout.RemainingWidth</c> converts them.</para>
    ///
    /// <para>The two prediction lanes sit in a strip under the fill, one in front of the other, coloured
    /// by which blow they are; hue alone does not carry that.</para>
    /// </summary>
    private void DrawVitalityBar(
        SKCanvas canvas, float top, float x, float width,
        VitalityBand? vitality, DamageBand? nextBlow, DamageBand? blowAfter,
        SKColor color, bool stale)
    {
        var plan = StaminaSeal.Plan(vitality, nextBlow, blowAfter);

        _fill.Color = SealTrack;
        canvas.DrawRect(x, top, width, TileBarFillHeight, _fill);

        if (plan.Shape == SealShape.Unmet)
        {
            // Full width, in the unknown tone, with a mark in it: a row with no fight record behind it
            // (an Unseen badge). A named creature with no current reading is drawn full instead.
            _fill.Color = SealUnknown;
            canvas.DrawRect(x, top, width, TileBarFillHeight, _fill);
            DrawRungNotches(canvas, x, top, width);
            _text.Color = InkBright;
            canvas.DrawText("?", x + (width / 2f), top + TileBarFillHeight - 1f,
                SKTextAlign.Center, _statSmallFont, _text);
            return;
        }

        var lit = stale ? VitalityStale : color;

        // The soft half first, so the hard edge draws over it: the creature has at least the hard
        // fraction and possibly as much as the soft one, and painting the certain part last makes the
        // boundary read as a boundary.
        if (plan.LitSoft is { } soft)
        {
            _fill.Color = Dim(lit, 0.42f);
            canvas.DrawRect(
                x, top, RailReadout.RemainingWidth(soft.StartDegrees, width), TileBarFillHeight, _fill);
        }

        if (plan.LitHard is { } hard)
        {
            _fill.Color = lit;
            canvas.DrawRect(
                x, top, RailReadout.RemainingWidth(hard.StartDegrees, width), TileBarFillHeight, _fill);
        }

        DrawRungNotches(canvas, x, top, width);

        // A diagnose reading is a number MUD2 printed to the player in so many words, so its hard edge
        // earns a bright tick - the one measurement on this side of the panel.
        if (plan.Measured && plan.LitHard is { } measured)
        {
            _fill.Color = InkBright;
            canvas.DrawRect(
                x + RailReadout.RemainingWidth(measured.StartDegrees, width) - 1f, top - 1f, 1.5f,
                TileBarFillHeight + 2f, _fill);
        }

        DrawPredictionLane(canvas, plan.BlowAfter, x, top, width, PredictAfter);
        DrawPredictionLane(canvas, plan.NextBlow, x, top, width, PredictNext);
    }

    /// <summary>One cut in the fill per rung boundary, painted in the panel's ground so they read as
    /// gaps in the ladder, not marks on it.</summary>
    private void DrawRungNotches(SKCanvas canvas, float x, float top, float width)
    {
        _fill.Color = PanelGround;
        for (var rung = 1; rung < NpcHealthRungs.Rungs; rung++)
            canvas.DrawRect(x + (width * rung / NpcHealthRungs.Rungs), top, 1f, TileBarFillHeight, _fill);
    }

    /// <summary>One prediction band, in the lane under the fill. Nothing is drawn when the band is
    /// absent: an unsupported prediction looks like no prediction, not a small one.</summary>
    private void DrawPredictionLane(
        SKCanvas canvas, SealArc? arc, float x, float top, float width, SKColor color)
    {
        if (arc is not { } band)
            return;

        var far = RailReadout.RemainingWidth(band.StartDegrees, width);
        var near = RailReadout.RemainingWidth(band.StartDegrees + band.SweepDegrees, width);
        var span = Math.Max(far - near, 1.5f);

        _fill.Color = color;
        canvas.DrawRect(x + near, top + (TileBarLaneTop - TileBarTop), span, TileBarLaneHeight, _fill);
    }

    /// <summary>The incoming side's second colour. A <see cref="Dim"/> rather than an alpha fade,
    /// like every other de-emphasis on this canvas; against the near-black ground they look the same
    /// and a dim needs no compositing.</summary>
    private static readonly SKColor HostileDim = Dim(Hostile, 0.72f);

    /// <summary>How far a cell that has nothing to say is pushed back.</summary>
    private const float GhostDim = 0.8f;

    /// <summary>
    /// One direction of the exchange: mark, running total, blow shape, drain rate.
    ///
    /// <para>Four fixed columns, so the tile's two rows lock to each other. The columns are positions,
    /// not a measured flow, so sizes inside a group cannot move the group.</para>
    ///
    /// <para>An empty row names its own cells rather than printing dashes. Rule 5 holds either way: a
    /// word cannot be read as a measurement any more than a dash can.</para>
    ///
    /// <para>Row position and row colour answer different questions. Every badge is about its own
    /// subject: the upper row is what that subject is taking and the lower row what it is dealing, so
    /// an opponent's tile leads with the damage the player put into it and the player's tile with the
    /// damage coming back. The colour says who threw the blow, white for the player and red for a
    /// creature, so the two tiles do not invert into each other's colours.</para>
    /// </summary>
    /// <param name="inbound">Which mark to draw: the upper row of a tile takes the inward mark, the
    /// lower row the outward one, regardless of whose blow the row describes.</param>
    /// <param name="byPlayer">Whose blow this is. Decides the colour and whether the total is a
    /// bracket - MUD2 brackets the player's own blows and states a creature's exactly.</param>
    private void DrawStatRow(
        SKCanvas canvas, float baseline, ExchangeLine line, bool inbound, bool byPlayer)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var bright = byPlayer ? InkBright : Hostile;
        var dim = byPlayer ? InkDim : HostileDim;

        DrawDirectionMark(canvas, StatMarkLeft + 2f, baseline - 8.5f, !inbound, dim);

        if (!line.HasSamples)
        {
            _text.Color = Dim(dim, GhostDim);
            DrawGhostLabel(
                canvas, byPlayer ? "dmg done by" : "dmg done to",
                StatTotalLeft + (StatTotalWidth / 2f), baseline, SKTextAlign.Center, StatTotalWidth);
            // "low/high/avg", not "min/max/avg": on the outgoing side the outer two are the upper
            // bounds of the smallest and largest blows while the mean pools both ends, so three
            // identical (5-9) blows read 9 / 9 / 7, and a label promising a minimum below the average
            // would be contradicted by the commonest case. "low" and "high" say which blow.
            DrawGhostLabel(
                canvas, "low/high/avg",
                StatShapeLeft + (StatShapeWidth / 2f), baseline, SKTextAlign.Center, StatShapeWidth);
            DrawGhostLabel(
                canvas, "dmg/tick", StatDptLeft + StatDptWidth, baseline, SKTextAlign.Right, StatDptWidth);
            return;
        }

        // Centred so a wide outgoing bracket and a bare incoming figure share an axis.
        var total = byPlayer && line.Total.High > line.Total.Low
            ? line.Total.Low.ToString("0.#", culture) + "-" + line.Total.High.ToString("0.#", culture)
            : line.Total.High.ToString("0.#", culture);
        _text.Color = bright;
        canvas.DrawText(
            Ellipsize(total, StatTotalWidth, _rungFont),
            StatTotalLeft + (StatTotalWidth / 2f), baseline, SKTextAlign.Center, _rungFont, _text);

        DrawShapeGroup(canvas, baseline, line, bright, dim);

        // Zero means "under one tick elapsed", not "no damage" - see SidePanelViewModel.PerTick. It
        // draws as the unknown it is.
        if (line.PerTick > 0)
        {
            _text.Color = bright;
            canvas.DrawText(
                Ellipsize(line.PerTick.ToString("0.#", culture) + "/t", StatDptWidth, _rungFont),
                StatDptLeft + StatDptWidth, baseline, SKTextAlign.Right, _rungFont, _text);
        }
        else
        {
            _text.Color = Dim(dim, GhostDim);
            DrawGhostLabel(
                canvas, "dmg/tick", StatDptLeft + StatDptWidth, baseline, SKTextAlign.Right, StatDptWidth);
        }
    }

    /// <summary>A ghost label, shrunk to fit its column when the platform's face runs wide (the Mac
    /// fallback face) rather than printing into the neighbouring label; a narrow gutter keeps adjacent
    /// labels apart.</summary>
    private void DrawGhostLabel(SKCanvas canvas, string text, float x, float baseline, SKTextAlign align, float width)
    {
        const float Gutter = 6f;
        var avail = width - Gutter;
        var natural = _statSmallFont.MeasureText(text);
        if (natural <= avail)
        {
            canvas.DrawText(text, x, baseline, align, _statSmallFont, _text);
            return;
        }
        using var fitted = new SKFont(_statSmallFont.Typeface, _statSmallFont.Size * avail / natural);
        canvas.DrawText(text, x, baseline, align, fitted, _text);
    }

    /// <summary>
    /// The blow shape: smallest, largest, mean. The largest is drawn full size because it is the
    /// figure that kills you; the other two sit a size down, in three fixed slots with fixed
    /// separators, so the mixed sizes do not shift the group between rows.
    ///
    /// <para>On the outgoing side the outer two are upper bounds of brackets, and the mean pools both
    /// ends of every bracket. On the incoming side all three are exact. See
    /// <see cref="ExchangeLine"/>.</para>
    /// </summary>
    private void DrawShapeGroup(
        SKCanvas canvas, float baseline, ExchangeLine line, SKColor bright, SKColor dim)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        // One measured blow means the three figures cannot differ yet, so the outer two are pushed
        // back: nothing to compare.
        var outer = line.AllAlike ? Dim(dim, GhostDim) : dim;

        // Every figure is bounded to its own slot. The mean is drawn left-aligned from ShapeMeanLeft
        // and the dmg/tick column starts a fixed distance later, so a long mean would run into it, and
        // a long rate right-aligned in its own column would reach back the other way.
        //
        // Ellipsizing rather than widening the columns: the row's four fixed origins hold the two stat
        // rows in register with each other and with every other tile (see DrawStatRow), and a rare
        // truncated figure costs less than a group that shifts.
        _text.Color = outer;
        canvas.DrawText(
            Ellipsize(line.Min.ToString("0.#", culture), ShapeLowWidth, _statSmallFont),
            ShapeLowLeft + ShapeLowWidth, baseline, SKTextAlign.Right, _statSmallFont, _text);
        canvas.DrawText(
            "/", ShapeSep1Left + (ShapeSepWidth / 2f), baseline, SKTextAlign.Center, _statSmallFont, _text);
        canvas.DrawText(
            "/", ShapeSep2Left + (ShapeSepWidth / 2f), baseline, SKTextAlign.Center, _statSmallFont, _text);
        canvas.DrawText(
            Ellipsize(line.Mean.ToString("0.#", culture), StatDptLeft - ShapeMeanLeft, _statSmallFont),
            ShapeMeanLeft, baseline, SKTextAlign.Left, _statSmallFont, _text);

        _text.Color = bright;
        canvas.DrawText(
            Ellipsize(line.Max.ToString("0.#", culture), ShapeHighWidth, _rungFont),
            ShapeHighLeft + (ShapeHighWidth / 2f), baseline, SKTextAlign.Center, _rungFont, _text);
    }

    /// <summary>
    /// The exchange spark: one fixed slot per swing, in arrival order, off a shared baseline, the
    /// player's above it and the creature's below.
    ///
    /// <para>One strip, not two: stacked per-side strips read as two charts, and interleaving puts a
    /// swing next to its answer.</para>
    ///
    /// <para>A miss is a flat dash on its own side, and a blow of unknown size is a minimum bar, never
    /// a missing slot: the rhythm separates a creature that keeps missing from one that is not
    /// swinging.</para>
    ///
    /// <para>Incoming bars carry severity in height and in hue, both saturating at
    /// <see cref="RailReadout.SparkDamageCap"/>.</para>
    ///
    /// <para>It mirrors between the two kinds of tile, as the stat rows do: up is what the badge's
    /// subject is taking. On an opponent's tile the player's blows rise; on the player's own tile the
    /// creatures' blows rise.</para>
    ///
    /// <para>The newest mark is at the right edge: marks are laid out backwards from the right, so
    /// every later swing pushes the strip leftward and "now" stays put.</para>
    /// </summary>
    /// <param name="subjectIsPlayer">Whose tile this is. Decides which side of the baseline each
    /// swing goes: the subject's own blows fall, the blows landing on it rise.</param>
    private void DrawSpark(
        SKCanvas canvas, float centre, IReadOnlyList<SwingMark>? exchange, bool subjectIsPlayer)
    {
        _fill.Color = FrameTone;
        canvas.DrawRect(SparkLeft, centre, SparkWidth, 1f, _fill);

        if (exchange is null || exchange.Count == 0)
            return;

        var slots = (int)(SparkWidth / SparkPitch);
        var shown = Math.Min(exchange.Count, slots);
        var right = SparkLeft + SparkWidth;

        for (var n = 0; n < shown; n++)
        {
            // n = 0 is the newest, against the right edge; each older mark steps left.
            var mark = exchange[exchange.Count - 1 - n];
            var x = right - SparkBarWidth - (n * SparkPitch);

            // "Rises" means "this blow landed on the badge's subject". A creature's tile lifts the
            // player's blows; the player's tile lifts the creatures'.
            var rises = mark.Mine != subjectIsPlayer;

            if (!mark.IsHit)
            {
                _fill.Color = InkDim;
                canvas.DrawRect(x, rises ? centre - 3f : centre + 2f, SparkBarWidth, 2f, _fill);
                continue;
            }

            var height = mark.Measured && mark.Damage > 0
                ? RailReadout.SparkBarHeight(mark.Damage)
                : RailReadout.SparkMinBar;

            // Colour follows the actor, not the side of the line: the player's blows stay white on both
            // tiles while their position flips. An unmeasured blow takes the neutral dim tone, not the
            // bottom of the severity ramp, which would claim how hard the blow was. It still draws, at
            // the minimum height (rule 5: unknown looks unknown, not like a measured nothing).
            _fill.Color = !mark.Measured ? InkDim : mark.Mine ? Ink : IncomingRamp(mark.Damage);
            canvas.DrawRect(x, rises ? centre - height : centre + 1f, SparkBarWidth, height, _fill);
        }
    }

    /// <summary>Yellow through to bright red, saturating at <see cref="RailReadout.SparkDamageCap"/>.
    /// A blow of unknown size gets the bottom of it: its minimum height already says unknown, and a
    /// further colour on a mark that narrow would not be visible.</summary>
    private static SKColor IncomingRamp(double damage)
    {
        var t = Math.Clamp(damage / RailReadout.SparkDamageCap, 0.0, 1.0);
        return t < 0.5
            ? Tint(Caution, NoveltyUnfought, (float)(t * 2.0))
            : Tint(NoveltyUnfought, Hostile, (float)((t - 0.5) * 2.0));
    }

    /// <summary>The direction mark: a small filled triangle, drawn rather than typed (an arrow
    /// character would put a non-ASCII literal in the source).</summary>
    private void DrawDirectionMark(SKCanvas canvas, float x, float top, bool outgoing, SKColor color)
    {
        const float w = 6f;
        const float h = 8f;
        _arcPath.Reset();
        if (outgoing)
        {
            _arcPath.MoveTo(x, top);
            _arcPath.LineTo(x + w, top + (h / 2f));
            _arcPath.LineTo(x, top + h);
        }
        else
        {
            _arcPath.MoveTo(x + w, top);
            _arcPath.LineTo(x, top + (h / 2f));
            _arcPath.LineTo(x + w, top + h);
        }
        _arcPath.Close();

        _fill.Color = color;
        canvas.DrawPath(_arcPath, _fill);
    }

    /// <summary>
    /// One retry mark per flight a row absorbed (<see cref="CombatEnding.Retries"/>), after the
    /// outcome word. Kept inside <see cref="DeadNameWidth"/> so they never reach the exchange figures
    /// on the same baseline: when they will not all fit, one mark and the count are drawn instead.
    /// </summary>
    private void DrawRetryMarks(SKCanvas canvas, float left, float baseline, int retries, SKColor color)
    {
        const float gap = 3f;
        const float step = RetryMarkWidth + 2f;
        var x = left + gap;
        var room = Pad + DeadNameWidth - x;
        if (retries * step - 2f <= room)
        {
            for (var i = 0; i < retries; i++, x += step)
                DrawRetryMark(canvas, x, baseline, color);
            return;
        }

        if (RetryMarkWidth > room)
            return;
        DrawRetryMark(canvas, x, baseline, color);
        var count = "x" + retries.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (step + _smallFont.MeasureText(count) > room)
            return;
        _text.Color = color;
        canvas.DrawText(count, x + step, baseline, SKTextAlign.Left, _smallFont, _text);
    }

    private const float RetryMarkWidth = 8f;

    /// <summary>A clockwise circular arrow, drawn for the reason <see cref="DrawDirectionMark"/> gives;
    /// open at the top, the arrowhead pointing across the gap.</summary>
    private void DrawRetryMark(SKCanvas canvas, float x, float baseline, SKColor color)
    {
        const float r = 3f;
        var cx = x + (RetryMarkWidth / 2f);
        var cy = baseline - 3.5f;

        _arcPath.Reset();
        _arcPath.AddArc(new SKRect(cx - r, cy - r, cx + r, cy + r), -60f, 300f);
        _stroke.Color = color;
        _stroke.StrokeWidth = 1.1f;
        canvas.DrawPath(_arcPath, _stroke);
        _stroke.StrokeWidth = 1f;

        // The arc ends at 240 degrees, heading clockwise along (cos -30, sin -30).
        var endX = cx - (0.5f * r);
        var endY = cy - (0.866f * r);
        const float tx = 0.866f, ty = -0.5f;
        const float nx = 0.5f, ny = 0.866f;
        _arcPath.Reset();
        _arcPath.MoveTo(endX + (tx * 2.4f), endY + (ty * 2.4f));
        _arcPath.LineTo(endX + (nx * 2f), endY + (ny * 2f));
        _arcPath.LineTo(endX - (nx * 2f), endY - (ny * 2f));
        _arcPath.Close();
        _fill.Color = color;
        canvas.DrawPath(_arcPath, _fill);
    }

    /// <summary>
    /// The tempo frame: a border around an engaged widget whose dash density is how often blows are
    /// landing in it.
    ///
    /// <para>An opponent's slot carries the player's rate against that creature; the player's own tile
    /// carries the pooled incoming rate. The same language on both, so the pair reads as one
    /// exchange.</para>
    ///
    /// <para>Three states on two channels (density cannot carry them: a hit rate of zero and no swings
    /// at all are different claims):</para>
    /// <list type="bullet">
    /// <item>Nothing swung yet: four corner brackets, no sides. A shape, not a density, so it is not
    /// read as a position on the dash scale. In a pack every other live row sits here for the whole
    /// fight (the player swings at one creature at a time). It is also the only route into the state,
    /// since MUD2 prints a descriptor after every non-killing landed hit; see
    /// <c>DamagePrediction.Tempo</c> for why near-total coverage is a reason to keep this state.</item>
    /// <item>Blows landing below the corpus rate: a dashed frame, density carrying how far below.</item>
    /// <item>At or above it: solid.</item>
    /// </list>
    ///
    /// <para>No frame at all means not engaged (a resolved opponent, or the player between fights); the
    /// no-evidence state has a shape of its own so it is not confused with a quiet reading.</para>
    ///
    /// <para>The rectangle is fixed in all three; only the stroke changes.</para>
    /// </summary>
    private void DrawTempoFrame(
        SKCanvas canvas, float x, float y, float width, float height, SwingTempo tempo, bool accent = false)
    {
        var tempoStroke = DamagePrediction.Tempo(tempo);
        var inset = FrameStroke / 2f;

        _stroke.Color = accent ? FrameAccent : FrameTone;
        _stroke.StrokeWidth = FrameStroke;
        _stroke.StrokeCap = SKStrokeCap.Butt;

        if (tempoStroke.Reading == DamagePrediction.TempoReading.NoEvidence)
        {
            DrawCornerBrackets(canvas, x + inset, y + inset, width - FrameStroke, height - FrameStroke);
            _stroke.StrokeWidth = 1f;
            return;
        }

        if (tempoStroke.Reading == DamagePrediction.TempoReading.Landing)
            _stroke.PathEffect = TempoDash(tempoStroke.Dot, tempoStroke.Gap);

        canvas.DrawRoundRect(
            x + inset, y + inset, width - FrameStroke, height - FrameStroke, TileCornerRadius, TileCornerRadius, _stroke);

        _stroke.PathEffect = null;
        _stroke.StrokeWidth = 1f;
    }

    /// <summary>The four corners of a frame and nothing between them: engaged, with nothing to report
    /// yet. Straight Ls meeting at the true corner; at this stroke width the missing corner radius is
    /// not visible, and arcs would cost a path per corner.</summary>
    private void DrawCornerBrackets(SKCanvas canvas, float x, float y, float width, float height)
    {
        const float leg = 9f;
        var right = x + width;
        var bottom = y + height;

        foreach (var (cornerX, cornerY, dx, dy) in new[]
                 {
                     (x, y, 1f, 1f), (right, y, -1f, 1f),
                     (x, bottom, 1f, -1f), (right, bottom, -1f, -1f),
                 })
        {
            canvas.DrawLine(cornerX, cornerY, cornerX + (leg * dx), cornerY, _stroke);
            canvas.DrawLine(cornerX, cornerY, cornerX, cornerY + (leg * dy), _stroke);
        }
    }

    /// <summary>
    /// The opponent row to pair with the player's device, or -1 for none.
    ///
    /// <para>This is the row <c>MudSharp.Combat.ReachAggregate.GreatestThreat</c> picks for the player's
    /// prediction lanes (<c>CombatLiveView.YourNextBlow</c>/<c>YourBlowAfter</c>) to project from; the
    /// accent this drives is the only on-screen sign of that selection (see
    /// <see cref="FrameAccent"/>).</para>
    ///
    /// <para>Gated here on being in combat and out of the grace window (it needs
    /// <see cref="CombatLiveView"/>); the two-live-opponent threshold and the row selection are
    /// <see cref="MudSharp.Combat.ReachAggregate.GreatestThreatForAccent"/>, pure and tested directly
    /// since this <c>SKCanvasView</c> is not reachable from mudsharp.Tests. Both call sites (the
    /// opponent slot and the player's bottom row) go through here, so the two frames agree.</para>
    /// </summary>
    private int GreatestThreatRow(CombatLiveView live)
    {
        if (!live.InCombat || InGracePeriod)
            return -1;
        return ReachAggregate.GreatestThreatForAccent(live.Roster);
    }

    /// <summary>
    /// Opponents beyond the visible slots: names only, worst first, at the top of the stack, the least
    /// actionable thing on the panel.
    ///
    /// <para>The counts come from the plan, which knows participants the row list never carried: the
    /// roster caps its published row list at ParticipantRoster.MaxRows, equal to the rail's MaxSlots,
    /// so counting rows alone would undercount.</para>
    ///
    /// <para>The names are only those the roster published; past MaxRows the plan carries counts, not
    /// identities, so the list ends in an ellipsis.</para>
    /// </summary>
    private void DrawOverflowRow(SKCanvas canvas, float y, IReadOnlyList<RosterRow> rows, int shown, RosterPlan plan)
    {
        _stroke.Color = Rule;
        _stroke.PathEffect = DashOverflow;
        canvas.DrawRoundRect(Pad, y, Content, OverflowRowHeight, TileCornerRadius, TileCornerRadius, _stroke);
        _stroke.PathEffect = null;

        // Every published row without a slot of its own, plus the participants the roster's cap never
        // published. Rows, not TotalCount: a badge is one row standing for several unseen
        // participants, and Creatures folded into it are participants with no row.
        var hidden = plan.HiddenCount + (rows.Count - shown);
        _text.Color = Hostile;
        canvas.DrawText("+" + hidden.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Pad + OverflowCountLeft, y + OverflowBaseline, SKTextAlign.Left, _nameFont, _text);

        // Built and ordered by OverflowNames, which owns the sort and caches the string.
        _text.Color = InkDim;
        canvas.DrawText(OverflowNames(rows, shown, plan.HasHidden), Pad + OverflowNamesLeft, y + OverflowBaseline,
            SKTextAlign.Left, _smallFont, _text);

        // How many of the hidden are still swinging, which a bare "+N" cannot say. Counts both tails:
        // rows the height pushed out of a slot, and participants the roster's cap never published.
        var hiddenLive = plan.HiddenLiveCount;
        for (var i = shown; i < rows.Count; i++)
        {
            if (rows[i].IsLive)
                hiddenLive++;
        }
        if (hiddenLive > 0)
        {
            _text.Color = InkDim;
            canvas.DrawText(hiddenLive.ToString(System.Globalization.CultureInfo.InvariantCulture) + " alive",
                Pad + Content - OverflowAliveRightInset, y + OverflowBaseline, SKTextAlign.Right, _smallFont, _text);
        }
    }

    /// <summary>The overflow row's names string, ellipsized and cached so <see cref="DrawOverflowRow"/>
    /// does not run a LINQ <c>Skip</c>/<c>OrderByDescending</c>/<c>Select</c> chain, a
    /// <c>string.Join</c> and an <see cref="Ellipsize"/> pass on every paint (see
    /// <c>SidePanelViewModel._historyCache</c>).
    ///
    /// <para>Keyed on the overflow tail's composition, not the roster's identity: the roster is rebuilt
    /// on every refresh (<c>ParticipantRoster.Build</c>), including refreshes where the tail did not
    /// change, so keying on the <c>rows</c> reference would never hit. The drawn string depends on each
    /// hidden row's <see cref="RosterRow.Name"/> and <see cref="RosterRow.DamageTakenFrom"/> (the sort
    /// key) plus <c>hasHidden</c> (the trailing ellipsis), so the key is that tuple set in the
    /// roster's order, which <see cref="ParticipantRoster.Build"/> constructs deterministically.</para></summary>
    private string? _overflowNamesCache;
    private (string Name, double DamageTakenFrom)[] _overflowNamesCacheKey = [];
    private bool _overflowNamesCacheHasHidden;

    private string OverflowNames(IReadOnlyList<RosterRow> rows, int shown, bool hasHidden)
    {
        var tailCount = rows.Count - shown;
        var key = tailCount <= 0 ? [] : new (string, double)[tailCount];
        for (var i = 0; i < tailCount; i++)
        {
            var row = rows[shown + i];
            key[i] = (row.Name, row.DamageTakenFrom);
        }

        if (_overflowNamesCache is { } cached
            && hasHidden == _overflowNamesCacheHasHidden
            && key.AsSpan().SequenceEqual(_overflowNamesCacheKey))
        {
            return cached;
        }

        // Names only, ordered by damage taken from each, worst first: "who is doing the damage" is the
        // question a names-only row can answer. The slots keep join order; a slot that reordered as
        // damage accrued would have to be re-found.
        var named = rows.Skip(shown).OrderByDescending(r => r.DamageTakenFrom).Select(r => r.Name);
        // Trailing ellipsis when the roster itself truncated, so a "+9" beside two names does not
        // read as seven creatures the panel forgot to print.
        var names = string.Join(", ", named) + (hasHidden ? ", ..." : string.Empty);
        var ellipsized = Ellipsize(names, Content - OverflowNamesLeft - OverflowNamesRightInset, _smallFont);

        _overflowNamesCacheKey = key;
        _overflowNamesCacheHasHidden = hasHidden;
        _overflowNamesCache = ellipsized;
        return ellipsized;
    }

    /// <summary>
    /// The player's own tile: the same four lines every opponent carries, in the same order and
    /// sizes. The stamina bar has the same size and treatment as an NPC's in a different colour
    /// (opponents blue, the player's by how much trouble they are in), so the panel reads as a
    /// comparison.
    ///
    /// <para>Out of combat the readouts go grey. The numbers are still true (they ride the FES
    /// heartbeat and the status strip shows them in full colour), but a lit alarm colour here means
    /// what is happening in this fight. They are dimmed, not removed, so the row keeps its shape.</para>
    ///
    /// <para>The one asymmetry is the numbers: line two carries the rung word and the exact figure,
    /// where a creature's carries the word alone. The player is the one creature whose maximum MUD2
    /// states; every opponent's is inferred, and an inference is not shown as a reading.</para>
    /// </summary>
    private void DrawPlayerTile(SKCanvas canvas, float y, CombatLiveView live)
    {
        var wash = live.InCombat ? 1f : SpentWash;

        _fill.Color = new SKColor(0xff, 0xff, 0xff, 0x08);
        canvas.DrawRoundRect(Pad, y, Content, PlayerTileHeight, TileCornerRadius, TileCornerRadius, _fill);

        // The incoming half of the border language every engaged opponent tile carries: dash density
        // is how often blows land on the player, pooled across everything still swinging.
        if (live.InCombat && !InGracePeriod)
            DrawTempoFrame(canvas, Pad, y, Content, PlayerTileHeight, live.IncomingTempo,
                accent: GreatestThreatRow(live) >= 0);

        // The persona's name, as an opponent tile carries the creature's, with the same emphasis rule:
        // bold means the player took a blow on the tick being drawn. Blank until the login handshake
        // names them, not a stand-in word.
        if (live.PlayerName is { Length: > 0 } persona)
        {
            var nameFont = live.PlayerTookDamageThisTick ? _nameBoldFont : _nameFont;
            _text.Color = InkBright;
            canvas.DrawText(
                Ellipsize(persona, SlotNameWidth, nameFont),
                TileTextLeft, y + TileNameBaseline, SKTextAlign.Left, nameFont, _text);
        }

        DrawCurrentWeapon(canvas, y + TileNameBaseline, live);
        DrawPlayerCondition(canvas, y + TileHealthBaseline, live);
        DrawAltWeapon(canvas, y + TileHealthBaseline, live);

        // The player's ladder: the same rungs and prediction lanes, pointed the other way. These are
        // the tightest bands on the panel: the denominator is a maximum the game printed, where every
        // opponent band divides by an inferred pool.
        var live5 = live.InCombat && !InGracePeriod;
        DrawPlayerBar(
            canvas, y + TileBarTop, live.StaminaCurrent, live.StaminaMax,
            live5 ? live.YourNextBlow : null, live5 ? live.YourBlowAfter : null, wash,
            live5 ? live.StaminaLostLastTick : 0,
            live5 ? live.StaminaLossUtc : null);

        DrawMagLine(canvas, y + PlayerMagTop, live, wash);

        // The player's tile, MIRRORED against an opponent's: what the player is taking on top (the
        // creatures' blows, red), what they are dealing underneath (their own, white).
        DrawStatRow(canvas, y + PlayerUpperBaseline, live.YourTaken, inbound: true, byPlayer: false);
        DrawStatRow(canvas, y + PlayerLowerBaseline, live.YourDealt, inbound: false, byPlayer: true);
        // Only the spark, mirroring the opponent badge above.
        if (_showStats)
            DrawSpark(canvas, y + PlayerSparkCentre, live.YourExchange, subjectIsPlayer: true);
    }

    /// <summary>
    /// What is in the player's hands, opposite the persona name as a creature's weapon sits opposite
    /// its name. Bold: it is the current one; the alternative on the line below is plain.
    ///
    /// <para>Empty hands alarm only as a problem, through two gates. Stamina below maximum: every
    /// fight begins with the weapon unknown (the aggregator clears it per encounter and it stays clear
    /// until a line names one), so an unconditional alarm would fire at the opening of every fight.
    /// And in a fight: <see cref="CombatLiveView.IsUnarmed"/> is held false outside combat.</para>
    ///
    /// <para>It blinks on the client's shared cycle (see <see cref="Blink"/>), in antiphase to the Death
    /// cell so two simultaneous alarms stay two alarms. Drawn on the canvas, not by a Composition
    /// sibling, which can reach seven characters of text only by duplicating their geometry; the
    /// repaint comes from the 1 Hz flush.</para>
    /// </summary>
    private void DrawCurrentWeapon(SKCanvas canvas, float baseline, CombatLiveView live)
    {
        if (live.IsUnarmed)
        {
            const string unarmed = "UNARMED";
            var hurt = live.StaminaCurrent is int sta && live.StaminaMax is int max && sta < max;
            var width = _nameBoldFont.MeasureText(unarmed);
            // Yellow on the quiet half of the cycle, white on the loud one; the underline stays put
            // through both.
            _text.Color = hurt ? (live.BlinkOffPhase ? InkBright : Caution) : InkDim;
            canvas.DrawText(unarmed, TileTextRight, baseline, SKTextAlign.Right, _nameBoldFont, _text);
            if (hurt)
            {
                _fill.Color = Caution;
                canvas.DrawRect(TileTextRight - width, baseline + 2f, width, 1f, _fill);
            }
            return;
        }

        // Carries its novelty mark, as an opponent's name does. CombatNovelty.WeaponRollup is a rollup
        // over everything currently engaged, so it belongs on the weapon, not on one tile.
        DrawMarkedText(
            canvas, Ellipsize(live.WeaponText, SlotWeaponWidth, _nameBoldFont),
            TileTextRight, baseline, SKTextAlign.Right, _nameBoldFont, Ink, live.WeaponNovelty);
    }

    /// <summary>
    /// The player's condition in the slot a creature uses for its wound phrase: the rung word and,
    /// since the game states this creature's maximum, the figure.
    ///
    /// <para>Two columns, word then figure. The word is ellipsized inside its own column and the figure
    /// has its own origin, so a long adjective cannot reach it and the figure does not move as the
    /// word changes length. The figure is the current stamina alone, a point below the rung size (the
    /// maximum is on the status strip), so the word gets the room.</para>
    ///
    /// <para>The colour is MUD2's own (<see cref="CombatLiveView.StaminaAnsiColor"/>), not a second
    /// opinion computed here: the player reads the game's coloured stamina in the status strip, and
    /// two colours for one number is worse. It falls back to the client's ratio colour when no code
    /// has arrived.</para>
    /// </summary>
    private void DrawPlayerCondition(SKCanvas canvas, float baseline, CombatLiveView live)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        if (live.StaminaCurrent is not int cur || live.StaminaMax is not int max || max <= 0)
        {
            // No reading at all: the word STA rather than a blank or a zero; the slot is reserved and
            // says which instrument is silent (rule 5).
            _text.Color = InkDim;
            canvas.DrawText("STA", TileTextLeft, baseline, SKTextAlign.Left, _rungFont, _text);
            return;
        }

        var tone = StaminaTone(live, cur, max);

        // The word's column: as wide as the longest label, if the line has that much room before the
        // alt-weapon group (or the tile's edge) once the figure has its own; otherwise what there is.
        var wordWidth = Math.Min(LongestConditionLabelWidth,
            AltGroupLeft(live) - ConditionGap - TileTextLeft - ConditionFigureWidth - ConditionGap);

        // The word, a size down: it is the adjective, and gives when the two cannot both fit.
        if (NpcHealthRungs.LivingLabel(NpcHealthRungs.RungFor(cur, max)) is { } label)
        {
            _text.Color = Dim(tone, 0.82f);
            canvas.DrawText(
                Ellipsize(label, wordWidth, _statSmallFont),
                TileTextLeft, baseline, SKTextAlign.Left, _statSmallFont, _text);
        }

        _text.Color = tone;
        canvas.DrawText(
            cur.ToString(culture),
            TileTextLeft + wordWidth + ConditionGap, baseline, SKTextAlign.Left, _conditionFigureFont, _text);
    }

    /// <summary>The player's stamina figure on the condition line: one point below
    /// <see cref="_rungFont"/>, so the word beside it reads as the line and the number as its
    /// figure.</summary>
    private readonly SKFont _conditionFigureFont = new(
        SKTypeface.FromFamilyName("Cascadia Mono") ?? SKTypeface.Default, 11f);

    /// <summary>The gap between the condition line's word and figure, and between the figure and the
    /// alt-weapon group.</summary>
    private const float ConditionGap = 4f;

    private float? _longestConditionLabelWidth;

    /// <summary>The widest living-family rung label at the word's size - the most the word's column
    /// ever needs. Measured once, from the labels themselves.</summary>
    private float LongestConditionLabelWidth => _longestConditionLabelWidth ??=
        Enumerable.Range(1, NpcHealthRungs.Rungs)
            .Select(rung => NpcHealthRungs.LivingLabel(rung))
            .OfType<string>()
            .Max(label => _statSmallFont.MeasureText(label));

    /// <summary>Where the alt-weapon group starts on the condition line, as <see cref="DrawAltWeapon"/>
    /// draws it - or the tile's right edge when there is no alternate weapon to offer.</summary>
    private float AltGroupLeft(CombatLiveView live)
    {
        if (live.AltWeapon is not { Length: > 0 } alt)
            return TileTextRight;
        var name = Ellipsize(CombatComposition.DisplayName(alt), AltWeaponWidth, _rungFont);
        var left = TileTextRight - _rungFont.MeasureText(AltHotkey) - _rungFont.MeasureText(name);
        if (_swapFont is not null)
            left -= AltMarkGap + _swapFont.MeasureText(SwapGlyph);
        return left;
    }

    /// <summary>Reserved for the stamina figure: three digits of Cascadia Mono at
    /// <see cref="_conditionFigureFont"/>'s size. Player stamina tops out at 120.</summary>
    private const float ConditionFigureWidth = 22f;

    /// <summary>
    /// Room for the alternate weapon's name, narrower than <see cref="SlotWeaponWidth"/> on line 1.
    ///
    /// <para>Line 2 is shared with the player's condition readout, whose word column gives way to the
    /// group's actual width (<see cref="AltGroupLeft"/>). The alternate name can ellipsize: it is a
    /// hint about a key, not a measurement.</para>
    /// </summary>
    private const float AltWeaponWidth = 120f;

    /// <summary>The Ctrl+W hint after the alternate weapon's name.</summary>
    private const string AltHotkey = " ^W";

    /// <summary>The gap between the swap mark and the alternate weapon's name.</summary>
    private const float AltMarkGap = 3f;

    /// <summary>MUD2's own colour for the stamina figure, or the client's ratio colour when the game
    /// has not said. The mapping matches GameViewModel.AnsiToColor, which colours the same number in
    /// the status strip.</summary>
    private static SKColor StaminaTone(CombatLiveView live, int current, int max)
        => live.StaminaAnsiColor switch
        {
            1 => TerminalTheme.Palette[1],
            2 => TerminalTheme.Palette[2],
            3 => TerminalTheme.Palette[3],
            9 => TerminalTheme.Palette[9],
            10 => TerminalTheme.Palette[10],
            11 => TerminalTheme.Palette[11],
            _ => RatioColor(current, max),
        };

    /// <summary>
    /// The alternative weapon and the key that reaches it: <c>[swap] a rune axe ^W</c>, together or
    /// not at all. The name without the key gives the player nothing to do; the key without the name
    /// is unclear.
    /// </summary>
    private void DrawAltWeapon(SKCanvas canvas, float baseline, CombatLiveView live)
    {
        // Length-checked: an empty string would advertise Ctrl+W with nothing behind it.
        if (live.AltWeapon is not { Length: > 0 } alt)
            return;

        var name = Ellipsize(CombatComposition.DisplayName(alt), AltWeaponWidth, _rungFont);
        var hotkeyWidth = _rungFont.MeasureText(AltHotkey);

        _text.Color = InkDim;
        canvas.DrawText(AltHotkey, TileTextRight, baseline, SKTextAlign.Right, _rungFont, _text);

        var nameRight = TileTextRight - hotkeyWidth;
        _text.Color = Ink;
        canvas.DrawText(name, nameRight, baseline, SKTextAlign.Right, _rungFont, _text);

        if (_swapFont is null)
            return;

        var glyphRight = nameRight - _rungFont.MeasureText(name) - AltMarkGap;
        _text.Color = InkDim;
        canvas.DrawText(SwapGlyph, glyphRight, baseline, SKTextAlign.Right, _swapFont, _text);
    }

    /// <summary>
    /// The player's stamina ladder: the same bar, notches and lanes as an opponent's, with a real
    /// denominator, so the hard and soft edges coincide and there is no fade.
    ///
    /// <para>The just-lost slice rides here, past the fill's edge: the stamina this tick took, drawn
    /// where it used to be. It fades to nothing across one tick
    /// (<see cref="Mucka.Combat.TickStaminaLoss.FadeFactor"/>, a pure function of the loss timestamp
    /// and now, sampled at paint time; no timer, Invariant #1).</para>
    /// </summary>
    private void DrawPlayerBar(
        SKCanvas canvas, float top, int? current, int? max,
        MudSharp.Combat.DamageBand? nextBlow, MudSharp.Combat.DamageBand? blowAfter, float wash,
        double lostLastTick, DateTime? lostAtUtc)
    {
        _fill.Color = SealTrack;
        canvas.DrawRect(Pad, top, Content, TileBarFillHeight, _fill);

        if (current is int cur && max is int maximum && maximum > 0)
        {
            var unit = Content / maximum;
            var filled = Math.Clamp(cur * unit, 0f, Content);
            _fill.Color = Dim(RatioColor(cur, maximum), wash);
            canvas.DrawRect(Pad, top, filled, TileBarFillHeight, _fill);

            // Past the edge, in the track: what the last tick took, still in the place it occupied.
            if (lostLastTick > 0 && lostAtUtc is DateTime lostAt)
            {
                var strength = Mucka.Combat.TickStaminaLoss.FadeFactor(lostAt, DateTime.UtcNow);
                if (strength > 0f)
                {
                    var width = Math.Min((float)lostLastTick * unit, Content - filled);
                    if (width > 0f)
                    {
                        _fill.Color = Tint(SealTrack, Hostile, strength / Mucka.Combat.TickStaminaLoss.PeakTintStrength);
                        canvas.DrawRect(Pad + filled, top, width, TileBarFillHeight, _fill);
                    }
                }
            }
        }

        DrawRungNotches(canvas, Pad, top, Content);
        DrawPredictionLane(canvas, StaminaSeal.BandArc(blowAfter), Pad, top, Content, PredictAfter);
        DrawPredictionLane(canvas, StaminaSeal.BandArc(nextBlow), Pad, top, Content, PredictNext);
    }

    /// <summary>Magic, as a thin strip notched at the quarters, answering "roughly how much is left". A
    /// persona with no magic gets the empty track, a measurement (max is zero and the game said so)
    /// rather than an unknown. The magic figure is not drawn on the panel.</summary>
    private void DrawMagLine(SKCanvas canvas, float top, CombatLiveView live, float wash)
    {
        _fill.Color = SealTrack;
        canvas.DrawRect(Pad, top, Content, PlayerMagHeight, _fill);

        if (live.MagicMax is int magMax && magMax > 0 && live.MagicCurrent is int magCur)
        {
            _fill.Color = Dim(magCur < 20 ? Hostile : Magic, wash);
            canvas.DrawRect(Pad, top, Content * Math.Clamp(magCur / (float)magMax, 0f, 1f),
                PlayerMagHeight, _fill);
        }

        _fill.Color = PanelGround;
        for (var quarter = 1; quarter < 4; quarter++)
            canvas.DrawRect(Pad + (Content * quarter / 4f), top - 1f, 1f, PlayerMagHeight + 2f, _fill);
    }

    /// <summary>
    /// The encounter table's five columns, as whole words: the headings appear only on hover, when
    /// the reader wants the word, not an abbreviation. "Participants" is the widest; a lengthened
    /// heading must still fit its column.
    /// </summary>
    private static readonly string[] EncounterHeadings =
        ["Participants", "Opponents", "Duration", "Victory", "Death"];

    /// <summary>
    /// What each column means, shown when the pointer is on that column.
    ///
    /// <para>There is no (i) glyph: a full word plus a marker does not fit the column, and the client
    /// has an idiom for "there is more here if you ask", the half link (see
    /// <see cref="HalfLinkInk"/>). The hovered heading takes the dotted blue underline and its
    /// description appears above the row.</para>
    /// </summary>
    private static readonly string[] EncounterTips =
    [
        "Live participants in the fight, not including you.",
        "Opponents faced in this encounter so far, dead ones included.",
        "How many ticks this encounter has lasted.",
        "Projected ticks until you would win.",
        "Projected ticks until you may die.",
    ];

    /// <summary>
    /// The half link, this client's idiom for "there is more here if you ask".
    ///
    /// <para>A mark in this blue under a dotted underline means hovering reveals more, and clicking
    /// may open more. It is a broken hyperlink: the thing does not navigate, and a solid
    /// underline would promise that it does.</para>
    ///
    /// <para>A client-wide style, not a combat-rail one; other affordances of the kind take this colour
    /// and dash.</para>
    ///
    /// <para>The anchor is false: the whole table is the hover target, not the mark, which exists so
    /// the target announces itself. It is drawn in the heading row's own space at the heading row's
    /// size, so revealing the headings changes ink, not geometry.</para>
    /// </summary>
    private static readonly SKColor HalfLinkInk = TerminalTheme.Palette[12];

    /// <summary>
    /// The encounter table: five fixed columns above the tick gauge.
    ///
    /// <para>Quiet by default: at rest it is five numbers. Pointing at it paints the headings and the
    /// separators reserved all along, so the row's height does not change.</para>
    ///
    /// <para>Die is the only coloured cell, carrying the verdict for the pair: green when the fight is
    /// won with ticks to spare, orange when it is level, red when the creature outlasts the
    /// player.</para>
    ///
    /// <para>Vic and Die are blank for the opening of every fight: CombatOutlook does not project
    /// before <c>CombatOutlook.MinimumElapsedSeconds</c> and <c>CombatOutlook.MinimumOwnHits</c>, since a projection off one lucky blow is worse than none in a
    /// game where death is deletion. They draw as unknown, not zero.</para>
    /// </summary>
    private void DrawEncounterTable(SKCanvas canvas, float y, CombatLiveView live)
    {
        // Only when there is an encounter to describe: a live one, or one whose duration is still on
        // screen through the post-combat window. HasEncounter is not that test: it is also true
        // whenever the dead strip has session history to show (see SidePanelViewModel's idle branch).
        // Par and Op self-suppress at one or fewer, so an idle panel would draw three stray dashes.
        //
        // The dashes stay inside a fight: "no answer yet" is what Vic and Die say for the first ticks.
        if (!live.InCombat && live.EncounterTicks is null)
            return;

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var column = Content / EncounterHeadings.Length;
        var headingBaseline = y + EncounterHeadingHeight - 3f;
        var valueBaseline = y + EncounterRowHeight - 3f;

        var hovered = EncounterHoverColumn;
        if (hovered >= 0)
        {
            _fill.Color = Rule;
            for (var i = 1; i < EncounterHeadings.Length; i++)
                canvas.DrawRect(Pad + (column * i), y + 1f, 1f, EncounterRowHeight - 2f, _fill);

            for (var i = 0; i < EncounterHeadings.Length; i++)
            {
                var centre = Pad + (column * i) + (column / 2f);
                var label = Ellipsize(EncounterHeadings[i], column - 4f, _statSmallFont);
                _text.Color = i == hovered ? InkBright : InkDim;
                canvas.DrawText(label, centre, headingBaseline, SKTextAlign.Center, _statSmallFont, _text);

                // The hovered heading takes the half link's dotted underline, in place of an (i) that
                // would not fit beside a whole word.
                if (i != hovered)
                    continue;
                var half = _statSmallFont.MeasureText(label) / 2f;
                _stroke.Color = HalfLinkInk;
                _stroke.PathEffect = DashHalfLink;
                canvas.DrawLine(
                    centre - half, headingBaseline + 2f, centre + half, headingBaseline + 2f, _stroke);
                _stroke.PathEffect = null;
            }
        }
        else
        {
            DrawHalfLinkAnchor(canvas, headingBaseline);
        }

        // Par and Op are counts; Dur, Vic and Die are ticks and say so on the value, not the heading.
        //
        // Par and Op go blank while the encounter has produced at most one creature: "1" and "1" says
        // nothing anyone needs. Blank rather than a dash: known and uninteresting is not unknown
        // (rule 5 has no opinion).
        var countsWorthStating = live.LiveOpponents > 1 || live.OpponentsFaced > 1;

        // Stack-allocated rather than `new[] { ... }`: this runs on every paint of a docked panel.
        Span<string> values =
        [
            countsWorthStating ? live.LiveOpponents.ToString(culture) : string.Empty,
            countsWorthStating ? live.OpponentsFaced.ToString(culture) : string.Empty,
            RailReadout.Ticks(live.EncounterTicks, culture),
            RailReadout.Ticks(live.TicksToVictory, culture),
            RailReadout.Ticks(live.TicksToDeath, culture),
        ];

        for (var i = 0; i < values.Length; i++)
        {
            // A count that is not stated draws nothing; a projection that cannot be made yet draws a
            // dimmed dash. One is a column with nothing to say, the other the panel declining to
            // guess: Vic and Die decline for the opening ticks of every fight (CombatOutlook refuses
            // to project off one lucky blow).
            if (values[i].Length == 0)
            {
                if (i < 2)
                    continue;

                _text.Color = Dim(InkDim, GhostDim);
                canvas.DrawText(
                    "-", Pad + (column * i) + (column / 2f), valueBaseline,
                    SKTextAlign.Center, _rungFont, _text);
                continue;
            }

            var centre = Pad + (column * i) + (column / 2f);

            // The Death column is the only coloured cell; Dire survival draws it as a reversed
            // block while BlinkOn.
            if (i == 4 && live.Survival == MudSharp.Combat.SurvivalReading.Dire && live.BlinkOn)
            {
                var half = (_rungFont.MeasureText(values[i]) / 2f) + 4f;
                _fill.Color = Hostile;
                canvas.DrawRoundRect(
                    centre - half, valueBaseline - 11f, half * 2f, 15f, 2f, 2f, _fill);
                _text.Color = PanelGround;
            }
            else
            {
                _text.Color = i == 4 ? SurvivalTone(live.Survival) : Ink;
            }

            canvas.DrawText(
                values[i], centre, valueBaseline, SKTextAlign.Center, _rungFont, _text);
        }

        // Last, so it sits over its neighbour rather than under it.
        if (hovered >= 0 && hovered < EncounterTips.Length)
            DrawEncounterTip(canvas, y + EncounterRowHeight, EncounterTips[hovered], live);
    }

    /// <summary>
    /// One direction of a finished fight, right-aligned on a dead-strip line:
    /// <c>[mark] 155-209 @ 9.1t</c> - what was dealt in total, and the rate it went out at. The
    /// creature's line leads with its blows (<see cref="RailReadout.BlowShape"/>),
    /// <c>[mark] 4-15 avg 8.7  23 @ 1.4t</c>, over every engagement a coalesced row stands for.
    ///
    /// <para>The same direction marks and monospace figures as the live tile, a size down. A fight
    /// with nothing measured draws nothing rather than a zero (rule 5): an all-miss fight dealt
    /// nothing, but a narrative-mode one never said.</para>
    /// </summary>
    /// <param name="inbound">Upper line takes the inward mark, lower the outward - the corpse is the
    /// subject of its own row, exactly as it was of its tile.</param>
    /// <param name="byPlayer">Whose blows these were: the colour, and whether the total is a bracket.</param>
    private void DrawDeadExchange(
        SKCanvas canvas, float baseline, ExchangeLine line, bool inbound, bool byPlayer)
    {
        if (!line.HasSamples)
            return;

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var total = byPlayer && line.Total.High > line.Total.Low
            ? line.Total.Low.ToString("0.#", culture) + "-" + line.Total.High.ToString("0.#", culture)
            : line.Total.High.ToString("0.#", culture);
        var text = line.PerTick > 0
            ? total + " @ " + line.PerTick.ToString("0.#", culture) + "t"
            : total;

        var right = Pad + Content;
        var tone = byPlayer ? InkDim : HostileDim;
        _text.Color = tone;
        canvas.DrawText(text, right, baseline, SKTextAlign.Right, _statSmallFont, _text);
        var left = right - _statSmallFont.MeasureText(text);

        // The creature's blow shape ahead of the total, dimmer so the total still leads - when it
        // fits right of the outcome column; a narrow rail drops it rather than crowd the word.
        if (!byPlayer)
        {
            var shape = RailReadout.BlowShape(line, culture);
            if (shape.Length > 0)
            {
                var shapeText = shape + "  ";
                var shapeLeft = left - _statSmallFont.MeasureText(shapeText);
                if (shapeLeft - DeadExchangeMarkRoom >= Pad + DeadNameWidth)
                {
                    _text.Color = InkDim;
                    canvas.DrawText(shapeText, left, baseline, SKTextAlign.Right, _statSmallFont, _text);
                    left = shapeLeft;
                }
            }
        }

        DrawDirectionMark(canvas, left - DeadExchangeMarkRoom, baseline - 7f, !inbound, tone);
    }

    /// <summary>The room left of an exchange line's text for its direction mark and the gap.</summary>
    private const float DeadExchangeMarkRoom = 10f;

    /// <summary>
    /// The hovered column's description, in a chip immediately below the table, over the tick gauge.
    ///
    /// <para>Drawn on the canvas, not as a platform tooltip, since the rail is InputTransparent and
    /// takes no gestures.</para>
    ///
    /// <para>Below, not above: above the table is the player's own tile, and a chip there covered the
    /// dealt stat row and the tail of the spark whenever the pointer crossed the table. Below is the
    /// tick gauge, a timer.</para>
    ///
    /// <para>Not drawn when the flee pill is up: the pill shares that row and is the one alarm that
    /// means "leave now".</para>
    /// </summary>
    private void DrawEncounterTip(SKCanvas canvas, float below, string text, CombatLiveView live)
    {
        if (live.FleePill != FleePillStatus.Hidden && !InGracePeriod)
            return;

        // Bounded and centred inside the room left of the metronome toggle, not the whole content
        // width: the full width put the chip's right edge over the toggle, so a long description
        // covered a control. The small offset below the table keeps the chip clear of the tick track.
        DrawTipChip(canvas, text, below + 1f, Pad, Content - MetronomeReserve - 4f);
    }

    /// <summary>
    /// One hover readout, as a chip: dark ground, hairline border, one line of small text, centred
    /// inside <paramref name="usableWidth"/> from <paramref name="usableLeft"/> and clamped to it.
    ///
    /// <para>Every one-line hover readout on this canvas draws through here (the encounter table's
    /// column descriptions and the creature-value sentence); the several-line ending card shares its
    /// ground (<see cref="DrawTipGround"/>). Drawn on the canvas, not as a platform tooltip, since
    /// the rail is InputTransparent and takes no gestures (Invariant #0).</para>
    /// </summary>
    private void DrawTipChip(SKCanvas canvas, string text, float top, float usableLeft, float usableWidth)
    {
        const float padX = 6f;
        const float height = 16f;

        var width = Math.Min(_statSmallFont.MeasureText(text) + (padX * 2f), usableWidth);
        var left = Math.Clamp(
            usableLeft + ((usableWidth - width) / 2f), usableLeft, usableLeft + usableWidth - width);

        DrawTipGround(canvas, left, top, width, height);

        _text.Color = Ink;
        canvas.DrawText(
            Ellipsize(text, width - (padX * 2f), _statSmallFont),
            left + (width / 2f), top + height - 5f, SKTextAlign.Center, _statSmallFont, _text);
    }

    /// <summary>A hover readout of several lines - the dead strip's ending card. The chip's ground and
    /// border (<see cref="DrawTipGround"/>), lines left-aligned so the card's columns stay in register,
    /// sized to the widest line and centred in <paramref name="usableWidth"/> like the chip.</summary>
    private void DrawTipCard(
        SKCanvas canvas, IReadOnlyList<string> lines, float top, float usableLeft, float usableWidth)
    {
        const float padX = 6f;

        var widest = 0f;
        foreach (var line in lines)
            widest = Math.Max(widest, _statSmallFont.MeasureText(line));
        var width = Math.Min(widest + (padX * 2f), usableWidth);
        var height = (EndingCardPadY * 2f) + (lines.Count * EndingCardLineHeight);
        var left = Math.Clamp(
            usableLeft + ((usableWidth - width) / 2f), usableLeft, usableLeft + usableWidth - width);

        DrawTipGround(canvas, left, top, width, height);

        _text.Color = Ink;
        var baseline = top + EndingCardPadY + EndingCardLineHeight - 3f;
        foreach (var line in lines)
        {
            canvas.DrawText(
                Ellipsize(line, width - (padX * 2f), _statSmallFont),
                left + padX, baseline, SKTextAlign.Left, _statSmallFont, _text);
            baseline += EndingCardLineHeight;
        }
    }

    /// <summary>Every hover readout's dark ground and hairline border.</summary>
    private void DrawTipGround(SKCanvas canvas, float left, float top, float width, float height)
    {
        _fill.Color = new SKColor(0x1c, 0x24, 0x27, 0xF2);
        canvas.DrawRoundRect(left, top, width, height, 3f, 3f, _fill);
        _stroke.Color = Rule;
        canvas.DrawRoundRect(left + 0.5f, top + 0.5f, width - 1f, height - 1f, 3f, 3f, _stroke);
    }

    /// <summary>
    /// The half-link anchor: a small drawn magnifier over a dotted blue underline, at the right end of
    /// the heading row (see <see cref="HalfLinkInk"/>).
    ///
    /// <para>Drawn only while the table is not hovered: once the headings are up they say what the
    /// anchor advertised. It occupies the heading row's own space either way.</para>
    ///
    /// <para>Drawn rather than typed, like the direction marks: U+1F50D would need a font that has it
    /// and a non-ASCII literal in source.</para>
    /// </summary>
    private void DrawHalfLinkAnchor(SKCanvas canvas, float baseline)
    {
        const float radius = 3.1f;
        const float underlineWidth = 11f;

        var right = Pad + Content - 2f;
        var cx = right - underlineWidth + radius + 1f;
        var cy = baseline - 4f;

        _stroke.Color = HalfLinkInk;
        _stroke.StrokeWidth = 1.1f;
        canvas.DrawCircle(cx, cy, radius, _stroke);
        canvas.DrawLine(
            cx + (radius * 0.75f), cy + (radius * 0.75f),
            cx + radius + 2f, cy + radius + 2f, _stroke);
        _stroke.StrokeWidth = 1f;

        _stroke.Color = HalfLinkInk;
        _stroke.PathEffect = DashHalfLink;
        canvas.DrawLine(right - underlineWidth, baseline + 1.5f, right, baseline + 1.5f, _stroke);
        _stroke.PathEffect = null;
    }

    /// <summary>
    /// The Death column's tone. The reading is resolved once, in <see cref="MudSharp.Combat.Survival"/>,
    /// off <c>CombatComposition.ComputeOutlook</c>.
    ///
    /// <para>Dire has no tone of its own: it is drawn inverted and blinking. Its entry here is its
    /// appearance on the dark half of the cycle, the red Losing wears, so the alarm reads as Losing
    /// escalating.</para>
    /// </summary>
    private static SKColor SurvivalTone(MudSharp.Combat.SurvivalReading reading) => reading switch
    {
        MudSharp.Combat.SurvivalReading.Commanding => TerminalTheme.Palette[10],
        MudSharp.Combat.SurvivalReading.Winning => TerminalTheme.Palette[2],
        MudSharp.Combat.SurvivalReading.Even => NoveltyUnfought,
        MudSharp.Combat.SurvivalReading.Losing => Hostile,
        MudSharp.Combat.SurvivalReading.Dire => Hostile,
        _ => Ink,
    };

    /// <summary>Which encounter-table column the pointer is over, or -1 for none; the only thing on
    /// this canvas that responds to hover. Set by GamePage's pointer-only hit test (hovering takes no
    /// focus; see Invariant #0).
    ///
    /// <para>A column index, not a bool: any column paints all five headings, and the one under the
    /// pointer also takes the half-link underline and shows its description.</para></summary>
    public int EncounterHoverColumn
    {
        get => (int)GetValue(EncounterHoverColumnProperty);
        set => SetValue(EncounterHoverColumnProperty, value);
    }

    public static readonly BindableProperty EncounterHoverColumnProperty = BindableProperty.Create(
        nameof(EncounterHoverColumn), typeof(int), typeof(CombatRailView), -1,
        propertyChanged: (bindable, _, _) => ((CombatRailView)bindable).InvalidateSurface());

    /// <summary>
    /// Whether a pointer at <paramref name="xDp"/>,<paramref name="yDp"/> is inside the encounter
    /// table, for a panel measured <paramref name="panelWidthDp"/> by <paramref name="panelHeightDp"/>.
    ///
    /// <para>Here rather than in GamePage, like <see cref="TickTrackDp"/> and
    /// <see cref="FleePillDp"/>: this canvas lays itself out in a fixed design space and scales it, so
    /// anything asked about in real dp needs the same factor. The bottom-up chain below is
    /// OnPaintSurface's own, in the same order.</para>
    ///
    /// <para>Pointer only: Invariant #0 keeps the keyboard on the command box, and hovering takes no
    /// focus, so a hover-driven readout does not touch it. A click handler here would have to answer
    /// that invariant.</para>
    /// </summary>
    public static int EncounterColumnAt(
        double xDp, double yDp, double panelWidthDp, double panelHeightDp, bool showStats)
    {
        if (panelWidthDp <= 0 || panelHeightDp <= 0)
            return -1;

        var design = RailWidthFor(showStats);
        var content = design - (Pad * 2f);
        var k = panelWidthDp / design;
        var x = xDp / k;
        var y = yDp / k;
        var height = panelHeightDp / k;

        var tableTop = height - EncounterBottomOffset - EncounterRowHeight;

        if (x < Pad || x > Pad + content || y < tableTop || y > tableTop + EncounterRowHeight)
            return -1;

        var column = (int)((x - Pad) / (content / EncounterHeadings.Length));
        return Math.Clamp(column, 0, EncounterHeadings.Length - 1);
    }

    /// <summary>Which opponent row's value figure the pointer is over, or -1 for none. Set by
    /// GamePage's pointer-only hit test, like <see cref="EncounterHoverColumn"/>; hovering takes no
    /// focus (Invariant #0).</summary>
    public int NpcValueHoverRow
    {
        get => (int)GetValue(NpcValueHoverRowProperty);
        set => SetValue(NpcValueHoverRowProperty, value);
    }

    public static readonly BindableProperty NpcValueHoverRowProperty = BindableProperty.Create(
        nameof(NpcValueHoverRow), typeof(int), typeof(CombatRailView), -1,
        propertyChanged: (bindable, _, _) => ((CombatRailView)bindable).InvalidateSurface());

    /// <summary>The dead-strip ending under the pointer, as an index into the history the last paint
    /// drew, or -1. Set by GamePage's pointer hit test from <see cref="DeadStripRowAt"/>; repaints
    /// only when it changes, not on every pointer move.</summary>
    public int DeadStripHoverRow
    {
        get => (int)GetValue(DeadStripHoverRowProperty);
        set => SetValue(DeadStripHoverRowProperty, value);
    }

    public static readonly BindableProperty DeadStripHoverRowProperty = BindableProperty.Create(
        nameof(DeadStripHoverRow), typeof(int), typeof(CombatRailView), -1,
        propertyChanged: (bindable, _, _) => ((CombatRailView)bindable).InvalidateSurface());

    /// <summary>
    /// Which dead-strip ending a pointer at <paramref name="xDp"/>,<paramref name="yDp"/> is over, or
    /// -1. Answered against the rows the last paint drew (<see cref="_deadRowBands"/>), not a second
    /// copy of the strip's layout.
    /// </summary>
    public int DeadStripRowAt(double xDp, double yDp, double panelWidthDp)
    {
        if (panelWidthDp <= 0 || _deadRowBands.Count == 0)
            return -1;

        var perDp = RailWidth / panelWidthDp;
        var x = xDp * perDp;
        var y = yDp * perDp;
        if (x < Pad || x > Pad + Content)
            return -1;

        foreach (var band in _deadRowBands)
        {
            if (y >= band.Top && y <= band.Bottom)
            {
                // The index means something only in the list it was read from. A new list since the
                // last hit test means the index can be unchanged while the row is not, which the
                // bindable would not repaint for.
                if (!ReferenceEquals(_deadHoverHistory, _deadBandsHistory))
                {
                    _deadHoverHistory = _deadBandsHistory;
                    InvalidateSurface();
                }
                return band.Index;
            }
        }
        return -1;
    }

    /// <summary>The history <see cref="DeadStripHoverRow"/> was resolved against by the last hit test.
    /// The card is drawn only while the published history is still this one.</summary>
    private IReadOnlyList<CombatEnding>? _deadHoverHistory;

    // The last card's text and the ending it was built for, so a held hover does not rebuild the
    // strings on every paint.
    private CombatEnding _cardEnding;
    private IReadOnlyList<string> _cardLines = [];

    /// <summary>
    /// The hovered dead-strip row's card (<see cref="RailReadout.EndingCard"/>): drawn last, over the
    /// strip and the live stack, just below the row, or above it when the rail has no room below.
    ///
    /// <para>Only against the history the hovered index was resolved against
    /// (<see cref="_deadHoverHistory"/>). A new ending, or a fold that takes a flight into its kill,
    /// publishes a new list, and until the pointer moves the index may name a different row, so the
    /// card waits for the next hit test.</para>
    /// </summary>
    private void DrawEndingCard(SKCanvas canvas, float height, CombatLiveView live)
    {
        var index = DeadStripHoverRow;
        var history = live.DeadStripHistory;
        if (index < 0 || index >= history.Count || !ReferenceEquals(history, _deadHoverHistory))
            return;

        DeadRowBand? hovered = null;
        foreach (var band in _deadRowBands)
        {
            if (band.Index == index)
                hovered = band;
        }
        if (hovered is not DeadRowBand row)
            return;

        if (_cardLines.Count == 0 || _cardEnding != history[index])
        {
            _cardEnding = history[index];
            _cardLines = RailReadout.EndingCard(_cardEnding, System.Globalization.CultureInfo.InvariantCulture);
        }
        var lines = _cardLines;
        var cardHeight = EndingCardPadY * 2f + (lines.Count * EndingCardLineHeight);
        var top = row.Bottom + 2f;
        if (top + cardHeight > height)
            top = Math.Max(0f, row.Top - 2f - cardHeight);
        DrawTipCard(canvas, lines, top, Pad, Content);
    }

    private const float EndingCardLineHeight = 13f;
    private const float EndingCardPadY = 4f;

    /// <summary>
    /// Which opponent row's value figure a pointer at <paramref name="xDp"/>,<paramref name="yDp"/>
    /// sits on, or -1 for none.
    ///
    /// <para>An instance method where <see cref="EncounterColumnAt"/> is static: it needs the live
    /// count to know how many slots are on screen, and the canvas holds it. The slot rectangle comes
    /// from <see cref="RailSlotGeometry"/>, so the row returned is the row drawn; only the
    /// sub-rectangle within a tile is added here, from the constants <see cref="DrawWoundPhrase"/>
    /// draws with.</para>
    ///
    /// <para>It answers for a row whether or not that row has a value to show (the renderer draws the
    /// chip only when there is one), so the target does not move as probes land mid-fight.</para>
    /// </summary>
    public int NpcValueRowAt(double xDp, double yDp, double panelWidthDp, double panelHeightDp)
    {
        if (panelWidthDp <= 0 || panelHeightDp <= 0)
            return -1;

        var live = _live;
        if (!live.HasEncounter)
            return -1;

        var k = panelWidthDp / RailWidth;
        var left = (Pad + TileInset + NpcValueLeft) * k;
        if (xDp < left || xDp > left + (NpcValueWidth * k))
            return -1;

        for (var i = 0; i < live.Roster.Rows.Count; i++)
        {
            if (RailSlotGeometry.RowRectDp(
                    SlotMetrics, panelWidthDp, panelHeightDp, live.Roster.Rows, i, live.Roster.LiveCount)
                is not RailRect slot)
                continue;

            var top = slot.Top + ((TileHealthBaseline - NpcValueBoxLift) * k);
            if (yDp >= top && yDp <= top + (NpcValueBoxHeight * k))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// The flee pill: <c>FLEE</c> and the key that sends it, centred at the top of the tick row.
    ///
    /// <para>Not a button: the metronome toggle next door has a real (invisible) hit target and this
    /// does not. An accidental flee is among the most expensive misclicks in the game (MUD2 charges a
    /// share of total score to leave, and charges for a failed attempt too: a captured frame shows 102
    /// points and a whole experience level for one that never moved the player), and a two-second tick
    /// leaves no room for a confirmation step. The pill advertises Ctrl+F and offers no softer way to
    /// fire it.</para>
    ///
    /// <para>The motion is not drawn here: both alarm states pulse, and this canvas never animates
    /// (Invariant #1). The pulsing border and background come from a Composition sibling over this
    /// canvas, sized from <see cref="FleePillDp"/> and driven by <c>GamePage.UpdateCombatFleePill</c>.
    /// This method draws the still chip: fill, text, and the border in the quiet state only.</para>
    ///
    /// <para>The border is conditional because at Caution and EscapeNow the ring is what pulses, and a
    /// static full-strength ring of the same colour underneath (<c>#FF0000</c> over <c>#FF0000</c> does
    /// not dim) would read as motionless. The fill and text are drawn at every visible state.</para>
    /// </summary>
    private void DrawFleePill(SKCanvas canvas, float rowTop, FleePillStatus status, CombatLiveView live)
    {
        if (status == FleePillStatus.Hidden)
            return;

        var top = rowTop + PillTopInset + TickRowDrop;
        var wash = status == FleePillStatus.Visible ? PillQuietWash : 1f;

        _fill.Color = Dim(PillFill, wash);
        canvas.DrawRoundRect(PillLeft, top, PillWidth, PillHeight, PillRadius, PillRadius, _fill);

        if (status == FleePillStatus.Visible)
        {
            // Inset by half the stroke width so the ring sits inside the chip's bounds; the pulsing
            // sibling is laid on the same rectangle.
            _stroke.Color = Dim(PillEdge, wash);
            _stroke.StrokeWidth = PillStroke;
            canvas.DrawRoundRect(
                PillLeft + (PillStroke / 2f), top + (PillStroke / 2f),
                PillWidth - PillStroke, PillHeight - PillStroke,
                PillRadius, PillRadius, _stroke);
            _stroke.StrokeWidth = 1f;
        }

        // One centred string:
        //     ^F:  FLEE  sta:23
        // Bold at every state, like the dreamword chip's word: the escalation is brightness and the
        // pulse, not letterforms.
        //
        // The key leads because it is the one thing that can be done: "^F", not "Ctrl+F", for a hand
        // already on the keyboard.
        //
        // The stamina is on the pill because the decision is about that number.
        //
        // The price is MUD2's own arithmetic (MudSharp.Combat.FleeWorth, Bartle's formula, replayed
        // against every recorded flight), so it is right or absent: null (an input is missing) prints
        // nothing and no estimate is printed. Zero prints "free" rather than "-0", a known answer that
        // "-0" would read as a rounding artefact. A plain word, not a highlight: a price tag does not
        // frame the cheap band as an achievement.
        var baseline = top + (PillHeight / 2f) + 4f;
        var label = "^F:  FLEE";
        if (live.StaminaCurrent is int sta)
            label += "  sta:" + sta.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (MudSharp.Combat.FleeWorth.Cost(live.Score, live.StaminaCurrent, live.StaminaMax) is int cost)
            label += cost == 0
                ? "  free"
                : "  -" + cost.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

        // Ellipsized against the chip's padding. The worst realistic string fits, so this should not
        // fire; font metrics are the platform's to choose.
        _text.Color = Dim(PillText, wash);
        canvas.DrawText(Ellipsize(label, PillWidth - 20f, _pillFont),
            PillLeft + (PillWidth / 2f), baseline, SKTextAlign.Center, _pillFont, _text);
    }

    /// <summary>
    /// Where the flee pill sits, in device-independent units, for a rail rendered at
    /// <paramref name="panelWidthDp"/> wide: the geometry the Composition border/background behind this
    /// canvas has to match. The same contract as <see cref="TickTrackDp"/>: the rail lays itself out in
    /// its design space (<see cref="RailWidthFor"/>) and scales it, so a sibling in real dp needs the
    /// same factor.
    ///
    /// <para>The corner radius travels with the bounds because it carries the same scale factor. It
    /// equals <c>height / 2</c> today (<see cref="PillRadius"/> on <see cref="PillHeight"/>), a
    /// coincidence of the two numbers, not a property to rely on.</para>
    /// </summary>
    public static (double Left, double Right, double Bottom, double Height, double Radius) FleePillDp(
        double panelWidthDp, bool showStats)
    {
        var design = RailWidthFor(showStats);
        var pillLeft = Pad + ((design - (Pad * 2f) - PillWidth) / 2f);
        var k = panelWidthDp / design;
        return (
            pillLeft * k,
            (design - pillLeft - PillWidth) * k,
            // Measured up from the panel's bottom edge, off the offsets OnPaintSurface uses. The pill
            // lives inside the tick row, which sits above the player's tile, so that tile's height is
            // part of the chain. TickRowDrop subtracts: a drop measured downward from the row's top is
            // a reduction measured upward from the bottom.
            (TickRowBottomOffset + TickRowHeight - PillTopInset - PillHeight - TickRowDrop) * k,
            PillHeight * k,
            PillRadius * k);
    }

    /// <summary>
    /// The tick meter. Pale and grey: it is a timer, not a judgement, so it has no colour coding and
    /// no label, at any stamina.
    /// </summary>
    private void DrawTickRow(SKCanvas canvas, float y, CombatLiveView live)
    {
        // The toggle is a control, not a readout, so it is drawn whether or not a fight is running.
        DrawMetronomeToggle(canvas, y, MetronomeEnabled);

        // The rest of the row is a fight instrument and exists only while something is swinging. A
        // tick still running out of combat reads as a fight that never ended.
        //
        // Grace counts as not fighting: InCombat stays true for a few seconds after the last tracked
        // opponent dies so a pack straggler can rejoin the same encounter, which does not mean
        // anything is attacking. A track drawn with its fill stopped at zero would be worse than none:
        // on a countdown, empty means the swing is due now.
        if (!live.InCombat || InGracePeriod)
            return;

        // Only the empty track is drawn here; the moving fill is a Composition-driven sibling behind
        // this canvas (TickSweep), since the UI thread must not animate a progress bar.
        _fill.Color = new SKColor(0xff, 0xff, 0xff, 0x10);
        canvas.DrawRoundRect(Pad, TrackTopIn(y), TickTrackWidth, TickTrackHeight, 3f, 3f, _fill);

        // The flee pill sits over the gauge, drawn last so it covers the track, and only while there is
        // a reason to leave. Grace is handled by the early return above: nothing is attacking.
        DrawFleePill(canvas, y, live.FleePill, live);
    }

    /// <summary>
    /// The metronome toggle, at the right end of the tick row. Drawn unconditionally, in combat and
    /// out of it: it is a control, not a readout, and a switch that vanished when the fight ended
    /// could be operated only during a fight.
    ///
    /// <para>Lit when armed, outline when not. The hit target is a real (invisible) MAUI button laid
    /// over this in GamePage.xaml; this canvas stays InputTransparent and takes no gestures
    /// (Invariant #0).</para>
    /// </summary>
    private void DrawMetronomeToggle(SKCanvas canvas, float rowTop, bool armed)
    {
        var cx = Pad + Content - (MetronomeReserve / 2f) + 3f;
        var cy = rowTop + (TickRowHeight / 2f) + TickRowDrop;
        var tone = armed ? Vitality : Dim(InkDim, 0.8f);

        // A metronome: tapered body, and a pendulum arm that leans when armed and stands upright when
        // not; the lean reads as running without motion. _metronomeBodyPath is reused, reset before
        // each rebuild.
        _metronomeBodyPath.Reset();
        _metronomeBodyPath.MoveTo(cx - 5.5f, cy + 6f);
        _metronomeBodyPath.LineTo(cx + 5.5f, cy + 6f);
        _metronomeBodyPath.LineTo(cx + 2.5f, cy - 6f);
        _metronomeBodyPath.LineTo(cx - 2.5f, cy - 6f);
        _metronomeBodyPath.Close();

        _stroke.Color = tone;
        _stroke.StrokeWidth = 1.2f;
        canvas.DrawPath(_metronomeBodyPath, _stroke);

        if (armed)
        {
            _fill.Color = tone.WithAlpha(0x30);
            canvas.DrawPath(_metronomeBodyPath, _fill);
        }

        _stroke.StrokeWidth = 1.4f;
        canvas.DrawLine(cx, cy + 5f, armed ? cx + 3.5f : cx, cy - 8f, _stroke);
        _stroke.StrokeWidth = 1f;

        _fill.Color = tone;
        canvas.DrawCircle(armed ? cx + 2.2f : cx, cy - 2.5f, 1.6f, _fill);
    }

    /// <summary>
    /// How far the tick row's contents sit below the row's own centre line.
    ///
    /// <para>Applied to the contents, not the row's top edge: the row's position is the last link in
    /// the bottom-up chain RailSlotGeometry divides against to decide how many opponent slots fit, so
    /// moving the row would move the player's tile and the opponent stack and change that count.</para>
    /// </summary>
    private const float TickRowDrop = 6f;

    /// <summary>The tick track's top edge within its row. Shared with <see cref="TickTrackDp"/>, so
    /// the Composition sweep cannot drift off the track the canvas draws.</summary>
    private static float TrackTopIn(float rowTop)
        => rowTop + (TickRowHeight / 2f) - (TickTrackHeight / 2f) + TickRowDrop;

    /// <summary>
    /// Where the tick track sits, in device-independent units, for a rail rendered at
    /// <paramref name="panelWidthDp"/> wide: the geometry the Composition sweep behind this canvas has
    /// to match.
    ///
    /// <para>The rail lays itself out in a design coordinate space (<see cref="RailWidthFor"/>) and
    /// scales it to the width given (see OnPaintSurface), so a sibling positioned in real dp needs the
    /// same scale factor. It is exposed from here so the arithmetic is not restated in XAML.</para>
    /// </summary>
    public static (double Left, double Right, double Bottom, double Height) TickTrackDp(
        double panelWidthDp, bool showStats)
    {
        var k = panelWidthDp / RailWidthFor(showStats);
        return (
            Pad * k,
            (Pad + MetronomeReserve) * k,
            // Measured up from the bottom edge, so the row-internal drop subtracts here.
            (TickRowBottomOffset + (TickRowHeight / 2f) - (TickTrackHeight / 2f) - TickRowDrop) * k,
            TickTrackHeight * k);
    }

    /// <summary>Whether the metronome click is armed. A view-level display flag, not part of
    /// <see cref="CombatLiveView"/>: it is a client preference, and putting it in the frame state would
    /// republish the fight to toggle a switch.</summary>
    public static readonly BindableProperty MetronomeEnabledProperty = BindableProperty.Create(
        nameof(MetronomeEnabled), typeof(bool), typeof(CombatRailView), true,
        propertyChanged: (b, _, _) => ((CombatRailView)b).InvalidateSurface());

    public bool MetronomeEnabled
    {
        get => (bool)GetValue(MetronomeEnabledProperty);
        set => SetValue(MetronomeEnabledProperty, value);
    }

    /// <summary>
    /// True while the encounter is held open only by the post-kill grace window: every tracked
    /// opponent is dead or gone.
    ///
    /// <para>Its own bindable property, not a <see cref="CombatLiveView"/> field: the grace flag
    /// changes on its own notification without the frame state being rebuilt, so folding it into the
    /// frame would leave it stale.</para>
    /// </summary>
    public static readonly BindableProperty InGracePeriodProperty = BindableProperty.Create(
        nameof(InGracePeriod), typeof(bool), typeof(CombatRailView), false,
        propertyChanged: (b, _, _) => ((CombatRailView)b).InvalidateSurface());

    public bool InGracePeriod
    {
        get => (bool)GetValue(InGracePeriodProperty);
        set => SetValue(InGracePeriodProperty, value);
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static string Ellipsize(string value, float maxWidth, SKFont font)
    {
        if (string.IsNullOrEmpty(value) || font.MeasureText(value) <= maxWidth)
            return value;
        for (var len = value.Length - 1; len > 1; len--)
        {
            var candidate = string.Concat(value.AsSpan(0, len), "...");
            if (font.MeasureText(candidate) <= maxWidth)
                return candidate;
        }
        return value;
    }
}
