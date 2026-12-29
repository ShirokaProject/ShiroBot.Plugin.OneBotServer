using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Plugin.OneBotServer.Bridges;
using ShiroBot.Plugin.OneBotServer.Configuration;
using ShiroBot.Plugin.OneBotServer.Events;
using ShiroBot.Plugin.OneBotServer.Plugin;
using ShiroBot.Plugin.OneBotServer.Protocol;
using ShiroBot.Plugin.OneBotServer.Transports;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;

namespace ShiroBot.Plugin.OneBotServer.Tests.Plugin;

[TestClass]
public sealed class OneBotRuntimeAndServiceTests
{
    [TestMethod]
    public async Task Runtime_FailedStartRollsBackAndCanStartAgain()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var runtime = new OneBotServerRuntime(new RuntimeFacade(), directory);
        var invalid = DisabledConfig() with { ReverseWebSocket = new() { Enabled = true, UniversalUrls = ["invalid"] } };

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.StartAsync(invalid, CancellationToken.None));
        await runtime.StartAsync(DisabledConfig(), CancellationToken.None);
        await runtime.StopAsync(CancellationToken.None);

        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public async Task Runtime_PrefersLiveSelfIdAndPersistsInboundOneBotMessageReference()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var facade = new RuntimeFacade();
        var runtime = new OneBotServerRuntime(facade, directory);
        var config = DisabledConfig();
        await runtime.StartAsync(config, CancellationToken.None);

        await runtime.PublishAsync(new MessageEvent
        {
            Platform = "qq",
            SelfId = null,
            MessageId = "88",
            Channel = Channel.Group("77"),
            Sender = new User("66"),
            Segments = [new TextSegment("hello")],
        }, config.EventFormat, CancellationToken.None);
        await runtime.StopAsync(CancellationToken.None);

        using (var registry = await Infrastructure.MessageIdRegistry.OpenAsync(
            Path.Combine(directory, "data", "message-ids.sqlite3"), 10, accountId: 10001))
        {
            Assert.AreEqual(1, facade.SelfIdCalls);
            Assert.IsTrue(registry.TryGet(new(Infrastructure.MessageScene.Group, 77, 88), out var messageId));
            Assert.AreEqual(1, messageId);
        }
        Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public async Task Runtime_GroupFilePassesMilkyFileIdUnchangedToDownloadUrlApi()
    {
        const long groupId = 915449089;
        const string fileId = "/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8";
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var facade = new RuntimeFacade();
        var runtime = new OneBotServerRuntime(facade, directory);
        var config = DisabledConfig();
        await runtime.StartAsync(config, CancellationToken.None);
        var raw = new QGroupMessage
        {
            PeerId = groupId.ToString(),
            MessageId = "123",
            SenderId = "1034028486",
            Group = new QGroup { GroupId = groupId.ToString(), GroupName = "test" },
            GroupMember = new QGroupMember { GroupId = groupId.ToString(), UserId = "1034028486", Nickname = "user" },
            Segments = [new QIncomingFile(fileId, "283622490.json", 929603)]
        };

        await runtime.PublishAsync(new MessageEvent
        {
            Platform = "qq",
            SelfId = "10001",
            Raw = raw,
            MessageId = "123",
            Channel = Channel.Group(groupId.ToString()),
            Sender = new User("1034028486"),
            Segments = [new FileSegment(string.Empty) { FileName = "283622490.json", FileSize = 929603 }]
        }, config.EventFormat, CancellationToken.None);

        Assert.AreEqual((groupId, fileId), facade.GroupFileUrlRequest);
        await runtime.StopAsync(CancellationToken.None);
        Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    public async Task Runtime_GroupFileAddsDownloadUrlToArrayAndCqMessages()
    {
        const long groupId = 915449089;
        const string fileId = "/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8";
        const string url = "https://example.test/file.json";
        var facade = new RuntimeFacade { GroupFileUrl = url };
        var runtime = new OneBotServerRuntime(facade, Path.GetTempPath());
        var raw = new QGroupMessage
        {
            PeerId = groupId.ToString(),
            MessageId = "123",
            SenderId = "1034028486",
            Group = new QGroup { GroupId = groupId.ToString(), GroupName = "test" },
            GroupMember = new QGroupMember { GroupId = groupId.ToString(), UserId = "1034028486", Nickname = "user" },
            Segments = [new QIncomingFile(fileId, "283622490.json", 929603)]
        };
        var source = new MessageEvent
        {
            Platform = "qq",
            SelfId = "10001",
            Raw = raw,
            MessageId = "123",
            Channel = Channel.Group(groupId.ToString()),
            Sender = new User("1034028486"),
            Segments = [new FileSegment(string.Empty) { FileName = "283622490.json", FileSize = 929603 }]
        };

        var arrayEvent = await runtime.EnrichGroupFileUrlsAsync(
            source,
            OneBotEventMapper.Map(source, new OneBotEventFormatConfig { UseArrayMessage = true }),
            CancellationToken.None);
        var segment = ((OneBotSegment[])arrayEvent.Data["message"]!).Single();
        Assert.AreEqual(fileId, segment.Data["file_id"]);
        Assert.AreEqual("283622490.json", segment.Data["file"]);
        Assert.AreEqual("929603", segment.Data["file_size"]);
        Assert.AreEqual(url, segment.Data["url"]);

        var cqEvent = await runtime.EnrichGroupFileUrlsAsync(
            source,
            OneBotEventMapper.Map(source, new OneBotEventFormatConfig { UseArrayMessage = false }),
            CancellationToken.None);
        Assert.IsInstanceOfType(cqEvent.Data["message"], typeof(string));
        var cq = (string)cqEvent.Data["message"]!;
        StringAssert.Contains(cq, "file_id=/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8");
        StringAssert.Contains(cq, "file=283622490.json");
        StringAssert.Contains(cq, "url=https://example.test/file.json");
    }

    [TestMethod]
    public async Task Runtime_GroupUploadNoticeCarriesFidAndResolvedUrl()
    {
        const long groupId = 915449089;
        const string fileId = "/5ba27ec9-8570-4c05-b5fd-f95df938e5f1";
        const string url = "https://example.test/283622490.json";
        var facade = new RuntimeFacade { GroupFileUrl = url };
        var runtime = new OneBotServerRuntime(facade, Path.GetTempPath());
        var source = new PlatformEvent
        {
            Platform = "qq", SelfId = "3900952625", Kind = nameof(QGroupFileUpload),
            Raw = new QGroupFileUpload
            {
                SelfId = "3900952625", GroupId = groupId.ToString(), UserId = "1034028486", FileId = fileId, FileName = "283622490.json", FileSize = 929603
            }
        };
        var mapped = OneBotEventMapper.Map(source, new OneBotEventFormatConfig());

        var enriched = await runtime.EnrichGroupFileUrlsAsync(source, mapped, CancellationToken.None);

        Assert.AreEqual("group_upload", enriched.NoticeType);
        var file = (Dictionary<string, object?>)enriched.Data["file"]!;
        Assert.AreEqual(fileId, file["fid"]);
        Assert.AreEqual(url, file["url"]);
        Assert.AreEqual((groupId, fileId), facade.GroupFileUrlRequest);
    }

    [TestMethod]
    public void Configuration_ExposesRegistryRequestSecretAndHttpTargetSecret()
    {
        var config = new OneBotServerConfig
        {
            Storage = new() { RegistryMaxEntries = 123, RequestFlagSecret = "secret" },
            HttpTargets = [new() { Url = "https://example.test", Secret = "callback-secret" }],
        };

        Assert.AreEqual(123, config.Storage.RegistryMaxEntries);
        Assert.AreEqual("secret", config.Storage.RequestFlagSecret);
        Assert.AreEqual("callback-secret", config.HttpTargets.Single().Secret);
    }

    [TestMethod]
    public void Configuration_DefaultsUseArrayMessageAndSqliteRegistryPath()
    {
        var config = new OneBotServerConfig();
        Assert.IsTrue(config.EventFormat.UseArrayMessage);
        Assert.IsTrue(config.EventFormat.IncludeRawMessage);
        Assert.AreEqual("data/message-ids.sqlite3", config.Storage.MessageIdRegistryPath);

        var property = typeof(OneBotStorageConfig).GetProperty(nameof(OneBotStorageConfig.MessageIdRegistryPath));
        Assert.IsNotNull(property);
        var attribute = property.GetCustomAttribute<ConfigFieldAttribute>();
        Assert.IsNotNull(attribute);
        Assert.IsFalse(attribute.Description.Contains("JSON", StringComparison.OrdinalIgnoreCase));

        var legacy = new OneBotServerConfig { Storage = new() { MessageIdRegistryPath = "data/message-ids.json" } };
        var migrated = OneBotServerPlugin.MigrateLegacyStoragePath(legacy);
        Assert.AreEqual("data/message-ids.sqlite3", migrated.Storage.MessageIdRegistryPath);
        Assert.AreSame(migrated, OneBotServerPlugin.MigrateLegacyStoragePath(migrated));
    }

    [TestMethod]
    public void Configuration_ReportSelfMessageDefaultsToFalseInGeneralGroup()
    {
        Assert.IsFalse(new OneBotServerConfig().ReportSelfMessage);
        var property = typeof(OneBotServerConfig).GetProperty(nameof(OneBotServerConfig.ReportSelfMessage));
        Assert.IsNotNull(property);
        var attribute = property.GetCustomAttribute<ConfigFieldAttribute>();
        Assert.IsNotNull(attribute);
        Assert.AreEqual("上报自身消息", attribute.Label);
        Assert.IsNull(attribute.Group);
        Assert.IsNull(attribute.GroupLabel);

        var bindings = OneBotInstanceBinding.Resolve(
            new OneBotServerConfig { InstanceId = "main", ReportSelfMessage = true },
            [new ShiroBot.SDK.Plugin.AdapterInstanceInfo("main", "Main", "lagrange", "Lagrange", "1", "qq", "lagrange-v2")],
            Path.GetTempPath());
        Assert.IsTrue(bindings.Single().Config.ReportSelfMessage);
    }

    [TestMethod]
    public async Task Runtime_ReportSelfMessageSwitchControlsSelfMessagePublishing()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var port = GetFreePort();
        var runtime = new OneBotServerRuntime(new RuntimeFacade(), directory);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        try
        {
            var disabledSelfConfig = DisabledConfig() with
            {
                Host = "127.0.0.1",
                Port = port,
                ReportSelfMessage = false,
                Http = new() { Enabled = true, Path = "/" },
            };
            await runtime.StartAsync(disabledSelfConfig, CancellationToken.None);
            _ = await http.GetFromJsonAsync<JsonElement>("get_event?key=test1");

            await runtime.PublishAsync(new MessageEvent
            {
                Platform = "qq",
                SelfId = null,
                MessageId = "101",
                Channel = Channel.Direct("20002"),
                Sender = new User("10001") { Name = "bot" },
                Segments = [new TextSegment("self hidden")],
            }, disabledSelfConfig.EventFormat, CancellationToken.None);
            await runtime.PublishAsync(new MessageEvent
            {
                Platform = "qq",
                SelfId = "10001",
                MessageId = "102",
                Channel = Channel.Group("30003"),
                Sender = new User("20002") { Name = "member" },
                Segments = [new TextSegment("other visible")],
            }, disabledSelfConfig.EventFormat, CancellationToken.None);

            var eventsWhenDisabled = await http.GetFromJsonAsync<JsonElement>("get_event?key=test1");
            var disabledData = eventsWhenDisabled.GetProperty("data");
            Assert.AreEqual(1, disabledData.GetArrayLength());
            Assert.AreEqual("message", disabledData[0].GetProperty("post_type").GetString());
            Assert.AreEqual(20002L, disabledData[0].GetProperty("user_id").GetInt64());

            await runtime.StopAsync(CancellationToken.None);

            var enabledSelfConfig = disabledSelfConfig with { ReportSelfMessage = true };
            await runtime.StartAsync(enabledSelfConfig, CancellationToken.None);
            _ = await http.GetFromJsonAsync<JsonElement>("get_event?key=test2");

            await runtime.PublishAsync(new MessageEvent
            {
                Platform = "qq",
                SelfId = null,
                MessageId = "103",
                Channel = Channel.Direct("20002"),
                Sender = new User("10001") { Name = "bot" },
                Segments = [new TextSegment("self private")],
            }, enabledSelfConfig.EventFormat, CancellationToken.None);
            await runtime.PublishAsync(new MessageEvent
            {
                Platform = "qq",
                SelfId = "10001",
                MessageId = "104",
                Channel = Channel.Group("30003"),
                Sender = new User("10001") { Name = "bot" },
                Segments = [new TextSegment("self group")],
            }, enabledSelfConfig.EventFormat, CancellationToken.None);

            var eventsWhenEnabled = await http.GetFromJsonAsync<JsonElement>("get_event?key=test2");
            var enabledData = eventsWhenEnabled.GetProperty("data");
            Assert.AreEqual(2, enabledData.GetArrayLength());
            Assert.AreEqual("message_sent", enabledData[0].GetProperty("post_type").GetString());
            Assert.AreEqual("private", enabledData[0].GetProperty("message_type").GetString());
            Assert.AreEqual(10001L, enabledData[0].GetProperty("user_id").GetInt64());
            Assert.AreEqual(20002L, enabledData[0].GetProperty("target_id").GetInt64());

            Assert.AreEqual("message_sent", enabledData[1].GetProperty("post_type").GetString());
            Assert.AreEqual("group", enabledData[1].GetProperty("message_type").GetString());
            Assert.AreEqual(30003L, enabledData[1].GetProperty("group_id").GetInt64());
            Assert.AreEqual(30003L, enabledData[1].GetProperty("target_id").GetInt64());
            Assert.AreEqual(10001L, enabledData[1].GetProperty("user_id").GetInt64());

            await runtime.StopAsync(CancellationToken.None);
        }
        finally
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void Configuration_ReverseWebSocketSupportsMultipleUrlsAndTargets()
    {
        var config = new OneBotServerConfig
        {
            AccessToken = "global-token",
            ReverseWebSocket = new()
            {
                Enabled = true,
                UniversalUrls =
                [
                    "ws://127.0.0.1:1145/OneBotv11",
                    " ws://127.0.0.1:1145/OneBotv11 ",
                    "ws://127.0.0.1:2536/OneBotv11",
                    "   ",
                ],
                ReconnectDelaySeconds = 7,
            },
            ReverseWebSocketTargets =
            [
                new()
                {
                    Name = "NoneBot",
                    Enabled = true,
                    UniversalUrl = "ws://127.0.0.1:8080/onebot/v11/ws",
                    AccessToken = "target-token",
                    ReconnectDelaySeconds = 3,
                },
                new()
                {
                    Name = "SplitTarget",
                    Enabled = true,
                    ApiUrl = "ws://127.0.0.1:9001/api",
                    EventUrl = "ws://127.0.0.1:9001/event",
                    AccessToken = "",
                    ReconnectDelaySeconds = 9,
                },
                new()
                {
                    Name = "DisabledTarget",
                    Enabled = false,
                },
            ],
        };

        var resolved = OneBotServerRuntime.ResolveReverseEndpoints(config);

        Assert.AreEqual(5, resolved.Count);
        Assert.AreEqual("ws://127.0.0.1:1145/OneBotv11", resolved[0].Endpoint.AbsoluteUri);
        Assert.AreEqual(OneBotWebSocketRole.Universal, resolved[0].Role);
        Assert.AreEqual("global-token", resolved[0].AccessToken);
        Assert.AreEqual(TimeSpan.FromSeconds(7), resolved[0].ReconnectDelay);

        Assert.AreEqual("ws://127.0.0.1:2536/OneBotv11", resolved[1].Endpoint.AbsoluteUri);
        Assert.AreEqual(OneBotWebSocketRole.Universal, resolved[1].Role);
        Assert.AreEqual("global-token", resolved[1].AccessToken);
        Assert.AreEqual(TimeSpan.FromSeconds(7), resolved[1].ReconnectDelay);

        Assert.AreEqual("ws://127.0.0.1:8080/onebot/v11/ws", resolved[2].Endpoint.AbsoluteUri);
        Assert.AreEqual(OneBotWebSocketRole.Universal, resolved[2].Role);
        Assert.AreEqual("target-token", resolved[2].AccessToken);
        Assert.AreEqual(TimeSpan.FromSeconds(3), resolved[2].ReconnectDelay);

        Assert.AreEqual("ws://127.0.0.1:9001/api", resolved[3].Endpoint.AbsoluteUri);
        Assert.AreEqual(OneBotWebSocketRole.Api, resolved[3].Role);
        Assert.AreEqual("global-token", resolved[3].AccessToken);
        Assert.AreEqual(TimeSpan.FromSeconds(9), resolved[3].ReconnectDelay);

        Assert.AreEqual("ws://127.0.0.1:9001/event", resolved[4].Endpoint.AbsoluteUri);
        Assert.AreEqual(OneBotWebSocketRole.Event, resolved[4].Role);
        Assert.AreEqual("global-token", resolved[4].AccessToken);
        Assert.AreEqual(TimeSpan.FromSeconds(9), resolved[4].ReconnectDelay);

        var enabledAttr = typeof(OneBotReverseWebSocketTargetConfig)
            .GetProperty(nameof(OneBotReverseWebSocketTargetConfig.Enabled))!
            .GetCustomAttribute<ConfigFieldAttribute>();
        Assert.IsNotNull(enabledAttr);
        Assert.AreEqual(true, enabledAttr.Default);

        var delayAttr = typeof(OneBotReverseWebSocketTargetConfig)
            .GetProperty(nameof(OneBotReverseWebSocketTargetConfig.ReconnectDelaySeconds))!
            .GetCustomAttribute<ConfigFieldAttribute>();
        Assert.IsNotNull(delayAttr);
        Assert.AreEqual(5, delayAttr.Default);

        Assert.IsNull(typeof(OneBotReverseWebSocketConfig).GetProperty("Url"));
        Assert.IsNull(typeof(OneBotReverseWebSocketConfig).GetProperty("UniversalUrl"));
    }

    [TestMethod]
    public void Migration_MovesLegacyReverseWebSocketUrlIntoUniversalUrlsWithoutTouchingOtherSections()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.toml");
        try
        {
            File.WriteAllText(configPath, """
                enabled = true

                [[http_targets]]
                url = "https://example.test/events"

                [reverse_web_socket]
                enabled = true
                url = "ws://172.18.0.1:1145/OneBotv11" # legacy url
                universal_url = ""
                reconnect_delay_seconds = 5
                universal_urls = []

                [[reverse_web_socket_targets]]
                universal_url = "ws://127.0.0.1:8080/onebot"
                """);

            var migrated = OneBotServerPlugin.MigrateLegacyReverseWebSocketUrls(configPath, new OneBotServerConfig
            {
                ReverseWebSocket = new() { Enabled = true, UniversalUrls = ["ws://127.0.0.1:2536/OneBotv11"] },
            });

            CollectionAssert.AreEqual(
                new[] { "ws://172.18.0.1:1145/OneBotv11", "ws://127.0.0.1:2536/OneBotv11" },
                migrated.ReverseWebSocket.UniversalUrls.ToArray());

            var rewritten = File.ReadAllText(configPath);
            StringAssert.Contains(rewritten, "url = \"https://example.test/events\"");
            StringAssert.Contains(rewritten, "universal_url = \"ws://127.0.0.1:8080/onebot\"");
            Assert.IsFalse(rewritten.Contains("ws://172.18.0.1:1145/OneBotv11", StringComparison.Ordinal));
            Assert.IsFalse(rewritten.Contains("universal_url = \"\"", StringComparison.Ordinal));

            // Calling again is a no-op.
            Assert.AreSame(migrated, OneBotServerPlugin.MigrateLegacyReverseWebSocketUrls(configPath, migrated));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task Runtime_RejectsInvalidReverseWebSocketTargetConfiguration()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var runtime = new OneBotServerRuntime(new RuntimeFacade(), directory);
        try
        {
            var missingUrl = DisabledConfig() with
            {
                ReverseWebSocketTargets = [new() { Name = "Empty", Enabled = true }],
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.StartAsync(missingUrl, CancellationToken.None));

            var negativeDelay = DisabledConfig() with
            {
                ReverseWebSocketTargets = [new() { Enabled = false, ReconnectDelaySeconds = -1 }],
            };
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => runtime.StartAsync(negativeDelay, CancellationToken.None));

            var invalidExtraUrl = DisabledConfig() with
            {
                ReverseWebSocket = new() { Enabled = true, UniversalUrls = ["http://not-ws.example"] },
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.StartAsync(invalidExtraUrl, CancellationToken.None));
        }
        finally
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task Runtime_ConnectsMultipleReverseWebSocketsWithIndependentTokensAndBroadcastsEvents()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var connectedOne = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedTwo = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedThree = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messageOne = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messageTwo = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messageThree = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actionResponseThree = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();

        app.MapGet("/ws1", async httpContext =>
        {
            using var socket = await httpContext.WebSockets.AcceptWebSocketAsync();
            connectedOne.TrySetResult(httpContext.Request.Headers.Authorization.ToString());
            await ReceiveLifecycleAndMessageAsync(socket, messageOne, timeout.Token);
        });
        app.MapGet("/ws2", async httpContext =>
        {
            using var socket = await httpContext.WebSockets.AcceptWebSocketAsync();
            connectedTwo.TrySetResult(httpContext.Request.Headers.Authorization.ToString());
            await ReceiveLifecycleAndMessageAsync(socket, messageTwo, timeout.Token);
        });
        app.MapGet("/ws3", async httpContext =>
        {
            using var socket = await httpContext.WebSockets.AcceptWebSocketAsync();
            connectedThree.TrySetResult(httpContext.Request.Headers.Authorization.ToString());
            await ReceiveLifecycleAndMessageAsync(socket, messageThree, timeout.Token, async ws =>
            {
                var payload = Encoding.UTF8.GetBytes("""{"action":"get_login_info","params":{},"echo":"ws3-echo"}""");
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, timeout.Token);
                actionResponseThree.TrySetResult(await ReceiveJsonAsync(ws, timeout.Token));
            });
        });

        await app.StartAsync(timeout.Token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var wsBase = address.Replace("http://", "ws://", StringComparison.Ordinal);

        var runtime = new OneBotServerRuntime(new RuntimeFacade(), directory);
        try
        {
            var config = DisabledConfig() with
            {
                AccessToken = "global-secret",
                ReverseWebSocket = new()
                {
                    Enabled = true,
                    UniversalUrls = [wsBase + "/ws1", wsBase + "/ws2"],
                    ReconnectDelaySeconds = 1,
                },
                ReverseWebSocketTargets =
                [
                    new()
                    {
                        Name = "CustomTokenTarget",
                        Enabled = true,
                        UniversalUrl = wsBase + "/ws3",
                        AccessToken = "custom-secret",
                        ReconnectDelaySeconds = 1,
                    },
                    new()
                    {
                        Name = "DisabledTarget",
                        Enabled = false,
                        UniversalUrl = wsBase + "/unused",
                    },
                ],
            };

            await runtime.StartAsync(config, timeout.Token);

            Assert.AreEqual("Bearer global-secret", await connectedOne.Task.WaitAsync(timeout.Token));
            Assert.AreEqual("Bearer global-secret", await connectedTwo.Task.WaitAsync(timeout.Token));
            Assert.AreEqual("Bearer custom-secret", await connectedThree.Task.WaitAsync(timeout.Token));

            await runtime.PublishAsync(new MessageEvent
            {
                Platform = "qq",
                SelfId = "10001",
                MessageId = "501",
                Channel = Channel.Group("77"),
                Sender = new User("66"),
                Segments = [new TextSegment("hello all")],
            }, config.EventFormat, timeout.Token);

            var evtOne = await messageOne.Task.WaitAsync(timeout.Token);
            var evtTwo = await messageTwo.Task.WaitAsync(timeout.Token);
            var evtThree = await messageThree.Task.WaitAsync(timeout.Token);
            Assert.AreEqual("message", evtOne.GetProperty("post_type").GetString());
            Assert.AreEqual("message", evtTwo.GetProperty("post_type").GetString());
            Assert.AreEqual("message", evtThree.GetProperty("post_type").GetString());

            var response = await actionResponseThree.Task.WaitAsync(timeout.Token);
            Assert.AreEqual(0, response.GetProperty("retcode").GetInt32());
            Assert.AreEqual("ws3-echo", response.GetProperty("echo").GetString());

            await runtime.StopAsync(CancellationToken.None);
        }
        finally
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task ReceiveLifecycleAndMessageAsync(
        WebSocket socket,
        TaskCompletionSource<JsonElement> messageResult,
        CancellationToken cancellationToken,
        Func<WebSocket, Task>? afterMessage = null)
    {
        var lifecycle = await ReceiveJsonAsync(socket, cancellationToken);
        Assert.AreEqual("meta_event", lifecycle.GetProperty("post_type").GetString());
        Assert.AreEqual("connect", lifecycle.GetProperty("sub_type").GetString());

        var message = await ReceiveJsonAsync(socket, cancellationToken);
        messageResult.TrySetResult(message);
        if (afterMessage is not null) await afterMessage(socket);

        var drainBuffer = new byte[1024];
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(drainBuffer, cancellationToken);
                if (received.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private static async Task<JsonElement> ReceiveJsonAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var stream = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [TestMethod]
    public async Task Service_ReconfigureIsSerializedAndDisposePreventsRestart()
    {
        var runtime = new RecordingRuntime();
        var service = new OneBotServerService(runtime, DisabledConfig() with { Enabled = true });
        await service.StartAsync();

        var first = service.ReconfigureAsync(DisabledConfig() with { Enabled = true, Port = 5701 });
        await runtime.SecondStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = service.ReconfigureAsync(DisabledConfig() with { Enabled = true, Port = 5702 });
        Assert.IsFalse(second.IsCompleted);
        runtime.ReleaseSecondStart.SetResult();
        await Task.WhenAll(first, second);
        var startsBeforeDispose = runtime.StartCount;
        await service.DisposeAsync();

        Assert.AreEqual(3, startsBeforeDispose);
        Assert.AreEqual(startsBeforeDispose, runtime.StartCount);
        Assert.AreEqual(3, runtime.StopCount);
    }

    [TestMethod]
    public async Task Service_FailedReconfigureRestoresPreviousConfiguration()
    {
        var runtime = new RecordingRuntime { FailPort = 5702 };
        var original = DisabledConfig() with { Port = 5701 };
        var service = new OneBotServerService(runtime, original);
        await service.StartAsync();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.ReconfigureAsync(original with { Port = 5702 }));

        StringAssert.Contains(exception.Message, "previous configuration was restored");
        CollectionAssert.AreEqual(new[] { 5701, 5702, 5701 }, runtime.StartedPorts);
        Assert.AreEqual(1, runtime.StopCount);
        await service.DisposeAsync();
        Assert.AreEqual(2, runtime.StopCount);
    }

    [TestMethod]
    public async Task Runtime_StartsGracefullyWhenAdapterNotYetStarted()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var facade = new NotStartedFacade();
        var runtime = new OneBotServerRuntime(facade, directory);
        var config = DisabledConfig() with { SelfId = "0" };

        await runtime.StartAsync(config, CancellationToken.None);
        await runtime.PublishAsync(new MessageEvent
        {
            Platform = "qq",
            SelfId = "319824741",
            MessageId = "88",
            Channel = Channel.Group("77"),
            Sender = new User("66"),
            Segments = [new TextSegment("hello")],
        }, config.EventFormat, CancellationToken.None);
        await runtime.StopAsync(CancellationToken.None);

        Assert.AreEqual(1, facade.SelfIdCalls);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class NotStartedFacade : OneBotContextFacadeBase
    {
        public int SelfIdCalls { get; private set; }
        public override Task<string> GetSelfIdAsync()
        {
            SelfIdCalls++;
            return Task.FromException<string>(new InvalidOperationException("Lagrange 适配器尚未启动。"));
        }
    }

    private static OneBotServerConfig DisabledConfig() => new()
    {
        Enabled = true,
        SelfId = "42",
        Http = new() { Enabled = false },
        ForwardWebSocket = new() { Enabled = false },
        Storage = new() { MessageIdRegistryPath = "data/message-ids.sqlite3", RegistryMaxEntries = 10 },
    };

    private sealed class RuntimeFacade : OneBotContextFacadeBase
    {
        public int SelfIdCalls { get; private set; }
        public (long GroupId, string FileId)? GroupFileUrlRequest { get; private set; }
        public string GroupFileUrl { get; init; } = "https://example.test/file";
        public override Task<string> GetSelfIdAsync() { SelfIdCalls++; return Task.FromResult("10001"); }
        public override Task<object?> GetLoginInfoAsync() => Task.FromResult<object?>(new { user_id = 10001L, nickname = "bot" });
        public override Task<string> GetGroupFileUrlAsync(long groupId, string fileId)
        {
            GroupFileUrlRequest = (groupId, fileId);
            return Task.FromResult(GroupFileUrl);
        }
    }

    private sealed class RecordingRuntime : IOneBotServerRuntime
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int? FailPort { get; init; }
        public List<int> StartedPorts { get; } = [];
        public TaskCompletionSource SecondStartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(OneBotServerConfig config, CancellationToken cancellationToken)
        {
            StartCount++;
            StartedPorts.Add(config.Port);
            if (config.Port == FailPort) throw new InvalidOperationException("Port is unavailable.");
            if (StartCount == 2)
            {
                SecondStartEntered.SetResult();
                await ReleaseSecondStart.Task.WaitAsync(cancellationToken);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) { StopCount++; return Task.CompletedTask; }
        public Task PublishAsync(BotEvent evt, OneBotEventFormatConfig format, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
