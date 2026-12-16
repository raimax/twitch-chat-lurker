using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TwitchChatLurker;

internal sealed class TwitchAuth(string clientId, string tokenPath, HttpClient http)
{
    private const string DeviceEndpoint = "https://id.twitch.tv/oauth2/device";
    private const string TokenEndpoint = "https://id.twitch.tv/oauth2/token";
    private const string ValidateEndpoint = "https://id.twitch.tv/oauth2/validate";
    private const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    // Only reading chat is required, so no chat:edit scope is requested.
    private static readonly string[] RequiredScopes = ["chat:read"];
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private TwitchToken? _token;
    private bool _loaded;

    /// <summary>
    /// Returns a valid, validated token, refreshing or re-authorizing when needed.
    /// </summary>
    public async Task<TwitchToken> EnsureAuthenticatedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_loaded)
            {
                _loaded = true;
                _token = LoadToken();
            }

            if (_token is not null)
            {
                var validation = await ValidateAsync(_token.AccessToken, ct);
                if (validation is not null && HasRequiredScopes(validation.Scopes))
                {
                    _token = _token with { Login = validation.Login };
                    if (validation.ExpiresIn > RefreshMargin.TotalSeconds)
                    {
                        return _token;
                    }

                    Log.Info("Twitch access token expires soon; refreshing.");
                }
                else if (validation is not null)
                {
                    Log.Warn("Twitch token is missing the chat:read permission; re-authorizing.");
                    _token = null;
                }
                else
                {
                    Log.Info("Twitch access token is no longer valid; refreshing.");
                }
            }

            if (_token is not null)
            {
                var refreshed = await RefreshAsync(_token.RefreshToken, ct);
                if (refreshed is not null)
                {
                    _token = _token with
                    {
                        AccessToken = refreshed.AccessToken,
                        RefreshToken = refreshed.RefreshToken,
                    };
                    SaveToken(_token);
                    Log.Info("Twitch access token refreshed.");
                    return _token;
                }

                Log.Warn("Twitch refresh token is no longer valid; starting a new authorization.");
                _token = null;
            }

            _token = await AuthorizeWithDeviceCodeAsync(ct);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Called when Twitch chat rejects a token that /validate still considered valid.
    /// Forces a refresh (or a new device authorization) instead of retrying the same token.
    /// </summary>
    public async Task<TwitchToken> RejectTokenAsync(TwitchToken rejected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _token.AccessToken != rejected.AccessToken)
            {
                return _token;
            }

            if (_token is not null)
            {
                var refreshed = await RefreshAsync(_token.RefreshToken, ct);
                if (refreshed is not null)
                {
                    _token = _token with
                    {
                        AccessToken = refreshed.AccessToken,
                        RefreshToken = refreshed.RefreshToken,
                    };
                    SaveToken(_token);
                    Log.Info("Twitch access token refreshed.");
                    return _token;
                }

                Log.Warn("Twitch refresh token is no longer valid; starting a new authorization.");
                _token = null;
            }

            _token = await AuthorizeWithDeviceCodeAsync(ct);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TwitchToken> AuthorizeWithDeviceCodeAsync(CancellationToken ct)
    {
        var scopes = string.Join(' ', RequiredScopes);

        using var startResponse = await http.PostAsync(
            DeviceEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scopes"] = scopes,
            }),
            ct);
        var startBody = await startResponse.Content.ReadAsStringAsync(ct);

        if (startResponse.StatusCode == HttpStatusCode.TooManyRequests || (int)startResponse.StatusCode >= 500)
        {
            throw new TransientAuthException($"Twitch authorization is temporarily unavailable ({Describe(startResponse, startBody)}).");
        }

        if (!startResponse.IsSuccessStatusCode)
        {
            throw new TwitchAuthException(
                $"Could not start Twitch authorization ({Describe(startResponse, startBody)}). " +
                "Check that TWITCH_CLIENT_ID is a valid Client ID and that the Twitch application's client type is Public.");
        }

        DeviceCodeDto? device;
        try
        {
            device = JsonSerializer.Deserialize<DeviceCodeDto>(startBody, JsonOptions);
        }
        catch (JsonException)
        {
            device = null;
        }

        if (device is null ||
            string.IsNullOrWhiteSpace(device.DeviceCode) ||
            string.IsNullOrWhiteSpace(device.UserCode) ||
            string.IsNullOrWhiteSpace(device.VerificationUri))
        {
            throw new TransientAuthException("Twitch returned an unexpected device authorization response.");
        }

        Console.WriteLine();
        Console.WriteLine("==================== Twitch authorization required ====================");
        Console.WriteLine($" 1. Open this URL in a browser: {device.VerificationUri}");
        Console.WriteLine($" 2. Enter this code:           {device.UserCode}");
        Console.WriteLine(" Waiting for authorization...");
        Console.WriteLine("=======================================================================");
        Console.WriteLine();

        var interval = TimeSpan.FromSeconds(device.Interval > 0 ? device.Interval : 5);
        var expiresIn = device.ExpiresIn > 0 ? device.ExpiresIn : 1800;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(interval, ct);

            using var pollResponse = await http.PostAsync(
                TokenEndpoint,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["scopes"] = scopes,
                    ["device_code"] = device.DeviceCode,
                    ["grant_type"] = DeviceCodeGrantType,
                }),
                ct);
            var pollBody = await pollResponse.Content.ReadAsStringAsync(ct);

            if (pollResponse.IsSuccessStatusCode)
            {
                var parsed = ParseTokenResponse(pollBody, fallbackRefreshToken: null);
                if (parsed is null)
                {
                    throw new TransientAuthException("Twitch returned an unexpected token response.");
                }

                var validation = await ValidateAsync(parsed.AccessToken, ct);
                if (validation is null || !HasRequiredScopes(validation.Scopes))
                {
                    throw new TwitchAuthException(
                        "Twitch authorized the app, but the token does not include the required chat:read permission. " +
                        "Check that the Twitch application is registered as a Public client.");
                }

                var token = new TwitchToken
                {
                    ClientId = clientId,
                    Login = validation.Login,
                    AccessToken = parsed.AccessToken,
                    RefreshToken = parsed.RefreshToken,
                };
                SaveToken(token);
                Log.Info($"Authorized with Twitch as {token.Login}.");
                return token;
            }

            if (pollResponse.StatusCode == HttpStatusCode.TooManyRequests || (int)pollResponse.StatusCode >= 500)
            {
                throw new TransientAuthException($"Twitch authorization temporarily failed ({Describe(pollResponse, pollBody)}).");
            }

            var message = GetErrorMessage(pollBody, pollResponse);
            if (message.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (message.Contains("slow_down", StringComparison.OrdinalIgnoreCase))
            {
                interval += TimeSpan.FromSeconds(5);
                continue;
            }

            if (message.Contains("access_denied", StringComparison.OrdinalIgnoreCase))
            {
                throw new TwitchAuthException("Twitch authorization was denied.");
            }

            if (message.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("invalid device code", StringComparison.OrdinalIgnoreCase))
            {
                throw new TwitchAuthException("The Twitch authorization code expired. Restart the app to get a new code.");
            }

            throw new TwitchAuthException($"Twitch authorization failed ({Describe(pollResponse, pollBody)}).");
        }

        throw new TwitchAuthException("Timed out waiting for Twitch authorization. Restart the app to get a new code.");
    }

    private async Task<ValidationInfo?> ValidateAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ValidateEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", accessToken);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new TransientAuthException($"Twitch token validation failed ({Describe(response, body)}).");
        }

        ValidationDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ValidationDto>(body, JsonOptions);
        }
        catch (JsonException)
        {
            throw new TransientAuthException("Twitch returned an unexpected token validation response.");
        }

        if (dto is null ||
            string.IsNullOrWhiteSpace(dto.Login) ||
            dto.Scopes is null ||
            !string.Equals(dto.ClientId, clientId, StringComparison.Ordinal))
        {
            return null;
        }

        return new ValidationInfo(dto.Login.Trim().ToLowerInvariant(), dto.ExpiresIn, dto.Scopes);
    }

    private async Task<TokenResponse?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }),
            ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.IsSuccessStatusCode)
        {
            return ParseTokenResponse(body, refreshToken)
                ?? throw new TransientAuthException("Twitch returned an unexpected token refresh response.");
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Log.Warn($"Twitch token refresh failed: {GetErrorMessage(body, response)}");
            return null;
        }

        throw new TransientAuthException($"Twitch token refresh failed ({Describe(response, body)}).");
    }

    private static TokenResponse? ParseTokenResponse(string body, string? fallbackRefreshToken)
    {
        TokenResponseDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<TokenResponseDto>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (dto is null || string.IsNullOrWhiteSpace(dto.AccessToken))
        {
            return null;
        }

        var refreshToken = string.IsNullOrWhiteSpace(dto.RefreshToken) ? fallbackRefreshToken : dto.RefreshToken;
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        return new TokenResponse(dto.AccessToken, refreshToken);
    }

    private TwitchToken? LoadToken()
    {
        if (!File.Exists(tokenPath))
        {
            return null;
        }

        try
        {
            var token = JsonSerializer.Deserialize<TwitchToken>(File.ReadAllText(tokenPath), JsonOptions);
            if (token is null ||
                !string.Equals(token.ClientId, clientId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(token.Login) ||
                string.IsNullOrWhiteSpace(token.AccessToken) ||
                string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                Log.Warn($"Ignoring unusable token file '{tokenPath}'; a new Twitch authorization is required.");
                return null;
            }

            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"Could not read token file '{tokenPath}': {ex.Message}");
            return null;
        }
    }

    private void SaveToken(TwitchToken token)
    {
        var tempPath = $"{tokenPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = Path.GetDirectoryName(tokenPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tempPath, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(JsonSerializer.Serialize(token, JsonOptions));
            }

            File.Move(tempPath, tokenPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception)
            {
                // Best-effort cleanup only.
            }

            throw new TwitchAuthException($"Could not save the Twitch token to '{tokenPath}': {ex.Message}");
        }
    }

    private static bool HasRequiredScopes(string[] scopes) => RequiredScopes.All(scopes.Contains);

    private static string GetErrorMessage(string body, HttpResponseMessage response)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(message.GetString()))
            {
                return message.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Fall through to a plain-text description.
        }

        var fallback = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body.Trim();
        if (string.IsNullOrEmpty(fallback))
        {
            return response.StatusCode.ToString();
        }

        return fallback.Length <= 200 ? fallback : fallback[..200];
    }

    private static string Describe(HttpResponseMessage response, string body) =>
        $"HTTP {(int)response.StatusCode}: {GetErrorMessage(body, response)}";

    private sealed record ValidationInfo(string Login, long ExpiresIn, string[] Scopes);

    private sealed record TokenResponse(string AccessToken, string RefreshToken);

    private sealed class TokenResponseDto
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }
    }

    private sealed class DeviceCodeDto
    {
        [JsonPropertyName("device_code")]
        public string? DeviceCode { get; set; }

        [JsonPropertyName("user_code")]
        public string? UserCode { get; set; }

        [JsonPropertyName("verification_uri")]
        public string? VerificationUri { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }
    }

    private sealed class ValidationDto
    {
        [JsonPropertyName("client_id")]
        public string? ClientId { get; set; }

        [JsonPropertyName("login")]
        public string? Login { get; set; }

        [JsonPropertyName("scopes")]
        public string[]? Scopes { get; set; }

        [JsonPropertyName("expires_in")]
        public long ExpiresIn { get; set; }
    }
}

internal sealed record TwitchToken
{
    public required string ClientId { get; init; }

    public required string Login { get; init; }

    public required string AccessToken { get; init; }

    public required string RefreshToken { get; init; }
}

internal sealed class TwitchAuthException(string message) : Exception(message);

internal sealed class TransientAuthException(string message) : Exception(message);
