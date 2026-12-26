using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace JBStats;

public sealed class JBStatsConfig : BasePluginConfig
{
    // Optional integration with configs/plugins/JBAdmin/JBAdmin.json.
    public bool UseJBAdminDatabaseConfig { get; set; } = false;
    public string DbHost { get; set; } = "localhost";
    public int DbPort { get; set; } = 3306;
    public string DbName { get; set; } = "jbstats";
    public string DbUser { get; set; } = "jbstats";
    public string DbPassword { get; set; } = "";
    public int CheckpointSeconds { get; set; } = 60;
    public string SimonClanTag { get; set; } = "Simon";
    public bool LogChat { get; set; } = false;
    public bool LogTeamChat { get; set; } = false;
}

public sealed class JBStats : BasePlugin, IPluginConfig<JBStatsConfig>
{
    public JBStatsConfig Config { get; set; } = new();
    public void OnConfigParsed(JBStatsConfig config) => Config = config;
    public override string ModuleName => "JB Stats";
    public override string ModuleVersion => "0.1.0-alpha";
    public override string ModuleAuthor => "FunGame";

    private DbQueue? _db;
    private readonly HashSet<ulong> _sessions = new();
    private readonly Dictionary<int, ulong> _slotIds = new();
    private ulong? _simonThisRound;
    private bool _unloading;

    public override void Load(bool hotReload)
    {
        _unloading = false;
        string connectionString;
        try { connectionString = BuildConnectionString(); }
        catch (Exception ex) { Logger.LogError(ex, "JBStats nenačetl DB konfiguraci."); return; }

        _db = new DbQueue(connectionString, Logger);
        _db.Enqueue("vytvoření schématu", CreateSchemaAsync);
        _db.Enqueue("ukončení relací po restartu", async (c, ct) =>
        {
            await using var cmd = new MySqlCommand("UPDATE fg2_sessions SET active=0 WHERE active=1", c);
            await cmd.ExecuteNonQueryAsync(ct);
        });
        RegisterEventHandler<EventPlayerConnectFull>((ev, _) => { StartSession(ev.Userid); return HookResult.Continue; });
        RegisterEventHandler<EventPlayerDisconnect>((ev, _) => { EndSession(ev.Userid); return HookResult.Continue; });
        RegisterEventHandler<EventPlayerDeath>((ev, _) => { CountKill(ev); return HookResult.Continue; });
        RegisterEventHandler<EventRoundStart>((_, _) =>
        {
            _simonThisRound = null;
            Server.NextFrame(CaptureRoundSimon);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundEnd>((_, _) => { CountSimonRound(); return HookResult.Continue; });
        if (Config.LogChat) RegisterListener<Listeners.OnPlayerChat>(OnPlayerChat);
        AddTimer(Math.Clamp(Config.CheckpointSeconds, 15, 600), CheckpointSessions, TimerFlags.REPEAT);
        foreach (var player in Utilities.GetPlayers()) StartSession(player);
    }

    public override void Unload(bool hotReload)
    {
        _unloading = true;
        foreach (ulong id in _sessions.ToArray()) CloseSession(id);
        _db?.Complete(); // fronta se vyprazdňuje mimo herní vlákno
    }

    private string BuildConnectionString()
    {
        string host = Config.DbHost, db = Config.DbName, user = Config.DbUser, password = Config.DbPassword;
        int port = Config.DbPort;
        if (Config.UseJBAdminDatabaseConfig)
        {
            string path = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "configs", "plugins", "JBAdmin", "JBAdmin.json"));
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            host = ReadString(root, "DbHost", host); db = ReadString(root, "DbName", db);
            user = ReadString(root, "DbUser", user); password = ReadString(root, "DbPassword", password);
            if (root.TryGetProperty("DbPort", out var p) && p.TryGetInt32(out int n)) port = n;
        }
        if (port < 1 || port > 65535)
            throw new InvalidOperationException("DbPort must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(db) || string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Set DbHost, DbName, DbUser and DbPassword in " +
                (Config.UseJBAdminDatabaseConfig ? "JBAdmin.json." : "JBStats.json."));
        return new MySqlConnectionStringBuilder { Server = host, Port = (uint)port, Database = db, UserID = user, Password = password,
            SslMode = MySqlSslMode.Preferred, AllowPublicKeyRetrieval = true, ConnectionTimeout = 5, CharacterSet = "utf8mb4", Pooling = true }.ConnectionString;
    }
    private static string ReadString(JsonElement e, string key, string fallback) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static async Task CreateSchemaAsync(MySqlConnection c, CancellationToken ct)
    {
        string[] ddl =
        [
            "CREATE TABLE IF NOT EXISTS `fg2_players` (`steamid64` BIGINT UNSIGNED NOT NULL, `last_nick` VARCHAR(64) NOT NULL DEFAULT '', `updated_at` INT UNSIGNED NOT NULL DEFAULT 0, PRIMARY KEY (`steamid64`)) ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4",
            "CREATE TABLE IF NOT EXISTS `fg2_stats` (`steamid64` BIGINT UNSIGNED NOT NULL, `played_seconds` BIGINT UNSIGNED NOT NULL DEFAULT 0, `kills` BIGINT UNSIGNED NOT NULL DEFAULT 0, `simon_rounds` BIGINT UNSIGNED NOT NULL DEFAULT 0, PRIMARY KEY (`steamid64`)) ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4",
            "CREATE TABLE IF NOT EXISTS `fg2_sessions` (`steamid64` BIGINT UNSIGNED NOT NULL, `session_token` CHAR(32) NOT NULL, `session_started` INT UNSIGNED NOT NULL, `last_checkpoint` INT UNSIGNED NOT NULL, `elapsed_seconds` BIGINT UNSIGNED NOT NULL DEFAULT 0, `active` TINYINT UNSIGNED NOT NULL DEFAULT 1, PRIMARY KEY (`steamid64`), UNIQUE KEY `uq_fg2_sessions_token` (`session_token`), KEY `idx_fg2_sessions_active` (`active`)) ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4",
            "CREATE TABLE IF NOT EXISTS `fg2_chat` (`id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT, `steamid64` BIGINT UNSIGNED NOT NULL, `nick` VARCHAR(64) NOT NULL, `message` VARCHAR(255) NOT NULL, `created_at` INT UNSIGNED NOT NULL, PRIMARY KEY (`id`), KEY `idx_fg2_chat_player_id` (`steamid64`, `id`)) ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4"
        ];
        foreach (string sql in ddl) { await using var cmd = new MySqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(ct); }
    }

