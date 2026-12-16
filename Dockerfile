FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY TwitchChatLurker.csproj ./
RUN dotnet restore TwitchChatLurker.csproj

COPY . ./
RUN dotnet publish TwitchChatLurker.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app

COPY --from=build /app/publish ./

# Device-code tokens are written here. Own the directory so the non-root
# container user can persist tokens in a mounted volume.
RUN mkdir -p /data && chown "$APP_UID" /data
ENV TWITCH_AUTH_FILE=/data/token.json
VOLUME ["/data"]

USER $APP_UID
ENTRYPOINT ["dotnet", "TwitchChatLurker.dll"]
