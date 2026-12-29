using ShiroBot.Plugin.OneBotServer.Actions;
using ShiroBot.Plugin.OneBotServer.Bridges;
using ShiroBot.Plugin.OneBotServer.Configuration;
using ShiroBot.Plugin.OneBotServer.Events;
using ShiroBot.Plugin.OneBotServer.Infrastructure;
using ShiroBot.Plugin.OneBotServer.Protocol;
using ShiroBot.Plugin.OneBotServer.Transports;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using System.Globalization;
using System.Text.Json;
using System.Runtime.ExceptionServices;

namespace ShiroBot.Plugin.OneBotServer.Plugin;

/// <summary>Composes the OneBot action, HTTP, WebSocket, webhook, and heartbeat services.</summary>
public sealed class OneBotServerRuntime(IOneBotContextFacade context, string pluginDirectory) : IOneBotServerRuntime
{
    private OneBotActionDispatcher? _actions;
    private OneBotRuntimeState? _state;
    private readonly List<HttpClient> _httpClients = [];
    private CancellationTokenSource? _runtimeCancellation;
    private OneBotKestrelServer? _server;
    private readonly List<OneBotReverseWebSocketClient> _reverseWebSockets = [];
    private OneBotHttpEventPoster[] _httpPosters = [];
    private readonly List<Task> _reverseWebSocketTasks = [];
    private Task? _heartbeatTask;
    private long _selfId;
    private bool _reportSelfMessage;

    public async Task StartAsync(OneBotServerConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (_runtimeCancellation is not null) throw new InvalidOperationException("The OneBot runtime is already started.");
        if (config.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(config), "Port must be between 1 and 65535.");
        if (config.Limits.EventQueueCapacity < 1) throw new ArgumentOutOfRangeException(nameof(config), "Event queue capacity must be positive.");
        if (config.Heartbeat.Enabled && config.Heartbeat.IntervalSeconds < 1) throw new ArgumentOutOfRangeException(nameof(config), "Heartbeat interval must be positive.");
        if (config.ReverseWebSocket.ReconnectDelaySeconds < 0) throw new ArgumentOutOfRangeException(nameof(config), "Reconnect delay cannot be negative.");
        if ((config.ReverseWebSocketTargets ?? []).Any(target => target.ReconnectDelaySeconds < 0))
            throw new ArgumentOutOfRangeException(nameof(config), "Reconnect delay cannot be negative.");
        if (config.HttpTargets.Any(target => target.TimeoutSeconds < 1)) throw new ArgumentOutOfRangeException(nameof(config), "HTTP target timeout must be positive.");

        _runtimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runtimeToken = _runtimeCancellation.Token;
        try
        {
            var selfId = await ResolveSelfIdAsync(config).ConfigureAwait(false);
            if (!long.TryParse(selfId, out _selfId)) throw new InvalidOperationException("The active QQ adapter returned a non-numeric self ID.");
            _reportSelfMessage = config.ReportSelfMessage;
            var registryPath = Path.IsPathRooted(config.Storage.MessageIdRegistryPath)
                ? config.Storage.MessageIdRegistryPath
                : Path.Combine(pluginDirectory, config.Storage.MessageIdRegistryPath);
            var messages = await MessageIdRegistry.OpenAsync(registryPath, config.Storage.RegistryMaxEntries, runtimeToken,
                _selfId, config.LegacyMessageIdRegistryPath).ConfigureAwait(false);
            _state = new OneBotRuntimeState(messages, config.Storage.RegistryMaxEntries, config.Limits.EventQueueCapacity,
                OneBotRuntimeState.DeriveRequestFlagKey(config.Storage.RequestFlagSecret, config.AccessToken));
            _actions = new OneBotActionDispatcher(context, _state);
            var actionExecutor = new OneBotActionExecutor(_actions);

            if (config.Http.Enabled || config.ForwardWebSocket.Enabled)
            {
                _server = await OneBotKestrelServer.StartAsync(
                    new OneBotServerOptions(
                        [$"http://{config.Host}:{config.Port}"], selfId, config.AccessToken,
                        config.Limits.EventQueueCapacity, config.Http.Enabled, config.Http.Path,
                         config.ForwardWebSocket.Enabled, config.ForwardWebSocket.Path,
                         MaxRequestBodyBytes: 0, config.Limits.MaxWebSocketConnections,
                         MaxWebSocketMessageBytes: 0),
                     _actions, actionExecutor, runtimeToken).ConfigureAwait(false);
            }

            foreach (var reverseEndpoint in ResolveReverseEndpoints(config))
            {
                var client = new OneBotReverseWebSocketClient(
                    new OneBotReverseWebSocketOptions(
                        reverseEndpoint.Endpoint,
                        selfId,
                        reverseEndpoint.Role,
                        reverseEndpoint.AccessToken,
                        reverseEndpoint.ReconnectDelay,
                        config.Limits.EventQueueCapacity,
                        MaxWebSocketMessageBytes: 0),
                    actionExecutor);
                _reverseWebSockets.Add(client);
                _reverseWebSocketTasks.Add(client.RunAsync(runtimeToken));
            }

            _httpPosters = config.HttpTargets.Select(target => CreateHttpPoster(target, selfId)).ToArray();
            if (config.Heartbeat.Enabled) _heartbeatTask = RunHeartbeatAsync(config.Heartbeat.IntervalSeconds, runtimeToken);
        }
        catch (Exception startError)
        {
            try { await StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanupError)
            {
                throw new InvalidOperationException("OneBot runtime startup and cleanup both failed.", new AggregateException(startError, cleanupError));
            }
            ExceptionDispatchInfo.Capture(startError).Throw();
            throw;
        }
    }

