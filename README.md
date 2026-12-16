# twitch-chat-lurker

A minimal .NET console app that authenticates with Twitch, joins one channel's chat, stays connected, and reconnects when disconnected. It does not read, log, or send chat messages.

## Twitch application setup

1. Register an application in the [Twitch Developer Console](https://dev.twitch.tv/console/apps).
   - Use any redirect URL such as `http://localhost` (Device Code flow does not use it).
   - Set **Client Type** to **Public**. The app does not use a client secret.
2. Copy the application's **Client ID**.

The app requests only the `chat:read` scope.

## Configuration

| Variable | Required | Description |
| --- | --- | --- |
| `TWITCH_CLIENT_ID` | Yes | Client ID of your Twitch application. |
| `TWITCH_CHANNEL` | No | Channel login to join. Defaults to the authenticated account's own channel. |
| `TWITCH_AUTH_FILE` | No | Where the Twitch tokens are stored. Defaults to `%LOCALAPPDATA%\twitch-chat-lurker\token.json` on Windows and `~/.local/share/twitch-chat-lurker/token.json` on Linux. The Docker image sets `/data/token.json`. |

## Run in Docker

Authentication uses Twitch's Device Code flow, so the container needs no browser, no inbound ports, and no OAuth callback. Twitch sends an activation URL and code to the container's logs; you open the URL in a browser on any device and approve access. The container keeps polling Twitch and connects automatically once you approve.

```bash
docker build -t twitch-chat-lurker .

docker run -d --name twitch-chat-lurker --restart unless-stopped \
  -e TWITCH_CLIENT_ID=your_client_id \
  -e TWITCH_CHANNEL=somechannel \
  -v twitch-chat-lurker-data:/data \
  twitch-chat-lurker

docker logs -f twitch-chat-lurker
```

On first start the logs show:

```text
==================== Twitch authorization required ====================
 1. Open this URL in a browser: https://www.twitch.tv/activate?...
 2. Enter this code:           ABCD-EFGH
 Waiting for authorization...
=======================================================================
```

Open the URL, enter the code (the URL may already include it), and approve the request. The logs then continue with:

```text
... INFO Authorized with Twitch as <your_login>.
... INFO Connected to Twitch chat; authenticating...
... INFO Authenticated with Twitch chat as <your_login>.
... INFO Joined #somechannel.
```

`TWITCH_CHANNEL` is optional in Docker too; without it the app joins the authenticated account's channel.

### Container notes

- **Token persistence:** Tokens are stored at `/data/token.json` inside the image. The named volume `twitch-chat-lurker-data` keeps them across container restarts and recreations, so authorization is only needed once (until Twitch invalidates or expires the refresh token, for example after 30 days of inactivity).
- **Re-authorization:** If Twitch later requires authorization again, a fresh URL and code appear in `docker logs`. No rebuild or container recreation is needed.
- **Permissions:** The container runs as the non-root `app` user (UID 1654), and `/data` is owned by that user. Use the named volume as shown above; if you use a host bind mount instead, make sure UID 1654 can write to it.
- **Network:** The container only needs outbound HTTPS/WSS access to `id.twitch.tv` and `irc-ws.chat.twitch.tv`.

## Run locally

Requires the .NET 10 SDK.

```powershell
$env:TWITCH_CLIENT_ID = "your_client_id"
$env:TWITCH_CHANNEL = "somechannel"   # optional
dotnet run
```

On the first run, open the URL printed in the terminal and enter the code. Tokens are saved to the default auth file shown above.

## Behavior

- Authenticates with Twitch using the Device Code grant flow and `chat:read`.
- Refreshes the access token when needed and saves the rotated refresh token atomically.
- Validates the token at startup, before each connection, and hourly while connected, as Twitch requires.
- Connects to `wss://irc-ws.chat.twitch.tv:443`, authenticates, joins one channel, and answers Twitch's IRC `PING` keepalives. Other chat traffic is ignored.
- Reconnects on server-requested `RECONNECT`, WebSocket close, network failure, and token refresh, using exponential backoff from 1 to 60 seconds.
- On a rejected chat login, refreshes the token or starts a new Device Code authorization.
- Exits with a non-zero code for configuration errors and terminal authorization failures.
