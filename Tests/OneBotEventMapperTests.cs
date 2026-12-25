using System.Text.Json;
using ShiroBot.Model.QQ;
using ShiroBot.Plugin.OneBotServer.Configuration;
using ShiroBot.Plugin.OneBotServer.Events;
using ShiroBot.Plugin.OneBotServer.Infrastructure;
using ShiroBot.Plugin.OneBotServer.Protocol;
using ShiroBot.SDK.Models;

namespace ShiroBot.Plugin.OneBotServer.Tests;

[TestClass]
public sealed class OneBotEventMapperTests
{
    private static readonly OneBotEventFormatConfig Format = new() { UseArrayMessage = true };

    [TestMethod]
    public void Map_FlashTransferProgressAndCompletionKeepOneBotNoticeShape()
    {
        var update = new QFlashFileTransfer
        {
            State = QFlashTransferState.Downloading,
            FileSetId = "file-set",
            TransferredSize = 32,
            TotalSize = 64,
            RemainingTime = TimeSpan.FromSeconds(2),
            Files = [new("sample.txt", 64)]
        };
        OneBotEvent Map(QFlashFileTransfer raw) => OneBotEventMapper.Map(new PlatformEvent
        {
            Platform = "qq",
            SelfId = "10001",
            Kind = QEventKinds.FlashFileTransfer,
            Raw = raw
        }, Format);
        var progress = Map(update);
        Assert.AreEqual("flash_file", progress.NoticeType);
        Assert.AreEqual("downloading", progress.SubType);
        Assert.AreEqual(32L, progress.Data["downloaded_size"]);
        Assert.AreEqual(2L, progress.Data["remain_seconds"]);

        var completed = Map(update with
        {
            State = QFlashTransferState.Downloaded,
            Files = [new("sample.txt", 64) { Path = "/tmp/sample.txt" }]
        });
        Assert.AreEqual("downloaded", completed.SubType);
        var files = JsonSerializer.SerializeToElement(completed.Data["files"]);
        Assert.AreEqual("/tmp/sample.txt", files[0].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task MapAsync_MessageUsesProtocolTimeNumericSelfIdMessageSentAndRegisteredId()
    {
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(1_700_000_001);
        var raw = new QFriendMessage
        {
            PeerId = "20002",
            MessageId = "30003",
            SenderId = "10001",
            Time = timestamp,
            Friend = new QFriend { UserId = "20002", Nickname = "friend" }
        };
        var message = new MessageEvent
        {
            Platform = "qq",
            SelfId = "10001",
            Raw = raw,
            MessageId = "30003",
            Channel = Channel.Direct("20002"),
            Sender = new User("10001") { Name = "bot" },
            Segments = [new TextSegment("hello")],
            Timestamp = timestamp
        };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ids.json");
        try
        {
            using var registry = await MessageIdRegistry.OpenAsync(path);

            var mapped = await OneBotEventMapper.MapAsync(message, Format, registry);

            Assert.AreEqual(1_700_000_001L, mapped.Time);
            Assert.AreEqual(10001L, mapped.SelfId);
            Assert.AreEqual("message_sent", mapped.PostType);
            Assert.AreEqual(20002L, mapped.Data["target_id"]);
            Assert.AreEqual(1, mapped.Data["message_id"]);
            Assert.AreEqual(30003L, mapped.Data["message_seq"]);
            Assert.AreEqual(30003L, mapped.Data["real_id"]);
            Assert.AreEqual(14, mapped.Data["font"]);
            Assert.AreEqual("array", mapped.Data["message_format"]);
            Assert.AreEqual("normal", mapped.Data["status"]);
            Assert.IsTrue(registry.TryResolve(1, out var reference));
            Assert.AreEqual(new OneBotMessageReference(MessageScene.Friend, 20002, 30003), reference);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(mapped));
            Assert.AreEqual(JsonValueKind.Number, json.RootElement.GetProperty("self_id").ValueKind);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestMethod]
    public async Task MapAsync_GroupMessageIncludesFullLlbSenderAndSequenceFields()
    {
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(1_798_217_431);
        var raw = new QGroupMessage
        {
            PeerId = "302374225",
            MessageId = "24038",
            SenderId = "2978070909",
            Time = timestamp,
            Group = new QGroup { GroupId = "302374225", GroupName = "test-group" },
            GroupMember = new QGroupMember
            {
                GroupId = "302374225",
                UserId = "2978070909",
                Nickname = "小可莉",
                Card = "",
                Title = "头衔",
                Level = 100,
                Role = QGroupRole.Member
            }
        };
        var message = new MessageEvent
        {
            Platform = "qq",
            SelfId = "2978070909",
            Raw = raw,
            MessageId = "24038",
            Channel = Channel.Group("302374225") with { Name = "test-group" },
            Sender = new User("2978070909") { Name = "小可莉" },
            Member = new Member(new User("2978070909") { Name = "小可莉" }) { Role = MemberRole.Member },
            Segments = [new TextSegment("q")],
            Timestamp = timestamp
        };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ids.json");
        try
        {
            using var registry = await MessageIdRegistry.OpenAsync(path);

            var mapped = await OneBotEventMapper.MapAsync(message, Format, registry);

            Assert.AreEqual("message_sent", mapped.PostType);
            Assert.AreEqual("group", mapped.MessageType);
            Assert.AreEqual("normal", mapped.SubType);
            Assert.AreEqual(1, mapped.Data["message_id"]);
            Assert.AreEqual(24038L, mapped.Data["message_seq"]);
            Assert.AreEqual(24038L, mapped.Data["real_id"]);
            Assert.AreEqual(14, mapped.Data["font"]);
            Assert.AreEqual("array", mapped.Data["message_format"]);
            Assert.AreEqual("normal", mapped.Data["status"]);
            Assert.AreEqual("test-group", mapped.Data["group_name"]);
            Assert.AreEqual("q", mapped.Data["raw_message"]);
            var sender = JsonSerializer.SerializeToElement(mapped.Data["sender"]);
            Assert.AreEqual(2978070909L, sender.GetProperty("user_id").GetInt64());
            Assert.AreEqual("小可莉", sender.GetProperty("nickname").GetString());
            Assert.AreEqual("", sender.GetProperty("card").GetString());
            Assert.AreEqual("member", sender.GetProperty("role").GetString());
            Assert.AreEqual("100", sender.GetProperty("level").GetString());
            Assert.AreEqual("头衔", sender.GetProperty("title").GetString());
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestMethod]
    public void Map_OmitsRawMessageWhenIncludeRawMessageIsDisabled()
    {
        var message = new MessageEvent
        {
            Platform = "qq",
            SelfId = "10001",
            MessageId = "12",
            Channel = Channel.Group("34"),
            Sender = new User("56") { Name = "user" },
            Segments = [new TextSegment("hello")]
        };

        var withoutRaw = OneBotEventMapper.Map(message, new OneBotEventFormatConfig { IncludeRawMessage = false });
        Assert.IsFalse(withoutRaw.Data.ContainsKey("raw_message"));

        var withRaw = OneBotEventMapper.Map(message, new OneBotEventFormatConfig { IncludeRawMessage = true });
        Assert.AreEqual("hello", withRaw.Data["raw_message"]);
    }

    [TestMethod]
    public void Map_RejectsNonnumericSelfId()
    {
        Assert.ThrowsException<NotSupportedException>(() => OneBotEventMapper.Map(new FriendRequestEvent
        {
            Platform = "test",
            SelfId = "not-a-number",
            UserId = "42"
        }, Format));
    }

    [TestMethod]
    public void Map_GroupFilePrefersRawQqFileIdAndEmitsFileAlias()
    {
        const string fileId = "/2052811f-933c-4e61-8597-781769c47a0a";
        var raw = new QGroupMessage
        {
            PeerId = "915449089",
            MessageId = "123",
            SenderId = "1034028486",
            Group = new QGroup { GroupId = "915449089", GroupName = "test" },
            GroupMember = new QGroupMember { GroupId = "915449089", UserId = "1034028486", Nickname = "user" },
            Segments = [new QIncomingFile(fileId, "283622490.json", 929603)]
        };
        var message = new MessageEvent
        {
            Platform = "qq",
            SelfId = "3900952625",
            Raw = raw,
            MessageId = "123",
            Channel = Channel.Group("915449089"),
            Sender = new User("1034028486"),
            Segments = [new FileSegment(string.Empty) { FileName = "283622490.json", FileSize = 929603 }]
        };

        var mapped = OneBotEventMapper.Map(message, Format);
        Assert.IsInstanceOfType(mapped.Data["message"], typeof(OneBotSegment[]));
        var segment = ((OneBotSegment[])mapped.Data["message"]!).Single();

        Assert.AreEqual("file", segment.Type);
        Assert.AreEqual(fileId, segment.Data["file_id"]);
        Assert.AreEqual("283622490.json", segment.Data["file"]);
        Assert.AreEqual("283622490.json", segment.Data["name"]);
        Assert.AreEqual("929603", segment.Data["file_size"]);
    }

    [TestMethod]
    public void Map_GenericFileUsesResourceIdWhenUriIsEmpty()
    {
        const string fileId = "/file-id";
        var mapped = OneBotEventMapper.Map(new MessageEvent
        {
            Platform = "test",
            SelfId = "1",
            MessageId = "2",
            Channel = Channel.Group("3"),
            Sender = new User("4"),
            Segments = [new FileSegment(string.Empty) { ResourceId = fileId, FileName = "file.json", FileSize = 42 }]
        }, Format);
        Assert.IsInstanceOfType(mapped.Data["message"], typeof(OneBotSegment[]));
        var segment = ((OneBotSegment[])mapped.Data["message"]!).Single();

        Assert.AreEqual(fileId, segment.Data["file_id"]);
        Assert.AreEqual("file.json", segment.Data["file"]);
        Assert.AreEqual("42", segment.Data["file_size"]);
    }

    [TestMethod]
    public void Map_RejectsInvalidTopLevelSelfIdEvenWhenRawPayloadHasOne()
    {
        var source = Platform(new QGroupDisband { SelfId = "10001", GroupId = "10", OperatorId = "20" }) with { SelfId = "invalid" };

        Assert.ThrowsException<NotSupportedException>(() => OneBotEventMapper.Map(source, Format));
    }

    [TestMethod]
    public async Task MapAsync_QqNoticesUsePayloadTimeAndRegisterEveryOneBotMessageReference()
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(1_700_000_002);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ids.json");
        try
        {
            using var registry = await MessageIdRegistry.OpenAsync(path);
            var recall = await OneBotEventMapper.MapAsync(Platform(new QMessageRecall
            {
                Time = time, SelfId = "10001", Scene = QMessageScene.Group, PeerId = "10", MessageId = "20", SenderId = "30", OperatorId = "40"
            }), Format, registry);
            var reaction = await OneBotEventMapper.MapAsync(Platform(new QGroupMessageReaction
            {
                Time = time, SelfId = "10001", GroupId = "11", UserId = "31", MessageId = "21", FaceId = "128", IsAdd = false
            }), Format, registry);
            var essence = await OneBotEventMapper.MapAsync(Platform(new QGroupEssenceMessageChange
            {
                Time = time, SelfId = "10001", GroupId = "12", MessageId = "22", OperatorId = "42", IsSet = true
            }), Format, registry);

            Assert.AreEqual(1_700_000_002L, recall.Time);
            Assert.AreEqual(1, recall.Data["message_id"]);
            Assert.AreEqual(2, reaction.Data["message_id"]);
            Assert.AreEqual(3, essence.Data["message_id"]);
            Assert.AreEqual(false, reaction.Data["is_add"]);
            var likes = (Dictionary<string, object?>[])reaction.Data["likes"]!;
            Assert.AreEqual("128", likes.Single()["code"]);
            Assert.AreEqual(3, registry.Count);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestMethod]
    public void Map_ProtocolSpecificNoticesHaveExpectedShapes()
    {
        var invited = OneBotEventMapper.Map(Platform(new QGroupJoinRequest
        {
            SelfId = "10001", GroupId = "10", RequestId = "invite-token", UserId = "30", IsInvited = true
        }), Format);
        var dismissed = OneBotEventMapper.Map(Platform(new QGroupDisband { SelfId = "10001", GroupId = "10", OperatorId = "30" }), Format);
        var wholeMute = OneBotEventMapper.Map(Platform(new QGroupWholeMute { SelfId = "10001", GroupId = "10", OperatorId = "30", IsMute = true }), Format);
        var nudge = OneBotEventMapper.Map(Platform(new QGroupNudge { SelfId = "10001", GroupId = "10", SenderId = "30", ReceiverId = "40" }), Format);
        var kicked = OneBotEventMapper.Map(Platform(new QGroupMemberDecrease { SelfId = "10001", GroupId = "10", UserId = "10001", OperatorId = "30" }), Format);

        Assert.AreEqual("invite", invited.SubType);
        Assert.AreEqual("group_dismiss", dismissed.NoticeType);
        Assert.AreEqual(30L, dismissed.Data["operator_id"]);
        Assert.AreEqual(0L, wholeMute.Data["user_id"]);
        Assert.AreEqual(30L, wholeMute.Data["operator_id"]);
        Assert.AreEqual(0L, wholeMute.Data["duration"]);
        Assert.AreEqual(40L, nudge.Data["target_id"]);
        Assert.AreEqual("kick_me", kicked.SubType);
    }

    [TestMethod]
    public void Map_GroupUploadNoticeMatchesLLOneBotShape()
    {
        var mapped = OneBotEventMapper.Map(Platform(new QGroupFileUpload
        {
            SelfId = "10001", GroupId = "915449089", UserId = "1034028486", FileId = "/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8", FileName = "283622490.json", FileSize = 929603
        }), Format);

        Assert.AreEqual("group_upload", mapped.NoticeType);
        var file = (Dictionary<string, object?>)mapped.Data["file"]!;
        Assert.AreEqual("/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8", file["id"]);
        Assert.AreEqual("/c3cb6ca9-f3cd-4585-be1a-b1cce23420d8", file["fid"]);
        Assert.AreEqual("283622490.json", file["name"]);
        Assert.AreEqual(929603L, file["size"]);
        Assert.AreEqual(0, file["busid"]);
    }

    [TestMethod]
    public void Map_MarketFaceUsesLLOneBotMfaceSegmentType()
    {
        var raw = new QGroupMessage
        {
            PeerId = "3",
            MessageId = "1",
            SenderId = "4",
            Group = new QGroup { GroupId = "3", GroupName = "g" },
            GroupMember = new QGroupMember { GroupId = "3", UserId = "4", Nickname = "u" },
            Segments = [new QIncomingMarketFace("emoji-id", "https://example.test/e.gif") { EmojiPackageId = 7, Key = "k", Summary = "s" }]
        };
        var mapped = OneBotEventMapper.Map(new MessageEvent
        {
            Platform = "qq", SelfId = "1", Raw = raw, MessageId = "1",
            Channel = Channel.Group("3"), Sender = new User("4"),
            Segments = [],
        }, Format);

        Assert.IsInstanceOfType(mapped.Data["message"], typeof(OneBotSegment[]));
        var segment = ((OneBotSegment[])mapped.Data["message"]!).Single();
        Assert.AreEqual("mface", segment.Type);
        Assert.AreEqual("emoji-id", segment.Data["emoji_id"]);
        Assert.AreEqual(7, segment.Data["emoji_package_id"]);
        Assert.AreEqual("k", segment.Data["key"]);
    }

    [TestMethod]
    public void Map_MessageDeletedDistinguishesPrivateAndGroupRecall()
    {
        var privateRecall = OneBotEventMapper.Map(new MessageDeletedEvent
        {
            Platform = "qq", SelfId = "10001", MessageId = "1", Channel = Channel.Direct("20"), SenderId = "20"
        }, Format);
        var groupRecall = OneBotEventMapper.Map(new MessageDeletedEvent
        {
            Platform = "qq", SelfId = "10001", MessageId = "2", Channel = Channel.Group("30"), SenderId = "20"
        }, Format);

        Assert.AreEqual("friend_recall", privateRecall.NoticeType);
        Assert.IsFalse(privateRecall.Data.ContainsKey("group_id"));
        Assert.AreEqual("group_recall", groupRecall.NoticeType);
        Assert.AreEqual(30L, groupRecall.Data["group_id"]);
    }

    [TestMethod]
    public async Task MapAsync_GenericMessageAndRecallRegisterNumericReferences()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ids.json");
        try
        {
            using var registry = await MessageIdRegistry.OpenAsync(path);
            var message = new MessageEvent
            {
                Platform = "qq", SelfId = "1", MessageId = "20", Channel = Channel.Group("10"),
                Sender = new User("2"), Segments = [], Timestamp = DateTimeOffset.FromUnixTimeSeconds(1)
            };
            var recall = new MessageDeletedEvent
            {
                Platform = "qq", SelfId = "1", MessageId = "21", Channel = Channel.Direct("2")
            };

            var mappedMessage = await OneBotEventMapper.MapAsync(message, Format, registry);
            var mappedRecall = await OneBotEventMapper.MapAsync(recall, Format, registry);

            Assert.AreEqual(1, mappedMessage.Data["message_id"]);
            Assert.AreEqual(2, mappedRecall.Data["message_id"]);
            Assert.IsTrue(registry.TryResolve(2, out var reference));
            Assert.AreEqual(new OneBotMessageReference(MessageScene.Friend, 2, 21), reference);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestMethod]
    public void Map_RejectsOpaqueOfficialAndQQIdentifiersAtTheProtocolBoundary()
    {
        var official = Platform(new QGroupInvitation
        {
            SelfId = "self-openid", GroupId = "group-openid", InitiatorId = "user-openid", InvitationId = "opaque-token"
        });

        Assert.ThrowsException<NotSupportedException>(() => OneBotEventMapper.Map(official, Format));

        var numeric = Platform(new QGroupInvitation
        {
            SelfId = "10001", GroupId = "12345", InitiatorId = "67890", InvitationId = "opaque-token"
        });
        var mapped = OneBotEventMapper.Map(numeric, Format);
        Assert.AreEqual(12345L, mapped.Data["group_id"]);
        Assert.AreEqual(67890L, mapped.Data["user_id"]);

        var opaqueMessage = new MessageEvent
        {
            Platform = "qq", SelfId = "bot-openid", MessageId = "message-openid",
            Channel = Channel.Direct("user-openid"), Sender = new User("user-openid"),
            Segments = [new TextSegment("hello")], Timestamp = DateTimeOffset.UnixEpoch
        };
        Assert.ThrowsException<NotSupportedException>(() => OneBotEventMapper.Map(opaqueMessage, Format));
    }

    [TestMethod]
    public void Map_GroupRequestFlagPreservesTheNativeApprovalCredential()
    {
        var request = new QGroupJoinRequest
        {
            SelfId = "10001", GroupId = "10", UserId = "20", RequestId = "native:join:opaque",
            IsFiltered = true, Comment = "hello", IsInvited = false
        };

        var mapped = OneBotEventMapper.Map(Platform(request), Format);
        var flag = (string)mapped.Data["flag"]!;
        var decoded = RequestFlagCodec.Decode(flag);
        var restored = JsonSerializer.Deserialize<QGroupJoinRequest>(Convert.FromBase64String(decoded.EncodedRequest!));

        Assert.AreEqual(request, restored);
        Assert.AreEqual("add", mapped.SubType);
    }

    private static PlatformEvent Platform(QEventPayload payload) => new()
    {
        Platform = "qq",
        SelfId = payload.SelfId?.ToString(),
        Kind = payload.GetType().Name,
        Raw = payload
    };
}
