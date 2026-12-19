using MudSharp.Models;
using Mucka.Commands;

namespace Mucka.Util.Tests;

/// <summary>
/// The guided login's walk through the MUD Shell, against a scripted shell that answers each line the
/// controller sends.
///
/// <para>Operator rule: persona-picker Cancel or Escape ends the connection, and only an explicit
/// Drop to menu exposes the shell. Cancel is <see cref="GuidedLoginOutcome.Cancelled"/>, the outcome
/// both callers end the connection on; Drop to menu is
/// <see cref="GuidedLoginOutcome.ManualAtOptionMenu"/>. A fault resolves as Cancelled too.</para>
///
/// <para>"q" backs out of the persona-name prompt, and at the Option menu it means QUIT. The scripted
/// shell records a "q" typed at the Option menu as <see cref="FakeShell.LoggedOut"/>.</para>
/// </summary>
public class GuidedLoginControllerTests
{
    private const string OptionPrompt = "Option (H for help): ";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private sealed class FakeShell : IGuidedLoginChannel
    {
        private enum At { Motd, MotdPause, Option, NamePrompt, SexPrompt, Game }

        private At _at = At.Option;
        private int _pausesLeft;

        /// <summary>The MOTD's "Skip the rest? (y/n)", answered with the banner.</summary>
        public void AskToSkipTheMotd()
        {
            _at = At.Motd;
            Prompt("Skip the rest? (y/n) ");
        }

        /// <summary>A MOTD of <paramref name="pages"/> notices, each ending on "Hit return.";
        /// the return after the last is answered with the banner.</summary>
        public void PauseTheMotd(int pages = 1)
        {
            _at = At.MotdPause;
            _pausesLeft = pages;
            Complete("ollie logged in on ttyp3.");
            MotdPage();
        }

        private void MotdPage()
        {
            Complete("*********From: Foddy*********");
            Complete("I'm delighted to announce that, from today, Heiach will be known as Heiach the");
            Complete("*****************************");
            Prompt("Hit return.");
        }

        public event Action<StyledLine>? LineReady;
        public event Action<string>? MailReceived;
        public event Action? GameModeEntered;
        public event Action<Exception?>? Disconnected;

        public readonly List<string> Sent = [];
        public string[] Personae = ["Ollie", "Awlie"];
        public bool FreeSlot = true;
        /// <summary>How many more times the shell refuses each name.</summary>
        public readonly Dictionary<string, int> Refusals = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many "p"s the shell answers with "Option unavailable.", as when an
        /// unterminated FES probe is spliced onto them.</summary>
        public int PlaysEaten;
        /// <summary>How many "p"s the shell answers with "The database is still initialising.".</summary>
        public int PlaysDuringRebuild;
        /// <summary>Runs after each still-initialising answer.</summary>
        public Action? AfterRebuildAnswer;
        /// <summary>A "q" at the name prompt returns to the Option menu without printing its prompt.</summary>
        public bool QuitIsSilent;

        public int Subscribers =>
            (LineReady?.GetInvocationList().Length ?? 0) + (MailReceived?.GetInvocationList().Length ?? 0)
            + (GameModeEntered?.GetInvocationList().Length ?? 0) + (Disconnected?.GetInvocationList().Length ?? 0);
        public Exception? ThrowOnSend;
        public Func<IReadOnlyList<PersonaSlot>, IReadOnlyList<PersonaSlot>> Rank = p => p;
        public IReadOnlyList<PersonaSlot>? NotedSlots;
        public bool LoggedOut;

        public bool AtOptionMenu => _at == At.Option && !LoggedOut;

        public void SendLine(string line)
        {
            Sent.Add(line);
            if (ThrowOnSend is { } ex)
                throw ex;
            switch (_at)
            {
                case At.Motd when line == "y":
                    _at = At.Option;
                    Banner();
                    break;
                case At.MotdPause when line == "" && --_pausesLeft > 0:
                    MotdPage();
                    break;
                case At.MotdPause when line == "":
                    _at = At.Option;
                    Banner(loggedIn: false);
                    break;
                case At.Option when line == "q":
                    LoggedOut = true;
                    break;
                case At.Option when line == "p" && PlaysEaten > 0:
                    PlaysEaten--;
                    Complete("Option unavailable.");
                    Prompt(OptionPrompt);
                    break;
                case At.Option when line == "p" && PlaysDuringRebuild > 0:
                    PlaysDuringRebuild--;
                    Complete("The database is still initialising.");
                    Prompt(OptionPrompt);
                    AfterRebuildAnswer?.Invoke();
                    break;
                case At.Option when line == "p":
                    _at = At.NamePrompt;
                    ListPersonae();
                    break;
                case At.Option:
                    Complete("Option unavailable.");
                    Prompt(OptionPrompt);
                    break;
                case At.NamePrompt when line == "q":
                    _at = At.Option;
                    if (!QuitIsSilent)
                        Prompt(OptionPrompt);
                    break;
                case At.NamePrompt when Refusals.TryGetValue(line, out var left) && left > 0:
                    Refusals[line] = left - 1;
                    Complete($"Sorry, I can't call you \"{line}\".");
                    Prompt("What shall I call you instead? ");
                    break;
                case At.NamePrompt when Personae.Contains(line):
                    EnterGame();
                    break;
                case At.NamePrompt:
                    _at = At.SexPrompt;
                    Complete("Creating new persona.");
                    Prompt("What sex do you wish to be? ");
                    break;
                case At.SexPrompt when line is "m" or "f":
                    EnterGame();
                    break;
            }
        }

        public void NotePersonaSlots(IReadOnlyList<PersonaSlot> slots) => NotedSlots = slots;

        public IReadOnlyList<PersonaSlot> OrderMostRecentFirst(IReadOnlyList<PersonaSlot> personae) => Rank(personae);

        public void Complete(string text) => LineReady?.Invoke(Line(text, partial: false));

        public void Prompt(string text) => LineReady?.Invoke(Line(text, partial: true));

        public void Mail(string sender) => MailReceived?.Invoke(sender);

        public void Drop() => Disconnected?.Invoke(null);

        /// <summary>The login banner up to the first Option prompt. A MOTD has already printed the
        /// "logged in on" line.</summary>
        public void Banner(int mailItems = 0, bool loggedIn = true)
        {
            if (loggedIn)
                Complete("ollie logged in on ttyp3.");
            Complete("  Welcome to MUD2");
            Complete("[Checking mail...]");
            Complete(mailItems > 0 ? $"[You have mail: {mailItems} items]" : "[You have no mail]");
            Prompt(OptionPrompt);
        }

        private void ListPersonae()
        {
            var entries = Personae.Select((name, i) => $"({i + 1})     {name}").ToList();
            if (FreeSlot)
                entries.Add("        **Unused**");
            Complete("The personae available to you are:");
            for (var i = 0; i < entries.Count; i++)
                Complete(entries[i] + (i == entries.Count - 1 ? "." : ","));
            Prompt("By what name shall I call you? ");
        }

        private void EnterGame()
        {
            _at = At.Game;
            GameModeEntered?.Invoke();
        }

        private static StyledLine Line(string text, bool partial)
            => new([new StyledSpan(text, TextStyle.Default)], isPartial: partial);
    }

