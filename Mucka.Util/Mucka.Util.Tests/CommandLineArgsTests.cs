using Mucka.Commands;

namespace Mucka.Util.Tests;

/// <summary>
/// The launch command line: every option, the platform-gated ones, and the errors. Parsing stops at
/// the first error.
/// </summary>
public class CommandLineArgsTests
{
    [Fact]
    public void EveryOptionIsTaken()
    {
        var args = CommandLineArgs.Parse(
            ["-profile", "Main", "-host", "mud2.co.uk", "-port", "2323", "-user", "mud",
             "-account", "A0001", "-password", "hunter2", "-record"]);

        Assert.Null(args.Error);
        Assert.Equal("Main", args.Profile);
        Assert.Equal("mud2.co.uk", args.Host);
        Assert.Equal(2323, args.Port);
        Assert.Equal("mud", args.User);
        Assert.Equal("A0001", args.Account);
        Assert.Equal("hunter2", args.Password);
        Assert.True(args.Record);
        Assert.True(args.HasDirectConnectOptions);
    }

    [Fact]
    public void NoArgumentsIsNoErrorAndNoDirectConnect()
    {
        var args = CommandLineArgs.Parse([]);

        Assert.Null(args.Error);
        Assert.False(args.HasDirectConnectOptions);
        Assert.False(args.Record);
    }

    [Theory]
    [InlineData("-profile")]
    [InlineData("-host")]
    [InlineData("-port")]
    [InlineData("-user")]
    [InlineData("-account")]
    [InlineData("-password")]
    public void EachConnectionOptionAloneAsksForADirectConnect(string flag)
    {
        var args = CommandLineArgs.Parse([flag, "23"]);

        Assert.Null(args.Error);
        Assert.True(args.HasDirectConnectOptions);
    }

    [Fact]
    public void RecordTakesNoValueAndIsNotADirectConnect()
    {
        var args = CommandLineArgs.Parse(["-record", "stray", "-host", "h"]);

        Assert.Null(args.Error);
        Assert.True(args.Record);
        Assert.Equal("h", args.Host);

        Assert.False(CommandLineArgs.Parse(["-record"]).HasDirectConnectOptions);
    }

    [Fact]
    public void DoubleDashesAndCaseAreAccepted()
    {
        var args = CommandLineArgs.Parse(["--HOST", "h", "-Password", "pw"]);

        Assert.Null(args.Error);
        Assert.Equal("h", args.Host);
        Assert.Equal("pw", args.Password);
    }

    [Fact]
    public void PositionalArgumentsAreSkipped()
    {
        var args = CommandLineArgs.Parse(["mucka.exe", "-host", "h", "leftover"]);

        Assert.Null(args.Error);
        Assert.Equal("h", args.Host);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("65535", 65535)]
    [InlineData("0", null)]
    [InlineData("65536", null)]
    [InlineData("-1", null)]
    [InlineData("telnet", null)]
    public void APortOutsideOneTo65535IsIgnoredWithoutAnError(string value, int? expected)
    {
        var args = CommandLineArgs.Parse(["-port", value]);

        Assert.Null(args.Error);
        Assert.Equal(expected, args.Port);
    }

    [Fact]
    public void AnOptionAtTheEndWithNoValueIsAMissingValue()
    {
        var args = CommandLineArgs.Parse(["-host"]);

        Assert.Equal("Missing value for command-line option: -host", args.Error);
        Assert.Null(args.Host);
    }

    [Fact]
    public void APasswordFollowedByAnotherOptionIsAMissingValueAndParsingStops()
    {
        var args = CommandLineArgs.Parse(["-password", "-record"]);

        Assert.Equal("Missing value for command-line option: -password", args.Error);
        Assert.Null(args.Password);
        Assert.False(args.Record);
    }

    [Fact]
    public void ADashedValueThatIsNoOptionIsTaken()
    {
        var args = CommandLineArgs.Parse(["-password", "-secret-"]);

        Assert.Null(args.Error);
        Assert.Equal("-secret-", args.Password);
    }

    [Fact]
    public void AnUnknownOptionIsAnErrorAndParsingStops()
    {
        var args = CommandLineArgs.Parse(["-bogus", "-host", "h"]);

        Assert.Equal("Unknown command-line option: -bogus", args.Error);
        Assert.Null(args.Host);
    }

    [Fact]
    public void LogsIsTakenOnlyWithTheLogsFeature()
    {
        var with = CommandLineArgs.Parse(["-logs", @"C:\temp\mucka.log"], CommandLineFeatures.Logs);
        Assert.Null(with.Error);
        Assert.Equal(@"C:\temp\mucka.log", with.LogPath);

        var without = CommandLineArgs.Parse(["-logs", "mucka.log"], CommandLineFeatures.Import);
        Assert.Equal("Unknown command-line option: -logs", without.Error);
        Assert.Null(without.LogPath);
    }

    [Fact]
    public void ImportIsTakenOnlyWithTheImportFeature()
    {
        var with = CommandLineArgs.Parse(["-import", "export.mucka"], CommandLineFeatures.Import);
        Assert.Null(with.Error);
        Assert.Equal("export.mucka", with.ImportPath);
        Assert.False(with.HasDirectConnectOptions);

        var without = CommandLineArgs.Parse(["-import", "export.mucka"], CommandLineFeatures.Logs);
        Assert.Equal("Unknown command-line option: -import", without.Error);
        Assert.Null(without.ImportPath);
    }

    [Fact]
    public void AGatedOptionIsAValueWhereItsFeatureIsOff()
    {
        Assert.Equal("-logs", CommandLineArgs.Parse(["-host", "-logs"]).Host);

        var gated = CommandLineArgs.Parse(["-host", "-logs"], CommandLineFeatures.Logs);
        Assert.Equal("Missing value for command-line option: -host", gated.Error);
        Assert.Null(gated.Host);
    }

    [Fact]
    public void BothFeaturesTogether()
    {
        var args = CommandLineArgs.Parse(["-import", "e.mucka", "-logs", "l.txt"],
            CommandLineFeatures.Logs | CommandLineFeatures.Import);

        Assert.Null(args.Error);
        Assert.Equal("e.mucka", args.ImportPath);
        Assert.Equal("l.txt", args.LogPath);
    }
}
