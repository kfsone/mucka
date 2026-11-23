using MudSharp.Models;

namespace Mucka.Commands;

/// <summary>What <see cref="MudLoginHandler"/> needs of a connection: the lines and the game-mode
/// entry it reacts to, and the two ways it answers.</summary>
public interface ILoginChannel
{
    /// <summary>Every line the server sends, prompts included as partial lines.</summary>
    event Action<StyledLine>? LineReady;

    /// <summary>Game mode has been entered: the login is over.</summary>
    event Action? GameModeEntered;

    /// <summary>Sends <paramref name="line"/> and a line ending.</summary>
    void SendLine(string line);

    /// <summary>Sends the client-mode entry interrupt (<c>ClientModeEntry.Bytes</c>).</summary>
    void SendClientModeEntry();
}

/// <summary>
/// Handles MUD2 application-layer auto-login by scanning partial lines for known prompts
/// and sending the stored credentials. Stops answering when game mode is entered and detaches
/// from the channel; <see cref="Reset"/> attaches again and starts the sequence over, for a
/// reconnect on the same connection.
/// </summary>
/// <remarks>
/// Login sequence (WONT NEW_ENVIRON - shell login prompt IS presented):
///   1. "login:"    -> send "mud"                   (Linux shell login)
///   2. "account id"-> send account ID              (MUD2 application)
///   3. "password"  -> send password                (MUD2 application)
///   4. "Option"    -> ILoginChannel.SendClientModeEntry: ESC-[ ESC Ctrl-F ESC-N /F+ ESC-]
///                     (client/server mode entry, normal mode and local formatting, inside one
///                     command interrupt)
/// The account ID and the password are each sent once per sequence, so a refused login is not
/// repeated with the same credentials.
/// </remarks>
public sealed class MudLoginHandler
{
    private readonly ILoginChannel _conn;
    private readonly string _loginName;
    private readonly string _accountId;
    private readonly string _password;

    private bool _active = true;
    private bool _accountSent;
    private bool _passwordSent;
    private bool _clientModeSent;

    public MudLoginHandler(ILoginChannel conn, string loginName, string accountId, string password)
    {
        _conn = conn;
        _loginName = loginName;
        _accountId = accountId;
        _password = password;

        Attach();
    }

    /// <summary>Re-arm for a reconnect on the same connection.</summary>
    public void Reset()
    {
        // Detached first: the handler detaches itself on game mode, and an attach on top of a live
        // subscription would answer every prompt twice.
        Detach();
        Attach();
        _active = true;
        _accountSent = false;
        _passwordSent = false;
        _clientModeSent = false;
    }

    /// <summary>Unsubscribe events. Call before disposing the connection.</summary>
    public void Detach()
    {
        _conn.LineReady      -= OnLineReady;
        _conn.GameModeEntered -= OnGameModeEntered;
    }

    private void Attach()
    {
        _conn.LineReady      += OnLineReady;
        _conn.GameModeEntered += OnGameModeEntered;
    }

    private void OnLineReady(StyledLine line)
    {
        if (!_active || !line.IsPartial)
            return;

        var text = line.PlainText;

        // 1. Shell login prompt - send the configured login name
        if (text.Contains("login:", StringComparison.OrdinalIgnoreCase))
        {
            _conn.SendLine(_loginName);
            return;
        }

        // 2. MUD2 account prompt
        if (!_accountSent && text.Contains("account id", StringComparison.OrdinalIgnoreCase))
        {
            _accountSent = true;
            _conn.SendLine(_accountId);
            return;
        }

        // 3. MUD2 password prompt
        if (!_passwordSent && text.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            _passwordSent = true;
            _conn.SendLine(_password);
            return;
        }

        // 4. Game selection menu - send client-mode entry once
        if (!_clientModeSent && text.Contains("Option", StringComparison.Ordinal))
        {
            _clientModeSent = true;
            _conn.SendClientModeEntry();
        }
    }

    private void OnGameModeEntered()
    {
        _active = false;
        Detach();
    }
}