    private sealed class Harness : IDisposable
    {
        public readonly FakeShell Shell = new();
        public readonly List<string> Sounds = [];
        public readonly List<string> Errors = [];
        public readonly GuidedLoginController Controller;

        public void Dispose() => Controller.Dispose();

        public Harness(GuidedLoginOptions options, Action<FakeShell>? arrange = null,
            TimeSpan? landmarkTimeout = null, TimeSpan? dbRetryInterval = null)
        {
            arrange?.Invoke(Shell);
            Controller = new GuidedLoginController(Shell, options, Sounds.Add, (context, _) => Errors.Add(context));
            if (landmarkTimeout is { } landmark)
                Controller.LandmarkTimeout = landmark;
            if (dbRetryInterval is { } retry)
                Controller.DbRetryInterval = retry;
            // The Option prompt reprinted once the server has answered the client-mode entry.
            Controller.PhaseChanged += phase =>
            {
                if (phase == GuidedLoginPhase.NegotiatingShell)
                    Shell.Prompt(OptionPrompt);
            };
        }

        public Task<GuidedLoginResult> RunAsync(CancellationToken ct = default)
            => Controller.RunAsync(ct).WaitAsync(Guard, CancellationToken.None);
    }

    private static GuidedLoginOptions AtLogin(string? persona = null) => new(PreferredPersonaName: persona);

