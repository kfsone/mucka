using MudSharp.Models;
using Mucka.Commands;

namespace Mucka.Util.Tests;

/// <summary>
/// The auto-login answers prompts in the order the server presents them, sends the password only at
/// the password prompt, and sends each credential once per sequence. <see cref="MudLoginHandler.Reset"/>
/// starts the sequence over, including after the game has been entered and the handler detached.
/// </summary>
public class MudLoginHandlerTests
{
    private sealed class FakeChannel : ILoginChannel
    {
        public event Action<StyledLine>? LineReady;
        public event Action? GameModeEntered;
        public readonly List<string> Sent = [];
        public int ClientModeEntries;

        public void SendLine(string line) => Sent.Add(line);
        public void SendClientModeEntry() => ClientModeEntries++;

        public int Subscribers => LineReady?.GetInvocationList().Length ?? 0;

        /// <summary>A prompt: the partial line a read ends on.</summary>
        public void Prompt(string text) => LineReady?.Invoke(Line(text, partial: true));

        /// <summary>A complete line, as the server ends it with a newline.</summary>
        public void Complete(string text) => LineReady?.Invoke(Line(text, partial: false));

        public void EnterGameMode() => GameModeEntered?.Invoke();

        private static StyledLine Line(string text, bool partial)
            => new([new StyledSpan(text, TextStyle.Default)], isPartial: partial);
    }

    private static (FakeChannel channel, MudLoginHandler handler) Arm()
    {
        var channel = new FakeChannel();
        return (channel, new MudLoginHandler(channel, "mud", "ACCOUNT1", "hunter2"));
    }

    [Fact]
    public void ThePromptsAreAnsweredInTheOrderTheServerPresentsThem()
    {
        var (c, _) = Arm();

        c.Prompt("login: ");
        Assert.Equal(["mud"], c.Sent);
        c.Prompt("Account ID: ");
        Assert.Equal(["mud", "ACCOUNT1"], c.Sent);
        c.Prompt("Password: ");
        Assert.Equal(["mud", "ACCOUNT1", "hunter2"], c.Sent);
        Assert.Equal(0, c.ClientModeEntries);
        c.Prompt("Option (H for help): ");
        Assert.Equal(1, c.ClientModeEntries);
        Assert.Equal(["mud", "ACCOUNT1", "hunter2"], c.Sent);
    }

    [Fact]
    public void ThePasswordIsSentOnlyAtThePasswordPrompt()
    {
        var (c, _) = Arm();

        c.Prompt("login: ");
        c.Prompt("Account ID: ");
        Assert.DoesNotContain("hunter2", c.Sent);

        c.Prompt("Option (H for help): ");
        Assert.DoesNotContain("hunter2", c.Sent);

        c.Prompt("Password: ");
        Assert.Equal(1, c.Sent.Count(s => s == "hunter2"));
    }

    [Fact]
    public void ACompleteLineIsNeverAnswered()
    {
        var (c, _) = Arm();

        c.Complete("login: ");
        c.Complete("Account ID: ");
        c.Complete("Password: ");
        c.Complete("Option (H for help): ");

        Assert.Empty(c.Sent);
        Assert.Equal(0, c.ClientModeEntries);
    }

    /// <summary>A refused login asks for the account again. The same credentials are not sent twice, so
    /// a wrong password is not retried in a loop.</summary>
    [Fact]
    public void EachCredentialIsSentOncePerSequence()
    {
        var (c, _) = Arm();

        c.Prompt("Account ID: ");
        c.Prompt("Password: ");
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");
        c.Prompt("Option (H for help): ");
        c.Prompt("Option (H for help): ");

        Assert.Equal(["ACCOUNT1", "hunter2"], c.Sent);
        Assert.Equal(1, c.ClientModeEntries);
    }

    /// <summary>A partial line that merely mentions the password, after it was sent, answers nothing:
    /// the banner "Please change your password. Type /P at the prompt" follows a good login.</summary>
    [Fact]
    public void AMentionOfThePassword_AfterItWasSent_AnswersNothing()
    {
        var (c, _) = Arm();
        c.Prompt("Password: ");
        c.Sent.Clear();

        c.Prompt("+- Please change your password. Type /P at the \"*\" prompt. -+");

        Assert.Empty(c.Sent);
    }

    [Fact]
    public void NothingIsAnsweredOnceGameModeIsEntered_AndTheHandlerLetsGo()
    {
        var (c, _) = Arm();
        c.EnterGameMode();

        c.Prompt("login: ");
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");

        Assert.Empty(c.Sent);
        Assert.Equal(0, c.Subscribers);
    }

    /// <summary>Reset is what a reconnect on the same connection calls. After game mode the handler has
    /// detached itself; Reset has to attach it again, or the second login is never answered.</summary>
    [Fact]
    public void Reset_AfterGameMode_AnswersTheNextLoginFromTheTop()
    {
        var (c, h) = Arm();
        c.Prompt("login: ");
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");
        c.Prompt("Option (H for help): ");
        c.EnterGameMode();
        c.Sent.Clear();
        var entries = c.ClientModeEntries;

        h.Reset();

        Assert.Equal(1, c.Subscribers);
        c.Prompt("login: ");
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");
        c.Prompt("Option (H for help): ");
        Assert.Equal(["mud", "ACCOUNT1", "hunter2"], c.Sent);
        Assert.Equal(entries + 1, c.ClientModeEntries);
    }

    [Fact]
    public void Reset_WhileStillAttached_DoesNotAnswerEachPromptTwice()
    {
        var (c, h) = Arm();
        h.Reset();
        h.Reset();

        Assert.Equal(1, c.Subscribers);
        c.Prompt("Account ID: ");
        Assert.Equal(["ACCOUNT1"], c.Sent);
    }

    [Fact]
    public void Reset_MidLogin_StartsTheSequenceOver()
    {
        var (c, h) = Arm();
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");

        h.Reset();
        c.Prompt("Account ID: ");
        c.Prompt("Password: ");

        Assert.Equal(["ACCOUNT1", "hunter2", "ACCOUNT1", "hunter2"], c.Sent);
    }

    [Fact]
    public void Detach_StopsTheAnswers()
    {
        var (c, h) = Arm();
        h.Detach();

        c.Prompt("login: ");

        Assert.Empty(c.Sent);
        Assert.Equal(0, c.Subscribers);
    }
}
