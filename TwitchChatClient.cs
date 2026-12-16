using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;

namespace TwitchChatLurker;

internal sealed class TwitchChatClient(
    TwitchAuth auth,
    string? configuredChannel,
    Uri? chatUri = null,
    TimeSpan? validationInterval = null)
{
    private static readonly Uri DefaultChatUri = new("wss://irc-ws.chat.twitch.tv:443");
    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly TwitchAuth _auth = auth;
    private readonly Uri _chatUri = chatUri ?? DefaultChatUri;
    private readonly TimeSpan _validationInterval = validationInterval ?? TimeSpan.FromHours(1);
    private string? _channel = configuredChannel;

    public async Task RunAsync(CancellationToken ct)
    {
        var reconnectDelay = InitialReconnectDelay;

        while (!ct.IsCancellationRequested)
        {
            var reconnectImmediately = false;

            try
            {
                var token = await _auth.EnsureAuthenticatedAsync(ct);
                var channel = _channel ??= token.Login;

                var result = await RunConnectionAsync(token, channel, ct);
                if (result.Joined)
                {
                    reconnectDelay = InitialReconnectDelay;
                }

                switch (result.Reason)
                {
                    case SessionEnd.ReconnectRequested:
                        Log.Info("Twitch requested a reconnect.");
                        reconnectImmediately = true;
                        break;

                    case SessionEnd.TokenChanged:
                        reconnectImmediately = true;
                        break;

                    case SessionEnd.AuthenticationRejected:
                        Log.Warn("Twitch rejected the chat login; refreshing authorization.");
                        await _auth.RejectTokenAsync(token, ct);
                        reconnectImmediately = true;
                        break;

                    default:
                        Log.Warn("Disconnected from Twitch chat.");
                        break;
                }
            }
            catch (TwitchAuthException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"Twitch chat connection failed: {ex.Message}");
            }

            if (reconnectImmediately)
            {
                continue;
            }

            try
            {
                Log.Info($"Reconnecting in {reconnectDelay.TotalSeconds:0} seconds...");
                await Task.Delay(reconnectDelay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            reconnectDelay = TimeSpan.FromSeconds(
                Math.Min(reconnectDelay.TotalSeconds * 2, MaxReconnectDelay.TotalSeconds));
        }
    }

    private async Task<ConnectionResult> RunConnectionAsync(TwitchToken token, string channel, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(ConnectTimeout);
            try
            {
                await socket.ConnectAsync(_chatUri, connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out connecting to Twitch chat after {ConnectTimeout.TotalSeconds:0} seconds.");
            }
        }

        Log.Info("Connected to Twitch chat; authenticating...");
        await SendLineAsync(socket, "CAP REQ :twitch.tv/commands", ct);
        await SendLineAsync(socket, $"PASS oauth:{token.AccessToken}", ct);
        await SendLineAsync(socket, $"NICK {token.Login}", ct);

        var joined = false;
        Task<SessionEnd>? receiveTask = null;

        using var validationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            receiveTask = ReceiveLoopAsync(socket, channel, token.Login, () => joined = true, ct);

            while (true)
            {
                var validationDelay = Task.Delay(_validationInterval, validationCts.Token);
                var completed = await Task.WhenAny(receiveTask, validationDelay);
                ct.ThrowIfCancellationRequested();

                if (completed == receiveTask)
                {
                    return new ConnectionResult(await receiveTask, joined);
                }

                // Twitch requires long-running OAuth sessions to validate the token hourly.
                // If validation refreshes the token, reconnect using the new one.
                var currentToken = await _auth.EnsureAuthenticatedAsync(ct);
                if (currentToken.AccessToken != token.AccessToken)
                {
                    Log.Info("Twitch access token refreshed; reconnecting with the new token.");
                    return new ConnectionResult(SessionEnd.TokenChanged, joined);
                }
            }
        }
        finally
        {
            validationCts.Cancel();
            socket.Abort();

            if (receiveTask is not null)
            {
                try
                {
                    await receiveTask;
                }
                catch (Exception)
                {
                    // The receive loop's failure is either already propagating or irrelevant after abort.
                }
            }
        }
    }

    private static async Task<SessionEnd> ReceiveLoopAsync(
        ClientWebSocket socket,
        string channel,
        string login,
        Action onJoined,
        CancellationToken ct)
    {
        var buffer = new byte[4096];
        var lineBytes = new List<byte>(512);
        var expectedChannel = "#" + channel;
        var sentJoin = false;

        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return SessionEnd.Disconnected;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            for (var i = 0; i < result.Count; i++)
            {
                var value = buffer[i];
                if (value != (byte)'\n')
                {
                    lineBytes.Add(value);
                    continue;
                }

                var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(lineBytes)).TrimEnd('\r');
                lineBytes.Clear();
                if (line.Length == 0)
                {
                    continue;
                }

                var message = IrcMessage.Parse(line);
                switch (message.Command)
                {
                    case "PING":
                        await SendLineAsync(socket, "PONG " + message.Parameters, ct);
                        break;

                    case "001":
                        if (!sentJoin)
                        {
                            sentJoin = true;
                            Log.Info($"Authenticated with Twitch chat as {login}.");
                            await SendLineAsync(socket, "JOIN " + expectedChannel, ct);
                        }

                        break;

                    case "JOIN":
                        if (string.Equals(message.Parameters.Trim(), expectedChannel, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Info($"Joined {expectedChannel}.");
                            onJoined();
                        }

                        break;

                    case "NOTICE":
                        var notice = message.Trailing;
                        if (IsAuthenticationFailure(notice))
                        {
                            Log.Warn($"Twitch chat authentication failed: {notice}");
                            return SessionEnd.AuthenticationRejected;
                        }

                        Log.Warn($"Twitch notice: {notice}");
                        break;

                    case "RECONNECT":
                        return SessionEnd.ReconnectRequested;
                }
            }
        }
    }

    private static async Task SendLineAsync(ClientWebSocket socket, string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static bool IsAuthenticationFailure(string notice)
    {
        return notice.Contains("authentication failed", StringComparison.OrdinalIgnoreCase)
            || notice.Contains("login unsuccessful", StringComparison.OrdinalIgnoreCase)
            || notice.Contains("improperly formatted auth", StringComparison.OrdinalIgnoreCase)
            || notice.Contains("error logging in", StringComparison.OrdinalIgnoreCase);
    }

    private enum SessionEnd
    {
        Disconnected,
        ReconnectRequested,
        AuthenticationRejected,
        TokenChanged,
    }

    private readonly record struct ConnectionResult(SessionEnd Reason, bool Joined);

    private readonly record struct IrcMessage(string Command, string Parameters)
    {
        public string Trailing
        {
            get
            {
                if (Parameters.StartsWith(':'))
                {
                    return Parameters[1..];
                }

                var separator = Parameters.IndexOf(" :", StringComparison.Ordinal);
                return separator < 0 ? Parameters : Parameters[(separator + 2)..];
            }
        }

        public static IrcMessage Parse(string line)
        {
            var rest = line;

            if (rest.StartsWith('@'))
            {
                var space = rest.IndexOf(' ');
                if (space < 0)
                {
                    return new IrcMessage(string.Empty, string.Empty);
                }

                rest = rest[(space + 1)..];
            }

            if (rest.StartsWith(':'))
            {
                var space = rest.IndexOf(' ');
                if (space < 0)
                {
                    return new IrcMessage(string.Empty, string.Empty);
                }

                rest = rest[(space + 1)..];
            }

            var commandEnd = rest.IndexOf(' ');
            if (commandEnd < 0)
            {
                return new IrcMessage(rest.ToUpperInvariant(), string.Empty);
            }

            return new IrcMessage(
                rest[..commandEnd].ToUpperInvariant(),
                rest[(commandEnd + 1)..]);
        }
    }
}
