namespace TwitchChatLurker;

internal sealed record AppConfig(string ClientId, string? Channel, string TokenPath)
{
    public static AppConfig FromEnvironment()
    {
        var clientId = Environment.GetEnvironmentVariable("TWITCH_CLIENT_ID")?.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            throw new ConfigurationException(
                "TWITCH_CLIENT_ID is required. Set it to the Client ID of a Twitch application registered with the Public client type.");
        }

        var channel = NormalizeChannel(Environment.GetEnvironmentVariable("TWITCH_CHANNEL"));

        var tokenPath = Environment.GetEnvironmentVariable("TWITCH_AUTH_FILE")?.Trim();
        if (string.IsNullOrEmpty(tokenPath))
        {
            var dataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(dataDirectory))
            {
                dataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".local",
                    "share");
            }

            tokenPath = Path.Combine(dataDirectory, "twitch-chat-lurker", "token.json");
        }

        return new AppConfig(clientId, channel, Path.GetFullPath(tokenPath));
    }

    private static string? NormalizeChannel(string? value)
    {
        var channel = value?.Trim().TrimStart('#').ToLowerInvariant();
        if (string.IsNullOrEmpty(channel))
        {
            return null;
        }

        if (channel.Length > 25 || channel.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
        {
            throw new ConfigurationException(
                "TWITCH_CHANNEL must be a Twitch channel login containing only letters, digits, and underscores.");
        }

        return channel;
    }
}

internal sealed class ConfigurationException(string message) : Exception(message);
