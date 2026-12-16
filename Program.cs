using TwitchChatLurker;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

try
{
    var config = AppConfig.FromEnvironment();

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("twitch-chat-lurker/1.0");

    var auth = new TwitchAuth(config.ClientId, config.TokenPath, http);
    var chat = new TwitchChatClient(auth, config.Channel);
    await chat.RunAsync(shutdown.Token);
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    // Normal shutdown on Ctrl+C.
}
catch (Exception ex) when (ex is ConfigurationException or TwitchAuthException)
{
    Log.Error(ex.Message);
    Environment.ExitCode = 1;
}
catch (Exception ex)
{
    Log.Error($"Unexpected error: {ex}");
    Environment.ExitCode = 1;
}
