using System.Text;
using MudSharp.Session;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// A handler that throws on a line must not end the read loop, which is the thread that calls
/// <see cref="MudSession.Feed"/>. With a <see cref="MudSession.LineHandlerFaulted"/> subscriber the
/// fault is reported and delivery goes on; without one the exception propagates, so a bug in a handler
/// still fails a test.
/// </summary>
public class LineHandlerContainmentTests
{
    private static MudSession NewSession() => new(new MudSessionOptions { FesHeartbeatInterval = TimeSpan.Zero });

    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    [Fact]
    public void AThrowingHandler_IsReported_AndTheNextHandlerAndLineStillArrive()
    {
        using var session = NewSession();
        var seen = new List<string>();
        var faults = new List<Exception>();
        session.LineHandlerFaulted += faults.Add;
        session.LineReady += _ => throw new InvalidOperationException("handler bug");
        session.LineReady += line => seen.Add(line.PlainText);

        session.Feed(Bytes("one\r\ntwo\r\n"));

        Assert.Equal(["one", "two"], seen);
        Assert.Equal(2, faults.Count);
        Assert.All(faults, f => Assert.IsType<InvalidOperationException>(f));
    }

    [Fact]
    public void WithNoFaultSubscriber_AHandlerExceptionPropagates()
    {
        using var session = NewSession();
        session.LineReady += _ => throw new InvalidOperationException("handler bug");

        Assert.Throws<InvalidOperationException>(() => session.Feed(Bytes("one\r\n")));
    }

    [Fact]
    public void AFaultHandlerThatThrows_DoesNotEndFeed()
    {
        using var session = NewSession();
        var seen = new List<string>();
        session.LineHandlerFaulted += _ => throw new InvalidOperationException("logger bug");
        session.LineReady += _ => throw new InvalidOperationException("handler bug");
        session.LineReady += line => seen.Add(line.PlainText);

        session.Feed(Bytes("one\r\n"));

        Assert.Equal(["one"], seen);
    }
}