    private void StartSession(CCSPlayerController? p)
    {
        if (_unloading || p is null || !p.IsValid || p.IsBot || p.IsHLTV || p.SteamID == 0 || !_sessions.Add(p.SteamID)) return;
        ulong id = p.SteamID; _slotIds[p.Slot] = id;
        string nick = Clip(p.PlayerName ?? "", 64), token = Guid.NewGuid().ToString("N"); uint now = Now();
        _db?.Enqueue($"start {id}", async (c, ct) =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            await using (var cmd = new MySqlCommand("INSERT INTO fg2_players (steamid64,last_nick,updated_at) VALUES (@id,@nick,@now) ON DUPLICATE KEY UPDATE last_nick=VALUES(last_nick),updated_at=VALUES(updated_at)", c, tx))
            { cmd.Parameters.AddWithValue("@id", id); cmd.Parameters.AddWithValue("@nick", nick); cmd.Parameters.AddWithValue("@now", now); await cmd.ExecuteNonQueryAsync(ct); }
            await using (var cmd = new MySqlCommand("INSERT INTO fg2_stats (steamid64) VALUES (@id) ON DUPLICATE KEY UPDATE steamid64=VALUES(steamid64)", c, tx))
            { cmd.Parameters.AddWithValue("@id", id); await cmd.ExecuteNonQueryAsync(ct); }
            await using (var cmd = new MySqlCommand("INSERT INTO fg2_sessions (steamid64,session_token,session_started,last_checkpoint,elapsed_seconds,active) VALUES (@id,@token,@now,@now,0,1) ON DUPLICATE KEY UPDATE session_token=VALUES(session_token),session_started=VALUES(session_started),last_checkpoint=VALUES(last_checkpoint),elapsed_seconds=0,active=1", c, tx))
            { cmd.Parameters.AddWithValue("@id", id); cmd.Parameters.AddWithValue("@token", token); cmd.Parameters.AddWithValue("@now", now); await cmd.ExecuteNonQueryAsync(ct); }
            await tx.CommitAsync(ct);
        });
    }
    private void EndSession(CCSPlayerController? p)
    {
        if (p is null) return;
        if (_slotIds.TryGetValue(p.Slot, out ulong id)) { _slotIds.Remove(p.Slot); CloseSession(id); }
        else if (p.SteamID != 0) CloseSession(p.SteamID);
    }
    private void CloseSession(ulong id) { if (_sessions.Remove(id)) Checkpoint(id, true); }
    private void CheckpointSessions() { if (!_unloading) foreach (ulong id in _sessions.ToArray()) Checkpoint(id, false); }

    private void Checkpoint(ulong id, bool close)
    {
        uint now = Now();
        _db?.Enqueue($"checkpoint {id}", async (c, ct) =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            string token; uint last;
            await using (var read = new MySqlCommand("SELECT session_token,last_checkpoint FROM fg2_sessions WHERE steamid64=@id AND active=1 FOR UPDATE", c, tx))
            {
                read.Parameters.AddWithValue("@id", id); await using var reader = await read.ExecuteReaderAsync(ct);
                // Disposing the transaction rolls it back after the reader is closed.
                if (!await reader.ReadAsync(ct)) return;
                token = reader.GetString(0); last = reader.GetUInt32(1);
            }
            ulong elapsed = now > last ? now - last : 0;
            await using (var update = new MySqlCommand("UPDATE fg2_sessions SET last_checkpoint=@now,elapsed_seconds=elapsed_seconds+@elapsed,active=@active WHERE steamid64=@id AND session_token=@token AND active=1", c, tx))
            { update.Parameters.AddWithValue("@now", now); update.Parameters.AddWithValue("@elapsed", elapsed); update.Parameters.AddWithValue("@active", close ? 0 : 1); update.Parameters.AddWithValue("@id", id); update.Parameters.AddWithValue("@token", token); await update.ExecuteNonQueryAsync(ct); }
            if (elapsed > 0) { await using var stats = new MySqlCommand("UPDATE fg2_stats SET played_seconds=played_seconds+@elapsed WHERE steamid64=@id", c, tx); stats.Parameters.AddWithValue("@elapsed", elapsed); stats.Parameters.AddWithValue("@id", id); await stats.ExecuteNonQueryAsync(ct); }
            await tx.CommitAsync(ct);
        });
    }

    private void CountKill(EventPlayerDeath ev)
    {
        var p = ev.Attacker;
        var victim = ev.Userid;
        if (p is null || !p.IsValid || p.IsBot || p.IsHLTV || p.SteamID == 0 ||
            victim is null || !victim.IsValid || victim.IsBot || victim.IsHLTV ||
            victim.SteamID == 0 || victim.SteamID == p.SteamID) return;
        ulong id = p.SteamID;
        _db?.Enqueue($"kill {id}", async (c, ct) => { await using var cmd = new MySqlCommand("UPDATE fg2_stats SET kills=kills+1 WHERE steamid64=@id", c); cmd.Parameters.AddWithValue("@id", id); await cmd.ExecuteNonQueryAsync(ct); });
    }
    private void OnPlayerChat(CCSPlayerController player, string message, bool teamChat)
    {
        if (!Config.LogChat || (teamChat && !Config.LogTeamChat)) return;
        if (!player.IsValid || player.IsBot || player.IsHLTV || player.SteamID == 0 || string.IsNullOrEmpty(message)) return;
        ulong id = player.SteamID; string nick = Clip(player.PlayerName ?? "", 64), body = Clip(message, 255); uint now = Now();
        _db?.Enqueue($"chat {id}", async (c, ct) => { await using var cmd = new MySqlCommand("INSERT INTO fg2_chat (steamid64,nick,message,created_at) VALUES (@id,@nick,@message,@now)", c); cmd.Parameters.AddWithValue("@id", id); cmd.Parameters.AddWithValue("@nick", nick); cmd.Parameters.AddWithValue("@message", body); cmd.Parameters.AddWithValue("@now", now); await cmd.ExecuteNonQueryAsync(ct); });
    }
    private void CaptureRoundSimon()
    {
        foreach (var p in Utilities.GetPlayers())
            if (p.IsValid && !p.IsBot && !p.IsHLTV && p.SteamID != 0 && string.Equals(p.Clan, Config.SimonClanTag, StringComparison.OrdinalIgnoreCase))
            { _simonThisRound = p.SteamID; return; }
    }
    private void CountSimonRound()
    {
        // JBSimon identifikuje roli skutečného Simona herním Clan tagem Simon, ne textem chatu.
        if (_simonThisRound is null)
            foreach (var p in Utilities.GetPlayers())
                if (p.IsValid && !p.IsBot && !p.IsHLTV && p.SteamID != 0 && string.Equals(p.Clan, Config.SimonClanTag, StringComparison.OrdinalIgnoreCase))
                { _simonThisRound = p.SteamID; break; }
        if (_simonThisRound is ulong id)
            _db?.Enqueue($"simon round {id}", async (c, ct) => { await using var cmd = new MySqlCommand("UPDATE fg2_stats SET simon_rounds=simon_rounds+1 WHERE steamid64=@id", c); cmd.Parameters.AddWithValue("@id", id); await cmd.ExecuteNonQueryAsync(ct); });
        _simonThisRound = null;
    }
    private static uint Now() => checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private static string Clip(string s, int max) { var b = new StringBuilder(); int i = 0; foreach (var r in s.EnumerateRunes()) { if (i++ == max) break; b.Append(r); } return b.ToString(); }
}

internal sealed class DbQueue
{
    private sealed record Job(string Name, Func<MySqlConnection,CancellationToken,Task> Run);
    private readonly string _cs; private readonly ILogger _log;
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _worker;
    public DbQueue(string cs, ILogger log) { _cs = cs; _log = log; _worker = Task.Run(Process); }
    public void Enqueue(string name, Func<MySqlConnection,CancellationToken,Task> run) { if (!_queue.Writer.TryWrite(new Job(name, run))) _log.LogError("DB queue closed; operation {Operation} lost", name); }
    public void Complete() => _queue.Writer.TryComplete();
    private async Task Process()
    {
        await foreach (var job in _queue.Reader.ReadAllAsync())
        {
            int attempt = 0;
            while (true)
            {
                try { await using var c = new MySqlConnection(_cs); await c.OpenAsync(); await job.Run(c, CancellationToken.None); break; }
                catch (Exception ex) { attempt++; if (attempt == 1 || attempt % 10 == 0) _log.LogError(ex, "DB operation {Operation} failed (attempt {Attempt}); retrying", job.Name, attempt); await Task.Delay(TimeSpan.FromSeconds(attempt switch { 1 => 2, 2 => 5, 3 => 10, _ => 30 })); }
            }
        }
    }
}
