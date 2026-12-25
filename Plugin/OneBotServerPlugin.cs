using ShiroBot.SDK.Config;
using ShiroBot.Plugin.OneBotServer.Bridges;
using ShiroBot.Plugin.OneBotServer.Configuration;
using System.Text.Json;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.OneBotServer.Plugin;

[BotPlugin(
    "OneBotServer",
    Name = "OneBot Server",
    Version = "0.2.15",
    Author = "ShirokaProject",
    Category = PluginCategory.Utility,
    Description = "Exposes ShiroBot QQ events and actions through the OneBot v11 protocol.",
    GithubRepo = "ShirokaProject/ShiroBot.Plugin.OneBotServer",
    IsPluginSingleFile = true,
    SharedAssemblies = "ShiroBot.Model.QQ")]
public sealed class OneBotServerPlugin : PluginBase<OneBotServerConfig>
{
    private OneBotServerConfig _config = new();
    private OneBotServerService? _service;
    private readonly CancellationTokenSource _unloading = new();
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private string _configurationFingerprint = string.Empty;

    protected override void ConfigureRoutes() => Events.Map<BotEvent>(PublishEventAsync);

    protected override async Task LoadAsync()
    {
        RemoveObsoleteRelayLimits(Context.Config.ConfigPath);
        _config = MigrateLegacyStoragePath(Settings);
        _config = MigrateLegacyReverseWebSocketUrls(Context.Config.ConfigPath, _config);
        Context.Config.Save(_config);
        _configurationFingerprint = Fingerprint(_config);
        _service = new OneBotServerService(new OneBotMultiInstanceRuntime(Context, Context.PluginDirectory), _config);
        await _service.StartAsync().ConfigureAwait(false);
        BotLog.Info("OneBot Server plugin loaded.");
    }