    private static GuidedLoginOptions AtOptionMenu(IReadOnlyList<PersonaSlot>? knownSlots = null)
        => GuidedLoginOptions.ForReentry(
            knownSlots is null ? SessionDropReason.Unknown : SessionDropReason.Reset, knownSlots);

    [Fact]
    public async Task AConfiguredPersonaInTheListIsLoggedStraightIn()
    {
        using var h = new Harness(AtLogin("ollie"));
        IReadOnlyList<StyledLine>? splash = null;
        var pickerShown = false;
        h.Controller.SplashTextReady += lines => splash = lines;
        h.Controller.PersonaChoiceReady += _ => pickerShown = true;
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "Ollie"], h.Shell.Sent);
        Assert.False(pickerShown);
        Assert.Equal(["Ollie", "Awlie", null], h.Shell.NotedSlots!.Select(s => s.Name));
        Assert.Equal(["  Welcome to MUD2"], splash!.Select(l => l.PlainText));
        Assert.Empty(h.Sounds);
    }

    [Fact]
    public async Task AYesNoPromptBeforeTheBannerIsAnsweredYes()
    {
        using var h = new Harness(AtLogin("Ollie"));
        h.Shell.AskToSkipTheMotd();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["y", "p", "Ollie"], h.Shell.Sent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EachMotdPauseBeforeTheBannerIsAnsweredWithAReturn(int pages)
    {
        using var h = new Harness(AtLogin("Ollie"));
        IReadOnlyList<StyledLine>? splash = null;
        h.Controller.SplashTextReady += lines => splash = lines;
        h.Shell.PauseTheMotd(pages);

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal([.. Enumerable.Repeat("", pages), "p", "Ollie"], h.Shell.Sent);
        Assert.Equal(["  Welcome to MUD2"], splash!.Select(l => l.PlainText));
    }

    [Fact]
    public async Task RefusedCredentialsFailAsCredentialsRejected()
    {
        using var h = new Harness(AtLogin("Ollie"));
        string? failure = null;
        h.Controller.Failed += reason => failure = reason;
        h.Shell.Complete("Incorrect account ID or password.");
        h.Shell.Complete("Type QUIT to quit.");
        h.Shell.Prompt("Account ID: ");

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Failed, result.Outcome);
        Assert.True(result.CredentialsRejected);
        Assert.Equal(result.FailureReason, failure);
        Assert.Empty(h.Shell.Sent);
    }

    [Fact]
    public async Task ThePickerOffersThePersonaeInTheChannelsOrderWithoutTheFreeSlot()
    {
        using var h = new Harness(AtLogin(), shell => shell.Rank = p => p.Reverse().ToList());
        PersonaChoice? offered = null;
        h.Controller.PersonaChoiceReady += choice =>
        {
            offered = choice;
            h.Controller.SelectExistingPersona("Awlie");
        };
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["Awlie", "Ollie"], offered!.Slots.Select(s => s.Name));
        Assert.True(offered.CanCreateNew);
        Assert.Equal(["p", "Awlie"], h.Shell.Sent);
    }

    [Fact]
    public async Task PickerCancelBacksOutOfTheNamePromptAndEndsTheConnection()
    {
        using var h = new Harness(AtLogin());
        h.Controller.PersonaChoiceReady += _ => h.Controller.CancelPersonaChoice();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Equal(["p", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task DropToMenuFromThePickerLeavesThePlayerAtTheOptionMenu()
    {
        using var h = new Harness(AtLogin());
        h.Controller.PersonaChoiceReady += _ => h.Controller.DropToMenu();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.ManualAtOptionMenu, result.Outcome);
        Assert.Equal(["p", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task CancellingTheEarlyPickerTypesNoQuitAtTheOptionMenu()
    {
        var known = new List<PersonaSlot> { new(1, "Ollie", false), new(2, "Awlie", false) };
        using var h = new Harness(AtOptionMenu(known));
        h.Controller.PersonaChoiceReady += _ => h.Controller.CancelPersonaChoice();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Equal([""], h.Shell.Sent);
        Assert.False(h.Shell.LoggedOut);
    }

    [Fact]
    public async Task DropToMenuFromTheEarlyPickerTypesNoQuitAtTheOptionMenu()
    {
        var known = new List<PersonaSlot> { new(1, "Ollie", false), new(2, "Awlie", false) };
        using var h = new Harness(AtOptionMenu(known));
        h.Controller.PersonaChoiceReady += _ => h.Controller.DropToMenu();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.ManualAtOptionMenu, result.Outcome);
        Assert.Equal([""], h.Shell.Sent);
        Assert.False(h.Shell.LoggedOut);
    }

    [Fact]
    public async Task TheEarlyPickersChoiceIsLoggedInOnceTheShellListsThePersonae()
    {
        var known = new List<PersonaSlot> { new(1, "Ollie", false), new(2, "Awlie", false) };
        using var h = new Harness(AtOptionMenu(known));
        h.Controller.PersonaChoiceReady += _ => h.Controller.SelectExistingPersona("Awlie");

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["", "p", "Awlie"], h.Shell.Sent);
    }

    [Fact]
    public async Task ANewNameFromTheEarlyPickerIsCreated()
    {
        var known = new List<PersonaSlot> { new(1, "Ollie", false), new(2, null, true) };
        using var h = new Harness(AtOptionMenu(known));
        h.Controller.PersonaChoiceReady += _ => h.Controller.RequestCreateNew("Newbie");
        h.Controller.CreateConfirmationReady += _ => h.Controller.ConfirmCreateSex('m');

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["", "p", "Newbie", "m"], h.Shell.Sent);
    }

    [Fact]
    public async Task AnEarlyPickThatHasGoneByTheTimeTheShellListsIsOfferedAgainNotCreated()
    {
        var known = new List<PersonaSlot> { new(1, "Ollie", false), new(2, "Awlie", false) };
        using var h = new Harness(AtOptionMenu(known), shell => shell.Personae = ["Ollie"]);
        var pickerShown = 0;
        var createAsked = false;
        h.Controller.PersonaChoiceReady += _ =>
        {
            if (++pickerShown == 1)
                h.Controller.SelectExistingPersona("Awlie");
            else
                h.Controller.SelectExistingPersona("Ollie");
        };
        h.Controller.CreateConfirmationReady += _ =>
        {
            createAsked = true;
            h.Controller.CancelCreate();
        };

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, pickerShown);
        Assert.False(createAsked);
        Assert.Equal(["", "p", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task DisposeUnsubscribesFromTheChannel()
    {
        using var h = new Harness(AtLogin("Ollie"));
        h.Shell.Banner();
        var result = await h.RunAsync();
        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);

        h.Controller.Dispose();
        h.Shell.Mail("Bob");

        Assert.Empty(h.Sounds);
        Assert.Equal(0, h.Shell.Subscribers);
    }

    [Fact]
    public async Task DropToMenuReprintsTheOptionPromptWhenTheQuitShowsNone()
    {
        using var h = new Harness(AtLogin(), shell => shell.QuitIsSilent = true,
            landmarkTimeout: TimeSpan.FromMilliseconds(100));
        h.Controller.PersonaChoiceReady += _ => h.Controller.DropToMenu();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.ManualAtOptionMenu, result.Outcome);
        Assert.Equal(["p", "q", ""], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task ANewNameRefusedOnceIsSentAgain()
    {
        using var h = new Harness(AtLogin("Newbie"), shell => shell.Refusals["Newbie"] = 1);
        h.Controller.CreateConfirmationReady += _ => h.Controller.ConfirmCreateSex('f');
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "Newbie", "Newbie", "f"], h.Shell.Sent);
    }

    [Fact]
    public async Task ANewNameRefusedTwiceFailsAndBacksOut()
    {
        using var h = new Harness(AtLogin("Newbie"), shell => shell.Refusals["Newbie"] = 2);
        h.Controller.CreateConfirmationReady += _ => h.Controller.ConfirmCreateSex('f');
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Failed, result.Outcome);
        Assert.Equal(["p", "Newbie", "Newbie", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task AnExistingNameRefusedOnceIsSentAgain()
    {
        using var h = new Harness(AtLogin("Ollie"), shell => shell.Refusals["Ollie"] = 1);
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "Ollie", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task APlayRefusedDuringARebuildIsSentAgainAtThePace()
    {
        using var h = new Harness(AtLogin("Ollie"), shell => shell.PlaysDuringRebuild = 2,
            dbRetryInterval: TimeSpan.FromMilliseconds(50));
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "p", "p", "Ollie"], h.Shell.Sent);
    }

    /// <summary>The notice is asynchronous: it arrives while the controller waits out the pace.</summary>
    [Fact]
    public async Task ARebuildFinishedNoticeIsAnsweredWithoutWaitingForThePace()
    {
        using var h = new Harness(AtLogin("Ollie"), shell =>
            {
                shell.PlaysDuringRebuild = 1;
                shell.AfterRebuildAnswer = () => _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    shell.Complete("The database has finished initialising.");
                });
            },
            dbRetryInterval: TimeSpan.FromMinutes(10));
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "p", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task AReentryWithoutAKnownListAsksTheShellThenThePlayer()
    {
        using var h = new Harness(AtOptionMenu());
        h.Controller.PersonaChoiceReady += _ => h.Controller.SelectExistingPersona("Ollie");

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["", "p", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task MailDropToMenuStopsAtTheOptionMenuWithoutTyping()
    {
        using var h = new Harness(AtLogin("Ollie"));
        int? noticed = null;
        h.Controller.MailNoticeReady += items =>
        {
            noticed = items;
            h.Controller.ResolveMail(dropToMenu: true);
        };
        h.Shell.Banner(mailItems: 2);

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.ManualAtOptionMenu, result.Outcome);
        Assert.Equal(2, noticed);
        Assert.Equal(2, result.MailItems);
        Assert.Empty(h.Shell.Sent);
        Assert.Equal([GuidedLoginController.MailSound], h.Sounds);
    }

    [Fact]
    public async Task MailCarryOnLogsTheConfiguredPersonaIn()
    {
        using var h = new Harness(AtLogin("Ollie"));
        h.Controller.MailNoticeReady += _ => h.Controller.ResolveMail(dropToMenu: false);
        h.Shell.Banner(mailItems: 1);

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, result.MailItems);
        Assert.Equal(["p", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task AMailNoticeSoundsAtTheDecisionPointAndAtOnceAfterIt()
    {
        using var h = new Harness(AtLogin("Ollie"));
        h.Controller.MailNoticeReady += _ => h.Controller.ResolveMail(dropToMenu: false);
        h.Shell.Banner();
        h.Shell.Mail("Bob");
        Assert.Empty(h.Sounds);

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, result.MailItems);
        Assert.Equal([GuidedLoginController.MailSound], h.Sounds);
        h.Shell.Mail("Bob");
        Assert.Equal(2, h.Sounds.Count);
    }

    [Fact]
    public async Task AMissingConfiguredPersonaIsCreatedWithTheSexLowercased()
    {
        using var h = new Harness(AtLogin("Newbie"));
        string? confirming = null;
        h.Controller.CreateConfirmationReady += name =>
        {
            confirming = name;
            h.Controller.ConfirmCreateSex('F');
        };
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal("Newbie", confirming);
        Assert.Equal(["p", "Newbie", "f"], h.Shell.Sent);
    }

    [Fact]
    public async Task CancellingCreationBacksOutOfTheNamePromptAndEndsTheConnection()
    {
        using var h = new Harness(AtLogin("Newbie"));
        h.Controller.CreateConfirmationReady += _ => h.Controller.CancelCreate();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Equal(["p", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task APickedNewNameIsCreatedAfterItsOwnConfirmation()
    {
        using var h = new Harness(AtLogin());
        h.Controller.PersonaChoiceReady += _ => h.Controller.RequestCreateNew("Newbie");
        h.Controller.CreateConfirmationReady += _ => h.Controller.ConfirmCreateSex('m');
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "Newbie", "m"], h.Shell.Sent);
    }

    [Fact]
    public async Task DropToMenuFromTheCreateConfirmationLeavesThePlayerAtTheOptionMenu()
    {
        using var h = new Harness(AtLogin("Newbie"));
        h.Controller.CreateConfirmationReady += _ => h.Controller.DropToMenu();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.ManualAtOptionMenu, result.Outcome);
        Assert.Equal(["p", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    /// <summary>The overlay's Cancel button and the back button cancel the token.</summary>
    [Fact]
    public async Task TheOverlaysCancelEndsTheConnectionWithoutTyping()
    {
        using var cts = new CancellationTokenSource();
        using var h = new Harness(AtLogin("Ollie"));
        h.Controller.MailNoticeReady += _ => cts.Cancel();
        h.Shell.Banner(mailItems: 1);

        var result = await h.RunAsync(cts.Token);

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Empty(h.Shell.Sent);
        Assert.False(h.Shell.LoggedOut);
    }

    [Fact]
    public async Task AMissingConfiguredPersonaWithNoFreeSlotFailsAndBacksOut()
    {
        using var h = new Harness(AtLogin("Newbie"), shell => shell.FreeSlot = false);
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Failed, result.Outcome);
        Assert.Equal(["p", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task ANameRefusedTwiceFailsAndBacksOut()
    {
        using var h = new Harness(AtLogin("Ollie"), shell => shell.Refusals["Ollie"] = 2);
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Failed, result.Outcome);
        Assert.Contains("\"Ollie\"", result.FailureReason);
        Assert.Equal(["p", "Ollie", "Ollie", "q"], h.Shell.Sent);
        Assert.True(h.Shell.AtOptionMenu);
    }

    [Fact]
    public async Task APlayEatenByStaleInputIsSentAgain()
    {
        using var h = new Harness(AtLogin("Ollie"), shell => shell.PlaysEaten = 1);
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(["p", "p", "Ollie"], h.Shell.Sent);
    }

    [Fact]
    public async Task ADropWhileThePickerIsUpCancelsWithoutTyping()
    {
        using var h = new Harness(AtLogin());
        h.Controller.PersonaChoiceReady += _ => h.Shell.Drop();
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Equal(["p"], h.Shell.Sent);
    }

    [Fact]
    public async Task AFaultEndsTheConnectionAndIsReported()
    {
        using var h = new Harness(AtLogin("Ollie"), shell => shell.ThrowOnSend = new IOException("socket gone"));
        h.Shell.Banner();

        var result = await h.RunAsync();

        Assert.Equal(GuidedLoginOutcome.Cancelled, result.Outcome);
        Assert.Equal(["GuidedLoginRun"], h.Errors);
        Assert.Equal(["p"], h.Shell.Sent);
    }
}
