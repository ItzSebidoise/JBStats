# JBStats

JBStats is an **early, community-built** CounterStrikeSharp plugin for collecting JailBreak player statistics in MySQL or MariaDB. It records play time, kills, rounds played as Simon, and optionally chat messages.

This is an alpha release. Test it on a private or staging server and back up your database before using it on a live server. It has not yet been verified across different CS2 servers or JBSimon versions.

## Features

- Creates four tables with the `fg2_` prefix: `fg2_players`, `fg2_stats`, `fg2_sessions`, and `fg2_chat`.
- Tracks play time using periodic checkpoints and saves the current session on disconnect or plugin unload.
- Counts player kills while excluding bots, world kills, and suicides.
- Counts Simon rounds using the player's in-game clan tag (default: `Simon`). The tag must be provided by your Simon plugin.
- Can optionally store public chat messages. Chat logging is **off by default**; team chat is excluded unless separately enabled.
- Performs database work on a background queue and retries failed operations.
- Can use standalone database settings or read the database settings from JBAdmin.

## Requirements

- CS2 dedicated server with CounterStrikeSharp installed.
- .NET 10 SDK to build from source.
- MySQL or MariaDB database. The database account needs permission to create and update the four `fg2_*` tables.
- A Simon plugin that sets the active Simon's clan tag, if you want Simon-round statistics.

## Build

From the folder containing `JBStats.csproj`, run:

```powershell
dotnet restore
dotnet publish -c Release -o .\publish
```

Install the files from `publish` into:

```text
csgo/addons/counterstrikesharp/plugins/JBStats/
```

Keep the DLL, its `.deps.json`, and dependency DLLs together in that folder. Restart the server or load the plugin using your usual CounterStrikeSharp process. The plugin generates `configs/plugins/JBStats/JBStats.json` on first load.

## Database configuration

Standalone database configuration is enabled by default. Edit the generated `JBStats.json` on the server:

```json
{
  "UseJBAdminDatabaseConfig": false,
  "DbHost": "127.0.0.1",
  "DbPort": 3306,
  "DbName": "your_database",
  "DbUser": "your_database_user",
  "DbPassword": "replace_with_your_password",
  "CheckpointSeconds": 60,
  "SimonClanTag": "Simon",
  "LogChat": false,
  "LogTeamChat": false
}
```

Keep database passwords on the server. Never commit a real `JBStats.json`, password, database dump, or player data to a public repository.

To reuse the database settings already in `configs/plugins/JBAdmin/JBAdmin.json`, change `UseJBAdminDatabaseConfig` to `true`. JBStats reads `DbHost`, `DbPort`, `DbName`, `DbUser`, and `DbPassword` from that file.

`CheckpointSeconds` is limited to 15–600 seconds. `LogTeamChat` only takes effect when `LogChat` is also `true`. If chat logging is enabled, tell players and follow the privacy rules that apply to your server.

## Tables

| Table | Contents |
| --- | --- |
| `fg2_players` | SteamID64 and most recently seen nickname |
| `fg2_stats` | Total play time, kills, and Simon rounds |
| `fg2_sessions` | Current and historical play-time session checkpoints |
| `fg2_chat` | Chat rows, only when chat logging is enabled |

SteamID64 values are identifiers. Treat the database as player data and restrict access to it.

## Known limitations

- Simon detection relies on the clan tag set by the installed Simon plugin. Integrations that use another role signal need an adapter or a code change.
- Database operations retry in order. A prolonged database outage can make the in-memory queue grow until the connection returns or the server stops.
- This alpha has not been tested with every CounterStrikeSharp, server, database, or Simon-plugin version.

## Contributing

Bug reports and small improvements are welcome. Please do not include passwords, server credentials, player chat, or database exports in issues.

## License

Licensed under the MIT License. See [LICENSE](LICENSE). CounterStrikeSharp's published license includes an exception permitting plugins that reference its published .NET packages to use the MIT License.