    public async Task PublishAsync(BotEvent source, OneBotEventFormatConfig format, CancellationToken cancellationToken)
    {
        var state = _state ?? throw new InvalidOperationException("The OneBot runtime is not started.");
        if (_selfId == 0 && long.TryParse(source.SelfId, NumberStyles.None, CultureInfo.InvariantCulture, out var liveSelfId) && liveSelfId > 0)
            _selfId = liveSelfId;
        var eventWithSelfId = source.SelfId is null ? source with { SelfId = _selfId.ToString(CultureInfo.InvariantCulture) } : source;
        if (!_reportSelfMessage && eventWithSelfId is MessageEvent incomingMessage && OneBotEventMapper.IsSelfSender(incomingMessage))
            return;
        var mapped = await OneBotEventMapper.MapAsync(eventWithSelfId, format, state.Messages, cancellationToken).ConfigureAwait(false);
        mapped = await EnrichGroupFileUrlsAsync(source, mapped, cancellationToken).ConfigureAwait(false);
        var evt = await PrepareEventAsync(source, mapped, state, cancellationToken).ConfigureAwait(false);
        state.Events.Push(evt);
        var operations = new List<Task>(_httpPosters.Length + _reverseWebSockets.Count + 1);
        if (_server is not null) operations.Add(_server.PublishEventAsync(evt, cancellationToken));
        operations.AddRange(_reverseWebSockets.Select(client => client.PublishEventAsync(evt, cancellationToken)));
        operations.AddRange(_httpPosters.Select(poster => poster.PostAsync(evt, cancellationToken)));
        await Task.WhenAll(operations).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var runtimeCancellation = Interlocked.Exchange(ref _runtimeCancellation, null);
        if (runtimeCancellation is null) return;
        List<Exception>? errors = null;
        try { await runtimeCancellation.CancelAsync().ConfigureAwait(false); }
        catch (Exception exception) { (errors ??= []).Add(exception); }

        var server = _server;
        _server = null;
        if (server is not null)
        {
            try { await server.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { (errors ??= []).Add(exception); }
        }

        var reverseTasks = _reverseWebSocketTasks.ToArray();
        foreach (var task in reverseTasks)
        {
            try { await IgnoreCancellationAsync(task).ConfigureAwait(false); }
            catch (Exception exception) { (errors ??= []).Add(exception); }
        }
        try { await IgnoreCancellationAsync(_heartbeatTask).ConfigureAwait(false); }
        catch (Exception exception) { (errors ??= []).Add(exception); }
        _reverseWebSockets.Clear();
        _reverseWebSocketTasks.Clear();
        _heartbeatTask = null;
        _httpPosters = [];
        _actions = null;
        var state = _state;
        _state = null;
        try { state?.Dispose(); }
        catch (Exception exception) { (errors ??= []).Add(exception); }
        _selfId = 0;
        _reportSelfMessage = false;
        foreach (var client in _httpClients)
        {
            try { client.Dispose(); }
            catch (Exception exception) { (errors ??= []).Add(exception); }
        }
        _httpClients.Clear();
        runtimeCancellation.Dispose();
        if (errors is { Count: > 0 }) throw new AggregateException("One or more OneBot runtime resources failed to stop cleanly.", errors);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);

    private OneBotHttpEventPoster CreateHttpPoster(OneBotHttpTargetConfig target, string selfId)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(target.TimeoutSeconds) };
        _httpClients.Add(client);
        return new OneBotHttpEventPoster(client, new OneBotHttpEventPostOptions(
            [new Uri(target.Url, UriKind.Absolute)], target.AccessToken, target.Secret, selfId), _actions);
    }

    private async Task<string> ResolveSelfIdAsync(OneBotServerConfig config)
    {
        try
        {
            var selfId = await context.GetSelfIdAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(selfId) && selfId != "0") return selfId;
        }
        catch (NotSupportedException) { }
        catch (InvalidOperationException ex)
        {
            BotLog.Info($"OneBot Server 启动时适配器尚未就绪，暂使用配置 self_id ({config.SelfId}) 等待适配器上线：{ex.Message}");
        }
        return config.SelfId;
    }

    internal async Task<OneBotEvent> EnrichGroupFileUrlsAsync(
        BotEvent source,
        OneBotEvent mapped,
        CancellationToken cancellationToken)
    {
        if (source is not MessageEvent { Raw: QIncomingMessage message })
        {
            // group_upload notices are spread into a file segment by clients (e.g. TRSS Yunzai),
            // so the file object must carry a resolvable url and the legacy fid alias.
            if (source is PlatformEvent { Raw: QGroupFileUpload upload })
            {
                var noticeData = new Dictionary<string, object?>(mapped.Data);
                if (noticeData.TryGetValue("file", out var value) && value is IDictionary<string, object?> noticeFile)
                {
                    noticeFile["fid"] = upload.FileId;
                    var noticeUrl = await TryResolveGroupFileUrlAsync(ProtocolId(upload.GroupId), upload.FileId, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(noticeUrl)) noticeFile["url"] = noticeUrl;
                }
                return mapped with { Data = noticeData };
            }
            if (source is PlatformEvent { Raw: QFriendFileUpload privateUpload })
            {
                var noticeData = new Dictionary<string, object?>(mapped.Data);
                if (noticeData.TryGetValue("file", out var value) && value is IDictionary<string, object?> noticeFile)
                {
                    noticeFile["fid"] = privateUpload.FileId;
                    var noticeUrl = await TryResolvePrivateFileUrlAsync(privateUpload, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(noticeUrl)) noticeFile["url"] = noticeUrl;
                }
                return mapped with { Data = noticeData };
            }
            return mapped;
        }

        var files = message.Segments.OfType<QIncomingFile>().ToArray();
        if (files.Length == 0) return mapped;

        // Private file messages: remember the owner so get_file/get_private_file_url work without extra params.
        if (message.Scene != QMessageScene.Group)
        {
            foreach (var file in files)
                _state?.Files.Remember(file.FileId, new PrivateFileReference(ProtocolId(message.PeerId), file.FileHash ?? string.Empty, ProtocolId(message.SenderId) == _selfId));
            return mapped;
        }

        var data = new Dictionary<string, object?>(mapped.Data);
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            _state?.GroupFiles.Remember(file.FileId, new GroupFileReference(ProtocolId(message.PeerId), file.FileName, file.FileSize));
            var url = await TryResolveGroupFileUrlAsync(ProtocolId(message.PeerId), file.FileId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(url)) urls[file.FileId] = url;
        }
        if (urls.Count == 0) return mapped;

        if (data.TryGetValue("message", out var messageValue))
            data["message"] = AddFileUrls(messageValue, urls);
        if (data.TryGetValue("raw_message", out var rawValue) && rawValue is string rawMessage)
            data["raw_message"] = AddFileUrls(rawMessage, urls);
        return mapped with { Data = data };
    }

    private async Task<string?> TryResolveGroupFileUrlAsync(long groupId, string fileId, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = await context.GetGroupFileUrlAsync(groupId, fileId).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(url))
            {
                BotLog.Warning($"[OneBot/File] 群文件下载地址为空，group_id={groupId}，file_id={SafeFileId(fileId)}。");
                return null;
            }
            return url;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            BotLog.Error($"[OneBot/File] 获取群文件下载地址失败，group_id={groupId}，file_id={SafeFileId(fileId)}，{exception.GetType().Name}: {exception}");
            return null;
        }
    }

    private async Task<string?> TryResolvePrivateFileUrlAsync(QFriendFileUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = await context.GetPrivateFileUrlAsync(ProtocolId(upload.UserId), upload.FileId, upload.FileHash ?? string.Empty, upload.IsSelf).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(url))
            {
                BotLog.Warning($"[OneBot/File] 私聊文件下载地址为空，user_id={upload.UserId}，file_id={SafeFileId(upload.FileId)}。");
                return null;
            }
            return url;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            BotLog.Error($"[OneBot/File] 获取私聊文件下载地址失败，user_id={upload.UserId}，file_id={SafeFileId(upload.FileId)}，{exception.GetType().Name}: {exception}");
            return null;
        }
    }

    private static object? AddFileUrls(object? message, IReadOnlyDictionary<string, string> urls)
    {
        var segments = message switch
        {
            OneBotSegment[] array => array,
            IReadOnlyList<OneBotSegment> list => list.ToArray(),
            string cq => CqCode.Parse(cq).ToArray(),
            _ => null
        };
        if (segments is null) return message;

        var changed = false;
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (!string.Equals(segment.Type, "file", StringComparison.OrdinalIgnoreCase)) continue;
            var id = Convert.ToString(segment.Data.GetValueOrDefault("file_id")) ??
                     Convert.ToString(segment.Data.GetValueOrDefault("id"));
            if (string.IsNullOrWhiteSpace(id) || !urls.TryGetValue(id, out var url)) continue;
            var segmentData = new Dictionary<string, object?>(segment.Data) { ["url"] = url };
            segments[index] = segment with { Data = segmentData };
            changed = true;
        }
        if (!changed) return message;
        return message is string ? CqCode.Serialize(segments) : segments;
    }

    private static string SafeFileId(string fileId) => fileId.Length <= 160 ? fileId : fileId[..160] + "...";

    private async Task<OneBotEvent> PrepareEventAsync(BotEvent source, OneBotEvent evt, OneBotRuntimeState state, CancellationToken cancellationToken)
    {
        var data = new Dictionary<string, object?>(evt.Data);
        OneBotMessageReference? message = source switch
        {
            MessageEvent value => Reference(value.Channel, value.MessageId),
            MessageDeletedEvent value => Reference(value.Channel, value.MessageId),
            PlatformEvent { Raw: QGroupEssenceMessageChange value } => Reference(MessageScene.Group, value.GroupId, value.MessageId),
            PlatformEvent { Raw: QGroupMessageReaction value } => Reference(MessageScene.Group, value.GroupId, value.MessageId),
            PlatformEvent { Raw: QMessageRecall value } => Reference(ToScene(value.Scene), value.PeerId, value.MessageId),
            _ => null,
        };
        if (message is not null) data["message_id"] = await state.Messages.RegisterAsync(message, cancellationToken).ConfigureAwait(false);
        if (source is MessageEvent messageEvent)
            await RewriteReplyIdsAsync(messageEvent, data, state, cancellationToken).ConfigureAwait(false);

        switch (source)
        {
            case FriendRequestEvent request:
                data["flag"] = RequestFlagCodec.Encode(new RequestFlag("friend", InitiatorUid: request.Token ?? request.UserId, NativeToken: request.Token), state.RequestFlagKey);
                break;
            case GuildInviteEvent invite when long.TryParse(invite.GuildId, out var groupId):
                data["flag"] = RequestFlagCodec.Encode(new RequestFlag("invitation", groupId, NativeToken: invite.Token), state.RequestFlagKey);
                break;
            case PlatformEvent { Raw: QFriendRequestReceived request }:
                data["flag"] = RequestFlagCodec.Encode(new RequestFlag("friend", InitiatorUid: request.InitiatorUid), state.RequestFlagKey);
                break;
            case PlatformEvent { Raw: QGroupJoinRequest request }:
                data["flag"] = RequestFlagCodec.Encode(new RequestFlag("group", ProtocolId(request.GroupId), Filtered: request.IsFiltered, RequestType: "join_request", EncodedRequest: Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request))), state.RequestFlagKey);
                break;
            case PlatformEvent { Raw: QGroupInvitation invitation }:
                data["flag"] = RequestFlagCodec.Encode(new RequestFlag("invitation", ProtocolId(invitation.GroupId), NativeToken: invitation.InvitationId), state.RequestFlagKey);
                break;
            case PlatformEvent { Raw: QFriendFileUpload file }:
                state.Files.Remember(file.FileId, new PrivateFileReference(ProtocolId(file.UserId), file.FileHash ?? string.Empty, file.IsSelf));
                break;
            case PlatformEvent { Raw: QGroupFileUpload file }:
                state.GroupFiles.Remember(file.FileId, new GroupFileReference(ProtocolId(file.GroupId), file.FileName, file.FileSize));
                BotLog.Log($"[OneBot/File] 记录群文件，group_id={file.GroupId}，file_id={SafeFileId(file.FileId)}，name={file.FileName}。");
                break;
            case PlatformEvent { Raw: QGroupMessageReaction reaction }:
                data["count"] = state.Reactions.Update(ProtocolId(reaction.GroupId), ProtocolId(reaction.MessageId), reaction.FaceId, ProtocolId(reaction.UserId), reaction.IsAdd);
                break;
        }
        return evt with { SelfId = evt.SelfId == 0 ? _selfId : evt.SelfId, Data = data };
    }

    private static long ProtocolId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        ? id
        : throw new NotSupportedException("OneBot 11 numeric IDs cannot represent this adapter's opaque identifier.");

    private static OneBotMessageReference? Reference(Channel channel, string sequence) =>
        Reference(channel.Type == ChannelType.Group ? MessageScene.Group : channel.Type == ChannelType.Direct ? MessageScene.Friend : MessageScene.Temp, channel.Id, sequence);

    private static OneBotMessageReference? Reference(MessageScene scene, string peerId, string sequence) =>
        long.TryParse(peerId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPeer) && long.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSequence)
            ? new OneBotMessageReference(scene, parsedPeer, parsedSequence)
            : null;
    private static MessageScene ToScene(QMessageScene scene) => scene switch { QMessageScene.Group => MessageScene.Group, QMessageScene.Temp => MessageScene.Temp, _ => MessageScene.Friend };

    private static async Task RewriteReplyIdsAsync(MessageEvent source, IDictionary<string, object?> data, OneBotRuntimeState state, CancellationToken cancellationToken)
    {
        if (!source.Segments.OfType<QuoteSegment>().Any()) return;
        var peerId = ProtocolId(source.Channel.Id);
        var replacements = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var quote in source.Segments.OfType<QuoteSegment>())
        {
            var sequence = ProtocolId(quote.MessageId);
            var id = await state.Messages.RegisterAsync(new OneBotMessageReference(
                source.Channel.Type == ChannelType.Group ? MessageScene.Group : source.Channel.Type == ChannelType.Direct ? MessageScene.Friend : MessageScene.Temp,
                peerId, sequence), cancellationToken).ConfigureAwait(false);
            replacements[quote.MessageId] = id;
        }
        if (replacements.Count == 0) return;
        if (data.TryGetValue("message", out var message) && message is OneBotSegment[] segments)
            data["message"] = segments.Select(segment => segment.Type == "reply" && segment.Data.TryGetValue("id", out var id) && id is not null && replacements.TryGetValue(id.ToString()!, out var mapped)
                ? segment with { Data = new Dictionary<string, object?>(segment.Data) { ["id"] = mapped } }
                : segment).ToArray();
        foreach (var key in new[] { "message", "raw_message" })
            if (data.TryGetValue(key, out var value) && value is string text)
            {
                foreach (var replacement in replacements) text = text.Replace($"[CQ:reply,id={replacement.Key}]", $"[CQ:reply,id={replacement.Value}]", StringComparison.Ordinal);
                data[key] = text;
            }
    }

    private async Task RunHeartbeatAsync(int intervalSeconds, CancellationToken cancellationToken)
    {
        if (intervalSeconds < 1) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var milliseconds = checked((long)interval.TotalMilliseconds);
            var operations = new List<Task>(_reverseWebSockets.Count + 1);
            if (_server is not null) operations.Add(_server.PublishHeartbeatAsync(milliseconds, cancellationToken));
            operations.AddRange(_reverseWebSockets.Select(client => client.PublishHeartbeatAsync(milliseconds, cancellationToken)));
            await Task.WhenAll(operations).ConfigureAwait(false);
        }
    }

    internal sealed record ResolvedReverseWebSocketEndpoint(
        Uri Endpoint,
        OneBotWebSocketRole Role,
        string? AccessToken,
        TimeSpan ReconnectDelay);

    internal static IReadOnlyList<ResolvedReverseWebSocketEndpoint> ResolveReverseEndpoints(OneBotServerConfig config)
    {
        var endpoints = new List<ResolvedReverseWebSocketEndpoint>();
        if (config.ReverseWebSocket.Enabled)
        {
            var delay = TimeSpan.FromSeconds(config.ReverseWebSocket.ReconnectDelaySeconds);
            foreach (var (endpoint, role) in ResolvePrimaryReverseEndpoints(config.ReverseWebSocket))
                endpoints.Add(new(endpoint, role, config.AccessToken, delay));
        }

        foreach (var target in config.ReverseWebSocketTargets ?? [])
        {
            if (!target.Enabled) continue;
            var accessToken = string.IsNullOrEmpty(target.AccessToken) ? config.AccessToken : target.AccessToken;
            var delay = TimeSpan.FromSeconds(target.ReconnectDelaySeconds);
            foreach (var (endpoint, role) in ResolveTargetReverseEndpoints(target))
                endpoints.Add(new(endpoint, role, accessToken, delay));
        }

        return endpoints;
    }

    private static IReadOnlyList<(Uri Endpoint, OneBotWebSocketRole Role)> ResolvePrimaryReverseEndpoints(OneBotReverseWebSocketConfig config)
    {
        var universalEndpoints = new List<(Uri Endpoint, OneBotWebSocketRole Role)>();
        var seenUniversal = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in config.UniversalUrls ?? [])
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            var endpoint = ParseWebSocketEndpoint(url);
            if (seenUniversal.Add(endpoint.AbsoluteUri))
                universalEndpoints.Add((endpoint, OneBotWebSocketRole.Universal));
        }
        if (universalEndpoints.Count > 0) return universalEndpoints;

        var endpoints = new List<(Uri, OneBotWebSocketRole)>();
        if (!string.IsNullOrWhiteSpace(config.ApiUrl)) endpoints.Add((ParseWebSocketEndpoint(config.ApiUrl), OneBotWebSocketRole.Api));
        if (!string.IsNullOrWhiteSpace(config.EventUrl)) endpoints.Add((ParseWebSocketEndpoint(config.EventUrl), OneBotWebSocketRole.Event));
        if (endpoints.Count == 0) throw new InvalidOperationException("Reverse WebSocket requires universalUrls or apiUrl/eventUrl.");
        return endpoints;
    }

    private static IReadOnlyList<(Uri Endpoint, OneBotWebSocketRole Role)> ResolveTargetReverseEndpoints(OneBotReverseWebSocketTargetConfig target)
    {
        if (!string.IsNullOrWhiteSpace(target.UniversalUrl))
            return [(ParseWebSocketEndpoint(target.UniversalUrl), OneBotWebSocketRole.Universal)];

        var endpoints = new List<(Uri, OneBotWebSocketRole)>();
        if (!string.IsNullOrWhiteSpace(target.ApiUrl)) endpoints.Add((ParseWebSocketEndpoint(target.ApiUrl), OneBotWebSocketRole.Api));
        if (!string.IsNullOrWhiteSpace(target.EventUrl)) endpoints.Add((ParseWebSocketEndpoint(target.EventUrl), OneBotWebSocketRole.Event));
        if (endpoints.Count == 0)
        {
            var label = string.IsNullOrWhiteSpace(target.Name)
                ? "Reverse WebSocket target"
                : $"Reverse WebSocket target '{target.Name.Trim()}'";
            throw new InvalidOperationException($"{label} requires universalUrl or apiUrl/eventUrl.");
        }
        return endpoints;
    }

    private static Uri ParseWebSocketEndpoint(string value)
    {
        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("ws" or "wss"))
            throw new InvalidOperationException("Reverse WebSocket endpoints must be absolute ws:// or wss:// URLs.");
        return endpoint;
    }

    private static async Task IgnoreCancellationAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