    protected override async Task OnUnloadAsync()
    {
        await _unloading.CancelAsync().ConfigureAwait(false);
        await _configurationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_service is not null) await _service.DisposeAsync().ConfigureAwait(false);
        }
        finally { _configurationGate.Release(); }
        BotLog.Info("OneBot Server plugin unloaded.");
    }

    private Task PublishEventAsync(BotEvent evt) => _service?.PublishAsync(evt) ?? Task.CompletedTask;

    protected override async Task OnConfigChangedAsync(
        OneBotServerConfig previous, OneBotServerConfig current, CancellationToken cancellationToken)
    {
        await _configurationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _unloading.Token.ThrowIfCancellationRequested();
            var migrated = MigrateLegacyStoragePath(current);
            migrated = MigrateLegacyReverseWebSocketUrls(Context.Config.ConfigPath, migrated);
            var migratedChanged = !ReferenceEquals(migrated, current);
            var fingerprint = Fingerprint(migrated);
            if (string.Equals(fingerprint, _configurationFingerprint, StringComparison.Ordinal))
            {
                if (migratedChanged) Context.Config.Save(migrated);
                return;
            }
            if (_service is null) throw new InvalidOperationException("OneBot service is not running.");
            await _service.ReconfigureAsync(migrated).ConfigureAwait(false);
            _config = migrated;
            _configurationFingerprint = fingerprint;
            if (migratedChanged) Context.Config.Save(migrated);
            BotLog.Info($"OneBot Server configuration reloaded for {migrated.Instances.Count} configured instance(s).");
        }
        finally { _configurationGate.Release(); }
    }

    private static string Fingerprint(OneBotServerConfig config) => JsonSerializer.Serialize(config);

    internal static OneBotServerConfig MigrateLegacyStoragePath(OneBotServerConfig config)
    {
        var path = config.Storage.MessageIdRegistryPath;
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return config;

        var migratedPath = Path.ChangeExtension(path, ".sqlite3");
        BotLog.Info($"OneBot Server migrated storage.message_id_registry_path from '{path}' to '{migratedPath}'.");
        return config with { Storage = config.Storage with { MessageIdRegistryPath = migratedPath } };
    }

    private static void RemoveObsoleteRelayLimits(string configPath)
    {
        if (!File.Exists(configPath)) return;

        var lines = File.ReadAllLines(configPath);
        var filtered = lines.Where(line =>
        {
            var value = line.TrimStart();
            return !value.StartsWith("max_request_body_bytes", StringComparison.OrdinalIgnoreCase) &&
                   !value.StartsWith("max_web_socket_message_bytes", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (filtered.Length == lines.Length) return;

        var temporaryPath = configPath + ".migrate-" + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temporaryPath, filtered);
        File.Move(temporaryPath, configPath, overwrite: true);
        BotLog.Info("OneBot Server removed obsolete HTTP/WebSocket size limit settings; relay payloads are now passed through without a plugin-side size limit.");
    }

    internal static OneBotServerConfig MigrateLegacyReverseWebSocketUrls(string configPath, OneBotServerConfig config)
    {
        if (!File.Exists(configPath)) return config;

        var lines = File.ReadAllLines(configPath);
        var filtered = new List<string>(lines.Length);
        var inReverseSection = false;
        var removedAny = false;
        string? legacyUrl = null;
        string? legacyUniversalUrl = null;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                var header = StripInlineComment(trimmed);
                inReverseSection = string.Equals(header, "[reverse_web_socket]", StringComparison.OrdinalIgnoreCase);
                filtered.Add(line);
                continue;
            }

            if (inReverseSection && !trimmed.StartsWith('#') && TrySplitKeyValue(trimmed, out var key, out var rawValue))
            {
                if (key.Equals("url", StringComparison.OrdinalIgnoreCase))
                {
                    legacyUrl = TryParseTomlStringValue(rawValue);
                    removedAny = true;
                    continue;
                }
                if (key.Equals("universal_url", StringComparison.OrdinalIgnoreCase))
                {
                    legacyUniversalUrl = TryParseTomlStringValue(rawValue);
                    removedAny = true;
                    continue;
                }
            }

            filtered.Add(line);
        }

        if (!removedAny) return config;

        var temporaryPath = configPath + ".migrate-" + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temporaryPath, filtered);
        File.Move(temporaryPath, configPath, overwrite: true);

        var primaryLegacy = !string.IsNullOrWhiteSpace(legacyUniversalUrl) ? legacyUniversalUrl : legacyUrl;
        if (string.IsNullOrWhiteSpace(primaryLegacy))
        {
            BotLog.Info("OneBot Server removed obsolete reverse_web_socket.url/universal_url settings.");
            return config;
        }

        var normalized = primaryLegacy.Trim();
        var existing = config.ReverseWebSocket.UniversalUrls ?? [];
        if (existing.Any(item => string.Equals(item?.Trim(), normalized, StringComparison.Ordinal)))
        {
            BotLog.Info("OneBot Server removed obsolete reverse_web_socket.url/universal_url settings.");
            return config;
        }

        var merged = new List<string>(existing.Count + 1) { normalized };
        foreach (var item in existing)
        {
            if (!string.IsNullOrWhiteSpace(item)) merged.Add(item.Trim());
        }

        BotLog.Info($"OneBot Server migrated legacy reverse_web_socket URL '{normalized}' to reverse_web_socket.universal_urls.");
        return config with { ReverseWebSocket = config.ReverseWebSocket with { UniversalUrls = merged } };
    }

    private static bool TrySplitKeyValue(string line, out string key, out string rawValue)
    {
        var equals = line.IndexOf('=');
        if (equals <= 0)
        {
            key = string.Empty;
            rawValue = string.Empty;
            return false;
        }

        key = line[..equals].Trim();
        rawValue = line[(equals + 1)..].Trim();
        return key.Length > 0;
    }

    private static string StripInlineComment(string text)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inDouble)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inDouble = false;
                continue;
            }
            if (inSingle)
            {
                if (ch == '\'') inSingle = false;
                continue;
            }
            if (ch == '"') inDouble = true;
            else if (ch == '\'') inSingle = true;
            else if (ch == '#') return text[..i].TrimEnd();
        }
        return text.TrimEnd();
    }

    private static string? TryParseTomlStringValue(string rawValue)
    {
        var cleaned = StripInlineComment(rawValue).Trim();
        if (cleaned.Length < 2) return null;
        if (cleaned[0] == '"' && cleaned[^1] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(cleaned); }
            catch (JsonException) { return cleaned[1..^1]; }
        }
        if (cleaned[0] == '\'' && cleaned[^1] == '\'')
            return cleaned[1..^1];
        return null;
    }
}
