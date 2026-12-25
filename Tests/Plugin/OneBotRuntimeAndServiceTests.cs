using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using ShiroBot.Plugin.OneBotServer.Bridges;
using ShiroBot.Plugin.OneBotServer.Configuration;
using ShiroBot.Plugin.OneBotServer.Events;
using ShiroBot.Plugin.OneBotServer.Plugin;
using ShiroBot.Plugin.OneBotServer.Protocol;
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
        var invalid = DisabledConfig() with { ReverseWebSocket = new() { Enabled = true, Url = "invalid" } };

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
