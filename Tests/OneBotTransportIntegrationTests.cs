using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ShiroBot.Model.QQ;
using ShiroBot.Plugin.OneBotServer.Actions;
using ShiroBot.Plugin.OneBotServer.Bridges;
using ShiroBot.Plugin.OneBotServer.Protocol;
using ShiroBot.Plugin.OneBotServer.Transports;

namespace ShiroBot.Plugin.OneBotServer.Tests;

[TestClass]
public sealed class OneBotTransportIntegrationTests
{
    [TestMethod]
    public async Task LagrangePacketAction_WorksOverHttpAndWebSocketWithoutAnAccessToken()
    {
        var handler = new OneBotActionDispatcher(new PacketEchoFacade());
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), handler);
        using var client = CreateClient(server);
        using var request = new StringContent("""{"command":"Test.Packet","data":"02"}""", Encoding.UTF8, "application/json");
        using var httpResponse = await client.PostAsync(".send_packet", request);
        Assert.AreEqual(HttpStatusCode.OK, httpResponse.StatusCode);
        using var httpData = JsonDocument.Parse(await httpResponse.Content.ReadAsByteArrayAsync());
        Assert.AreEqual("02", httpData.RootElement.GetProperty("data").GetProperty("result").GetString());

        using var socket = new ClientWebSocket();
        var uri = new UriBuilder(client.BaseAddress!) { Scheme = "ws", Path = "/api" };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(uri.Uri, timeout.Token);
        var frame = """{"action":".send_packet","params":{"command":"Test.Packet","data":"03"},"echo":"packet"}"""u8.ToArray();
        await socket.SendAsync(frame, WebSocketMessageType.Text, true, timeout.Token);
        using var response = await ReceiveJsonAsync(socket, timeout.Token);
        Assert.AreEqual(0, response.RootElement.GetProperty("retcode").GetInt32());
        Assert.AreEqual("03", response.RootElement.GetProperty("data").GetProperty("result").GetString());
        Assert.AreEqual("packet", response.RootElement.GetProperty("echo").GetString());
    }

    private sealed class PacketEchoFacade : OneBotContextFacadeBase
    {
        public override Task<QPacketResponse> SendPacketAsync(QPacketRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new QPacketResponse(request.Payload));
    }

    [TestMethod]
    public async Task HttpApi_EnforcesAuthenticationAndMergesQueryAndJsonParameters()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", "secret"), handler);
        using var client = CreateClient(server);

        using var missing = await client.GetAsync("send_msg");
        Assert.AreEqual(HttpStatusCode.Unauthorized, missing.StatusCode);

        using var invalid = await client.GetAsync("send_msg?access_token=wrong");
        Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "send_msg?message=query&user_id=42&access_token=secret")
        {
            Content = new StringContent("{\"message\":\"body\",\"params\":{\"auto_escape\":true}}", Encoding.UTF8, "application/json"),
        };
        using var success = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, success.StatusCode);
        Assert.IsNotNull(handler.LastRequest);
        Assert.AreEqual("send_msg", handler.LastRequest.Action);
        Assert.AreEqual("body", handler.LastRequest.Params["message"].GetString());
        Assert.AreEqual("42", handler.LastRequest.Params["user_id"].GetString());
        Assert.IsTrue(handler.LastRequest.Params["auto_escape"].GetBoolean());
        Assert.IsFalse(handler.LastRequest.Params.ContainsKey("access_token"));
    }

    [TestMethod]
    public async Task HttpApi_MapsActionAndPayloadFailuresToCorrectStatusCodes()
    {
        var handler = new RecordingActionHandler
        {
            Response = _ => throw new OneBotActionException(StatusCodes.Status404NotFound, 1404, "unsupported action"),
        };
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), handler);
        using var client = CreateClient(server);

        using var notFound = await client.GetAsync("unknown");
        Assert.AreEqual(HttpStatusCode.NotFound, notFound.StatusCode);

        using var businessFailure = await client.GetAsync("send_msg");
        Assert.AreEqual(HttpStatusCode.OK, businessFailure.StatusCode);
        using var businessJson = JsonDocument.Parse(await businessFailure.Content.ReadAsByteArrayAsync());
        Assert.AreEqual(1404, businessJson.RootElement.GetProperty("retcode").GetInt32());

        using var malformed = await client.PostAsync(
            "send_msg",
            new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);

        using var unsupported = await client.PostAsync(
            "send_msg",
            new StringContent("value", Encoding.UTF8, "text/plain"));
        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
    }

    [TestMethod]
    public async Task HttpApi_RejectsChunkedBodyWhenActualBytesExceedLimit()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", MaxRequestBodyBytes: 16), handler);
        using var client = CreateClient(server);
        using var request = new HttpRequestMessage(HttpMethod.Post, "send_msg")
        {
            Content = new ChunkedJsonContent("{\"message\":\"this is too large\"}")
        };

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.IsNull(handler.LastRequest);
    }

    [TestMethod]
    public async Task HttpApi_ZeroLimitRelaysLargeBodyWithoutRejectingIt()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", MaxRequestBodyBytes: 0), handler);
        using var client = CreateClient(server);
        // Larger than Kestrel's 30 MB default request body limit.
        var blob = new string('x', 32 * 1024 * 1024);
        using var response = await client.PostAsync(
            "get_status",
            new StringContent(JsonSerializer.Serialize(new { blob }), Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("get_status", handler.LastRequest?.Action);
        Assert.AreEqual(blob.Length, handler.LastRequest!.Params["blob"].GetString()!.Length);
    }

    [TestMethod]
    public async Task HttpApi_StreamsBase64MediaToTemporaryFileForTheAction()
    {
        var media = new byte[3 * 1024 * 1024 + 7];
        new Random(7).NextBytes(media);
        string? path = null;
        byte[]? received = null;
        var handler = new DelegateOneBotActionHandler((request, _) =>
        {
            var file = request.Params["message"][0].GetProperty("data").GetProperty("file").GetString()!;
            path = new Uri(file).LocalPath;
            received = File.ReadAllBytes(path);
            return Task.FromResult(OneBotResponse<object?>.Ok(null, request.Echo));
        });
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), handler);
        using var client = CreateClient(server);
        var body = JsonSerializer.Serialize(new
        {
            group_id = 1,
            message = new[] { new { type = "image", data = new { file = "base64://" + Convert.ToBase64String(media) } } },
        });
        using var response = await client.PostAsync("send_group_msg", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"status\":\"ok\"");
        CollectionAssert.AreEqual(media, received);
        Assert.IsFalse(File.Exists(path), "The temporary media file should be removed after the action.");
    }

    [TestMethod]
    public async Task AsyncAction_KeepsStreamedMediaUntilBackgroundWorkFinishes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var media = new byte[256 * 1024 + 3];
        new Random(11).NextBytes(media);
        var facade = new GatedSendFacade();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), new ShiroBot.Plugin.OneBotServer.Actions.OneBotActionDispatcher(facade));
        using var client = CreateClient(server);
        var body = JsonSerializer.Serialize(new
        {
            group_id = 1,
            message = new[] { new { type = "image", data = new { file = "base64://" + Convert.ToBase64String(media) } } },
        });
        using var response = await client.PostAsync("send_group_msg_async", new StringContent(body, Encoding.UTF8, "application/json"), timeout.Token);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(timeout.Token), "\"status\":\"async\"");

        // The HTTP action has completed; the background send must still see the media file.
        facade.Gate.TrySetResult();
        CollectionAssert.AreEqual(media, await facade.Received.Task.WaitAsync(timeout.Token));
    }

    private sealed class GatedSendFacade : ShiroBot.Plugin.OneBotServer.Bridges.OneBotContextFacadeBase
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<byte[]> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<string> SendAsync(ShiroBot.SDK.Models.Channel channel,
            IReadOnlyList<ShiroBot.SDK.Models.MessageSegment> message, CancellationToken cancellationToken = default)
        {
            await Gate.Task.WaitAsync(cancellationToken);
            try
            {
                var file = message.SelectMany(segment => segment.GetType().GetProperties()
                        .Where(property => property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
                        .Select(property => property.GetValue(segment) as string))
                    .First(value => value?.StartsWith("file://", StringComparison.Ordinal) == true)!;
                Received.TrySetResult(await File.ReadAllBytesAsync(new Uri(file).LocalPath, cancellationToken));
            }
            catch (Exception exception)
            {
                Received.TrySetException(exception);
            }
            return "1";
        }
    }

    [TestMethod]
    public async Task HttpEventPoster_SignsRequestAndDispatchesQuickOperation()
    {
        var http = new RecordingHttpHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"reply\":\"pong\"}", Encoding.UTF8, "application/json"),
            },
        };
        using var client = new HttpClient(http);
        var quickOperations = new RecordingQuickOperationHandler();
        var poster = new OneBotHttpEventPoster(
            client,
            new OneBotHttpEventPostOptions([new Uri("https://example.test/events")], "token", "secret", "10001"),
            quickOperations);

        await poster.PostAsync(new { post_type = "message", message = "hello" });

        Assert.IsNotNull(http.Request);
        Assert.AreEqual("Bearer", http.Request.AuthorizationScheme);
        Assert.AreEqual("token", http.Request.AuthorizationParameter);
        Assert.AreEqual("10001", http.Request.SelfId);
        Assert.AreEqual(
            OneBotTransportProtocol.ComputeHmacSha1("secret", http.Request.Body),
            http.Request.Signature);
        Assert.AreEqual("message", quickOperations.Event.GetProperty("post_type").GetString());
        Assert.AreEqual("pong", quickOperations.Operation.GetProperty("reply").GetString());
    }

    [TestMethod]
    public async Task ForwardWebSocket_ApiRoleExposesHeadersAndPreservesEcho()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", "secret"), handler);
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer secret");
        var endpoint = new Uri(server.Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/api");

        await socket.ConnectAsync(endpoint, CancellationToken.None);
        var request = Encoding.UTF8.GetBytes("{\"action\":\"get_status\",\"params\":{},\"echo\":{\"id\":7}}");
        await socket.SendAsync(request, WebSocketMessageType.Text, true, CancellationToken.None);
        var buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
        using var response = JsonDocument.Parse(buffer.AsMemory(0, result.Count));

        var responseHeaders = socket.HttpResponseHeaders;
        Assert.IsNotNull(responseHeaders);
        Assert.AreEqual("10001", responseHeaders["X-Self-ID"].Single());
        Assert.AreEqual("API", responseHeaders["X-Client-Role"].Single());
        Assert.AreEqual("get_status", handler.LastRequest?.Action);
        Assert.AreEqual(7, response.RootElement.GetProperty("echo").GetProperty("id").GetInt32());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    [TestMethod]
    public async Task ForwardWebSocket_EventAndUniversalRolesImmediatelyReceiveConnectLifecycleAndHeartbeatStatus()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), handler);
        foreach (var path in new[] { string.Empty, "/event" })
        {
            using var socket = new ClientWebSocket();
            var endpoint = new Uri(server.Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal) + path);

            await socket.ConnectAsync(endpoint, CancellationToken.None);
            using var lifecycle = await ReceiveJsonAsync(socket);
            await server.PublishHeartbeatAsync(15000);
            using var heartbeat = await ReceiveJsonAsync(socket);

            Assert.AreEqual("lifecycle", lifecycle.RootElement.GetProperty("meta_event_type").GetString());
            Assert.AreEqual("connect", lifecycle.RootElement.GetProperty("sub_type").GetString());
            Assert.AreEqual(JsonValueKind.Number, lifecycle.RootElement.GetProperty("self_id").ValueKind);
            Assert.IsTrue(heartbeat.RootElement.GetProperty("status").GetProperty("online").GetBoolean());
            Assert.IsTrue(heartbeat.RootElement.GetProperty("status").GetProperty("good").GetBoolean());
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task ForwardWebSocket_ClosesOversizedMessageWithMessageTooBig()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", MaxWebSocketMessageBytes: 16), handler);
        using var socket = new ClientWebSocket();
        var endpoint = new Uri(server.Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/api");

        await socket.ConnectAsync(endpoint, CancellationToken.None);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"action\":\"get_status\",\"params\":{}}"), WebSocketMessageType.Text, true, CancellationToken.None);
        var result = await socket.ReceiveAsync(new byte[128], CancellationToken.None);

        Assert.AreEqual(WebSocketMessageType.Close, result.MessageType);
        Assert.AreEqual(WebSocketCloseStatus.MessageTooBig, result.CloseStatus);
        Assert.IsNull(handler.LastRequest);
    }

    [TestMethod]
    public async Task ForwardWebSocket_ZeroLimitRelaysLargeMessageWithoutClosingIt()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001", MaxWebSocketMessageBytes: 0), handler);
        using var socket = new ClientWebSocket();
        var endpoint = new Uri(server.Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/api");
        await socket.ConnectAsync(endpoint, CancellationToken.None);
        var blob = new string('x', 64 * 1024);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "get_status", @params = new { blob }, echo = 9 });

        await socket.SendAsync(request, WebSocketMessageType.Text, true, CancellationToken.None);
        using var response = await ReceiveJsonAsync(socket);

        Assert.AreEqual(0, response.RootElement.GetProperty("retcode").GetInt32());
        Assert.AreEqual(9, response.RootElement.GetProperty("echo").GetInt32());
        Assert.AreEqual(blob.Length, handler.LastRequest!.Params["blob"].GetString()!.Length);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    [TestMethod]
    public async Task ForwardWebSocket_RecoversAfterMalformedMediaInFragmentedMessage()
    {
        var handler = new RecordingActionHandler();
        await using var server = await OneBotKestrelServer.StartAsync(
            new OneBotServerOptions(["http://127.0.0.1:0"], "10001"), handler);
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var endpoint = new Uri(server.Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/api");
        await socket.ConnectAsync(endpoint, timeout.Token);

        var invalidStart = Encoding.UTF8.GetBytes("""{"action":"send_msg","params":{"message":{"type":"image","data":{"file":"base64://!""" +
            new string('!', 16 * 1024));
        await socket.SendAsync(invalidStart, WebSocketMessageType.Text, false, timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("\"}}}}"), WebSocketMessageType.Text, true, timeout.Token);
        using var invalid = await ReceiveJsonAsync(socket);
        Assert.AreEqual(1400, invalid.RootElement.GetProperty("retcode").GetInt32());
        Assert.IsNull(handler.LastRequest);

        var valid = """{"action":"send_msg","params":{"message":{"type":"image","data":{"file":"base64://AQID"}}},"echo":17}"""u8.ToArray();
        await socket.SendAsync(valid, WebSocketMessageType.Text, true, timeout.Token);
        using var accepted = await ReceiveJsonAsync(socket);
        Assert.AreEqual(0, accepted.RootElement.GetProperty("retcode").GetInt32());
        Assert.AreEqual(17, accepted.RootElement.GetProperty("echo").GetInt32());
        var path = handler.LastRequest!.Params["message"].GetProperty("data").GetProperty("file").GetString();
        Assert.IsTrue(new Uri(path!).IsFile);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
    }

    [DataTestMethod]
    [DataRow(OneBotWebSocketRole.Event)]
    [DataRow(OneBotWebSocketRole.Universal)]
    public async Task ReverseWebSocket_EventAndUniversalRolesImmediatelySendConnectLifecycle(OneBotWebSocketRole role)
    {
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/reverse", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
            received.TrySetResult(document.RootElement.Clone());
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/reverse");
        var client = new OneBotReverseWebSocketClient(
            new OneBotReverseWebSocketOptions(endpoint, "10001", role),
            new RecordingActionHandler());

        await client.RunConnectionAsync(CancellationToken.None);
        var lifecycle = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual("lifecycle", lifecycle.GetProperty("meta_event_type").GetString());
        Assert.AreEqual("connect", lifecycle.GetProperty("sub_type").GetString());
        Assert.AreEqual(10001L, lifecycle.GetProperty("self_id").GetInt64());
    }

    [TestMethod]
    public async Task ReverseWebSocket_WriterFailureEndsConnectionAndReleasesPendingPublish()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new FailingSendWebSocket();
        var client = new OneBotReverseWebSocketClient(
            new OneBotReverseWebSocketOptions(new Uri("ws://localhost/reverse"), "10001", OneBotWebSocketRole.Universal,
                SocketQueueCapacity: 1),
            new RecordingActionHandler());

        var connection = client.RunConnectedAsync(socket, timeout.Token);
        await socket.ReceiveStarted.Task.WaitAsync(timeout.Token);
        await socket.SendStarted.Task.WaitAsync(timeout.Token);

        await client.PublishEventAsync(new { post_type = "message" }, timeout.Token);
        var pendingPublish = client.PublishEventAsync(new { post_type = "message" }, timeout.Token);
        Assert.IsFalse(pendingPublish.IsCompleted);

        socket.FailSend.SetResult();

        await pendingPublish.WaitAsync(timeout.Token);
        var failure = await Assert.ThrowsExceptionAsync<WebSocketException>(() => connection.WaitAsync(timeout.Token));
        Assert.AreEqual("Test send failure", failure.Message);
        Assert.AreEqual(WebSocketState.Aborted, socket.State);
        await client.PublishEventAsync(new { post_type = "message" }, timeout.Token);
    }

    [TestMethod]
    public async Task ReverseWebSocket_ReconnectsAndPublishesEventsOnTheNewSocket()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/reverse", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer, timeout.Token); // connect lifecycle
            if (Interlocked.Increment(ref connections) == 1)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                return;
            }

            reconnected.TrySetResult();
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            received.TrySetResult(document.RootElement.GetProperty("post_type").GetString());
        });
        await app.StartAsync(timeout.Token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/reverse");
        var client = new OneBotReverseWebSocketClient(
            new OneBotReverseWebSocketOptions(endpoint, "10001", OneBotWebSocketRole.Universal,
                ReconnectDelay: TimeSpan.FromMilliseconds(10)),
            new RecordingActionHandler());

        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var run = client.RunAsync(shutdown.Token);
        try
        {
            await reconnected.Task.WaitAsync(timeout.Token);
            await client.PublishEventAsync(new { post_type = "message" }, timeout.Token);
            Assert.AreEqual("message", await received.Task.WaitAsync(timeout.Token));
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await run.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
        }
    }

    [TestMethod]
    public async Task ReverseWebSocket_AnswersImageSendBeforeBlockedForwardTimesOut()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var unblock = new ManualResetEventSlim();
        var actionCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateOneBotActionHandler((request, cancellationToken) =>
        {
            if (request.Action == "send_group_forward_msg")
            {
                using var registration = cancellationToken.Register(() => actionCancelled.TrySetResult());
                unblock.Wait(timeout.Token);
            }
            return Task.FromResult(OneBotResponse<object?>.Ok(null, request.Echo));
        });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/reverse", async context =>
        {
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.SendAsync("""{"action":"send_group_forward_msg","echo":"forward"}"""u8.ToArray(),
                    WebSocketMessageType.Text, true, timeout.Token);
                await socket.SendAsync("""{"action":"send_group_msg","params":{"group_id":42,"message":[{"type":"image","data":{"file":"test.png"}}]},"echo":"image"}"""u8.ToArray(),
                    WebSocketMessageType.Text, true, timeout.Token);

                var buffer = new byte[4096];
                var result = await socket.ReceiveAsync(buffer, timeout.Token);
                using var success = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                Assert.AreEqual(0, success.RootElement.GetProperty("retcode").GetInt32());
                Assert.AreEqual("image", success.RootElement.GetProperty("echo").GetString());
                result = await socket.ReceiveAsync(buffer, timeout.Token);
                using var failure = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                Assert.AreEqual(1500, failure.RootElement.GetProperty("retcode").GetInt32());
                Assert.AreEqual("forward", failure.RootElement.GetProperty("echo").GetString());
                StringAssert.Contains(failure.RootElement.GetProperty("message").GetString(), "timed out");

                await actionCancelled.Task.WaitAsync(timeout.Token);
                unblock.Set();
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                verified.TrySetResult();
            }
            catch (Exception exception)
            {
                unblock.Set();
                verified.TrySetException(exception);
            }
        });
        await app.StartAsync(timeout.Token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/reverse");
        var client = new OneBotReverseWebSocketClient(
            new OneBotReverseWebSocketOptions(endpoint, "10001", OneBotWebSocketRole.Api),
            handler, TimeSpan.FromMilliseconds(500));

        await client.RunConnectionAsync(timeout.Token);
        await verified.Task.WaitAsync(timeout.Token);
    }

    [TestMethod]
    public async Task MediaActionTimeoutReleasesSlotsWithoutDelayingQueries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateOneBotActionHandler(async (request, token) =>
        {
            if (request.Action == "send_group_msg")
            {
                if (Interlocked.Increment(ref entered) == 4) allEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return OneBotResponse<object?>.Ok(null, request.Echo);
        });
        var executor = new OneBotActionExecutor(handler, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var media = new OneBotActionRequest("send_group_msg", new Dictionary<string, JsonElement>(), null);
        var query = media with { Action = "get_status" };
        var running = Enumerable.Range(0, 4).Select(_ => executor.ExecuteAsync(media, timeout.Token)).ToArray();
        await allEntered.Task.WaitAsync(timeout.Token);

        Assert.AreEqual(0, (await executor.ExecuteAsync(query, timeout.Token)).RetCode);
        Assert.IsTrue(running.All(task => !task.IsCompleted));
        var queued = executor.ExecuteAsync(media, timeout.Token);
        await Task.Delay(100, timeout.Token);
        Assert.IsFalse(queued.IsCompleted, "A fifth media action should wait for a slot instead of failing.");
        foreach (var result in await Task.WhenAll(running).WaitAsync(timeout.Token))
            StringAssert.Contains(result.Message, "timed out");
        Assert.AreNotEqual(0, (await queued.WaitAsync(timeout.Token)).RetCode);

        var subsequent = media with { Action = "send_group_forward_msg" };
        OneBotResponse<object?> response;
        do
        {
            response = await executor.ExecuteAsync(subsequent, timeout.Token);
            if (response.RetCode != 0) await Task.Delay(10, timeout.Token);
        } while (response.RetCode != 0);
    }

    [TestMethod]
    public async Task MergedForwards_LeaveAMediaSlotForAnIndependentImage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = 0;
        var handler = new DelegateOneBotActionHandler(async (request, token) =>
        {
            if (request.Action == "send_group_forward_msg")
            {
                if (Interlocked.Increment(ref forwarding) == 3) started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return OneBotResponse<object?>.Ok(null, request.Echo);
        });
        var executor = new OneBotActionExecutor(handler);
        var forward = new OneBotActionRequest("send_group_forward_msg", new Dictionary<string, JsonElement>(), null);
        var image = forward with { Action = "send_group_msg" };
        var running = Enumerable.Range(0, 3).Select(_ => executor.ExecuteAsync(forward, timeout.Token)).ToArray();
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            var queuedForward = executor.ExecuteAsync(forward, timeout.Token);
            Assert.AreEqual(0, (await executor.ExecuteAsync(image, timeout.Token)).RetCode);
            Assert.IsTrue(running.All(task => !task.IsCompleted));
            Assert.IsFalse(queuedForward.IsCompleted, "A fourth merged forward should wait for a forward slot.");
            running = [.. running, queuedForward];
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(running);
        }
        Assert.IsTrue(running.All(task => task.Result.RetCode == 0));
        Assert.AreEqual(0, (await executor.ExecuteAsync(forward, timeout.Token)).RetCode);
    }

    [TestMethod]
    public async Task MediaActions_QueueForSlotsAndRejectOnlyWhenQueueIsFull()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var handler = new DelegateOneBotActionHandler(async (request, token) =>
        {
            Interlocked.Increment(ref entered);
            await release.Task.WaitAsync(token);
            return OneBotResponse<object?>.Ok(null, request.Echo);
        });
        var executor = new OneBotActionExecutor(handler);
        var media = new OneBotActionRequest("upload_group_file", new Dictionary<string, JsonElement>(), null);
        // 4 running + 16 queued fit; the 21st exceeds the queue.
        var accepted = Enumerable.Range(0, 20).Select(_ => executor.ExecuteAsync(media, timeout.Token)).ToArray();
        while (Volatile.Read(ref entered) < 4) await Task.Delay(10, timeout.Token);
        await Task.Delay(100, timeout.Token);
        Assert.AreEqual(4, Volatile.Read(ref entered));
        StringAssert.Contains((await executor.ExecuteAsync(media, timeout.Token)).Message, "still running");

        release.TrySetResult();
        foreach (var result in await Task.WhenAll(accepted).WaitAsync(timeout.Token))
            Assert.AreEqual(0, result.RetCode);
        Assert.AreEqual(20, Volatile.Read(ref entered));
    }

    private static HttpClient CreateClient(OneBotKestrelServer server)
    {
        var address = server.Addresses.Single();
        return new HttpClient { BaseAddress = new Uri(address.EndsWith('/') ? address : address + "/") };
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket socket, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        Assert.AreEqual(WebSocketMessageType.Text, result.MessageType);
        return JsonDocument.Parse(buffer.AsMemory(0, result.Count));
    }

    private sealed class FailingSendWebSocket : WebSocket
    {
        private WebSocketState state = WebSocketState.Open;

        public TaskCompletionSource ReceiveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FailSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => state;

        public override void Abort() => state = WebSocketState.Aborted;
        public override void Dispose() { }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            ReceiveStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Expected receive to be canceled");
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SendStarted.SetResult();
            await FailSend.Task.WaitAsync(cancellationToken);
            throw new WebSocketException("Test send failure");
        }
    }

    private sealed class RecordingActionHandler : IOneBotActionHandler
    {
        public IReadOnlyCollection<string> Actions { get; } = ["send_msg", "get_status"];
        public OneBotActionRequest? LastRequest { get; private set; }
        public Func<OneBotActionRequest, OneBotResponse<object?>> Response { get; init; } =
            request => OneBotResponse<object?>.Ok(new { action = request.Action }, request.Echo);

        public Task<OneBotResponse<object?>> HandleAsync(OneBotActionRequest request, CancellationToken cancellationToken)
        {
            // Request JSON is only valid for the duration of the action; keep a copy for assertions.
            LastRequest = request with { Params = request.Params.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()), Echo = request.Echo?.Clone() };
            return Task.FromResult(Response(request));
        }
    }

    private sealed class ChunkedJsonContent : HttpContent
    {
        private readonly byte[] body;

        public ChunkedJsonContent(string body)
        {
            this.body = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await stream.WriteAsync(body);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

    }

    private sealed class RecordingQuickOperationHandler : IOneBotQuickOperationHandler
    {
        public JsonElement Event { get; private set; }
        public JsonElement Operation { get; private set; }

        public Task HandleAsync(JsonElement @event, JsonElement operation, CancellationToken cancellationToken)
        {
            Event = @event.Clone();
            Operation = operation.Clone();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public required HttpResponseMessage Response { get; init; }
        public RecordedRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = new RecordedRequest(
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Headers.GetValues("X-Self-ID").Single(),
                request.Headers.GetValues("X-Signature").Single(),
                await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            return Response;
        }
    }

    private sealed record RecordedRequest(
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string SelfId,
        string Signature,
        byte[] Body);
}
