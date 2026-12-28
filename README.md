# ShiroBot OneBot Server

`ShiroBot.Plugin.OneBotServer` 将 ShiroBot 已加载适配器的通用消息能力转换为 OneBot 11 服务，并在可用时提供 QQ 扩展能力。

插件支持：

- OneBot 11 HTTP API
- 正向 WebSocket：Universal、API、Event 三种角色
- 反向 WebSocket：Universal 或 API/Event 分离连接
- HTTP POST 事件上报与 HMAC-SHA1 签名
- 生命周期事件和心跳
- CQ 码与 OneBot 消息段
- 持久化 OneBot `message_id` 映射
- HTTP 回调快速操作
- OneBot 11 标准 Action 与 LLOneBot/go-cqhttp 扩展 Action

## 运行要求

- .NET 11
- ShiroBot 1.0.7 或更高版本
- `ShiroBot.Model.QQ` ABI 1.3 或更高兼容版本
- `ShiroBot.SDK` NuGet 1.0.7
- 至少一个已加载的适配器实例

插件本身不连接平台。普通消息 API 使用 SDK 的平台无关模型；群管理、好友、文件和其他 QQ 扩展 action 需要适配器实现相应的可选 SDK 接口，否则会返回明确的 unsupported 错误。

如果当前 Adapter 不支持某项能力，插件会返回正常的 OneBot 失败响应：

```json
{
  "status": "failed",
  "retcode": 1404,
  "data": null,
  "message": "The active adapter does not provide this OneBot capability.",
  "wording": "The active adapter does not provide this OneBot capability."
}
```

插件不会把未实现的能力伪装成成功。

## QQ Model 1.2 扩展

- `forward_group_single_msg` / `forward_friend_single_msg` 接受源 `message_id` 和目标 `group_id` / `user_id`，返回新的 OneBot `message_id`。
- `get_online_clients` 接受可选 `no_cache`，返回 `clients`。
- `bubble` 消息段接受 `file` 或 `url`，以及可选的 `cover` 或 `thumb`。
- `forward_group_file_to_group` 接受 `group_id`、`file_id`、`target_group_id`、可选 `target_folder_id` 和 `send_message`。目标好友用 `forward_group_file_to_friend` 并传 `user_id`。两个动作均返回 `file_id`。
- `upload_flash_file` 接受 `paths` 数组和可选 `title`。查询和下载分别用 `get_flash_file_info`、`download_flash_file`，接受 `share_link` 或 `file_set_id`。`reshare_flash_file` 接受 `file_set_id`。下载完成由 `flash_file` 通知回传本地路径。
- `send_flash_msg` 接受上传返回的 `file_set_id`（兼容 `fileset_id`）以及 `group_id` 或 `user_id`，发送闪传卡片并返回 `message_id`。此操作需要支持闪传卡片的 QQ 适配器。

## 安装

从 GitHub Release 下载 `ShiroBot.Plugin.OneBotServer.zip`，然后通过 ShiroBot 插件市场或插件上传界面安装。

也可以解压后手动部署：

```text
plugins/
└── OneBotServer/
    └── ShiroBot.Plugin.OneBotServer.dll
```

首次加载后，插件会在自己的配置目录生成 `config.toml`。

## 基础配置

下面是可直接使用的完整 TOML 示例：

```toml
enabled = true
report_self_message = false
host = "127.0.0.1"
port = 5700

# 单实例部署建议显式绑定实例 ID；未填写时仅在宿主恰有一个适配器实例时自动选择。
# instance_id = "qq-main"

# 设为 "0" 时，插件会从当前 QQ Adapter 自动获取登录账号。
self_id = "0"

# 建议对非本机监听设置高强度随机令牌。
access_token = "change-me"

[http]
enabled = true
path = "/"

[forward_web_socket]
enabled = true
path = "/"

[reverse_web_socket]
enabled = false

# 通用反向 WebSocket 地址列表，可填写一个或多个（共用全局 access_token 和 reconnect_delay_seconds）：
universal_urls = ["ws://127.0.0.1:2536/OneBotv11"]

# Universal 与分离模式二选一。分离模式示例：
# api_url = "ws://127.0.0.1:2536/api"
# event_url = "ws://127.0.0.1:2536/event"

reconnect_delay_seconds = 5

# 需要多个独立反向 WebSocket 目标（不同令牌、重连间隔或各自使用 Universal / API+Event 分离）时：
# [[reverse_web_socket_targets]]
# name = "TRSS-Yunzai"
# enabled = true
# universal_url = "ws://127.0.0.1:2536/OneBotv11"
# access_token = "target-token"
# reconnect_delay_seconds = 5

[[http_targets]]
url = "https://example.com/onebot/events"
access_token = "target-token"

# 设置后会发送：X-Signature: sha1=<HMAC-SHA1>
secret = "hmac-secret"
timeout_seconds = 15

[heartbeat]
enabled = true
interval_seconds = 15

[event_format]

# true：message 使用 OneBot 消息段数组。
# false：message 使用 CQ 码字符串。
use_array_message = true
include_raw_message = true
include_raw_payload = false
timezone = "UTC"

[storage]
message_id_registry_path = "data/message-ids.sqlite3"
registry_max_entries = 100000

# 可选。用于签名好友请求和群请求 flag。
# 留空时会使用 access_token 和固定盐派生稳定密钥。
# request_flag_secret = "separate-secret"

retention_days = 7

[limits]
max_web_socket_connections = 32
event_queue_capacity = 1024
```

### 多个适配器实例

开启 HTTP 或正向 WebSocket 时，为每个适配器实例添加一个 `[[instances]]` 并填写 `instance_id`。标准 OneBot 请求没有实例选择字段，同一地址上的每个实例需要独立端口。`host`、`port` 和 `access_token` 可按实例覆盖顶层默认值。请求 flag 密钥、消息 ID 映射和插件存储目录均按实例隔离。实例 ID 是宿主提供的不透明字符串，不需要是 QQ 数字账号。

```toml
[[instances]]
instance_id = "qq-main"
host = "127.0.0.1"
port = 5700
access_token = "main-token"

[[instances]]
instance_id = "qq-alt"
host = "127.0.0.1"
port = 5701
access_token = "alt-token"
```

其他 HTTP、WebSocket、回调和事件格式选项仍可使用顶层配置。配置引用未加载/已移除的适配器实例时会明确报错并尝试恢复上一份配置，不会切换到默认实例。

### 按适配器分配反向 WebSocket

在面板的「反向 WebSocket 目标」里，每个地址填写一个「适配器实例 ID」。例如，`qq-main` 连接两个服务，`qq-alt` 只连接第三个。每个服务发来的 API 调用由该连接绑定的实例处理，事件也只发送到对应连接。请把示例中的实例 ID、地址和令牌换成实际值。

仅使用反向目标时，关闭 HTTP、正向 WebSocket 和全局反向连接，清空顶层 `instance_id`、`instances` 和 HTTP 上报目标。插件自动从启用的目标中提取实例 ID，同一实例只启动一次。下面是一份独立配置，替换对应配置项即可，避免重复声明 TOML 表。

```toml
enabled = true
self_id = "0"

[http]
enabled = false

[forward_web_socket]
enabled = false

[reverse_web_socket]
enabled = false

[[reverse_web_socket_targets]]
instance_id = "qq-main"
universal_url = "ws://127.0.0.1:2536/OneBotv11"
access_token = "main-token"

[[reverse_web_socket_targets]]
instance_id = "qq-main"
universal_url = "ws://127.0.0.1:8080/onebot/v11/ws"
access_token = "second-service-token"

[[reverse_web_socket_targets]]
instance_id = "qq-alt"
universal_url = "ws://127.0.0.1:2537/OneBotv11"
access_token = "alt-token"
```

- 同时需要正向监听时，保留上节的 `[[instances]]` 和对应端口，再按实例添加反向目标。目标令牌留空时继承实例令牌，再回退到全局令牌。
- **共享目标会收到所有已绑定实例的事件。** 未填写实例 ID 的反向目标和启用的全局 `[reverse_web_socket]` 都是共享连接。混用共享目标、HTTP 上报与专属目标时，请显式声明绑定的实例。仅需专属连接时请关闭全局反向连接。
- 对于分离连接，同一目标中的 `api_url` 和 `event_url` 使用同一个实例 ID。停用的目标不参与自动绑定。未加载或未绑定的实例会触发配置错误，不会回退到其他账号。

## 服务端点

默认监听地址为 `127.0.0.1:5700`。

### HTTP API

```text
GET  /{action}
POST /{action}
```

示例：

```bash
curl "http://127.0.0.1:5700/get_login_info"
```

带令牌：

```bash
curl \
  -H "Authorization: Bearer change-me" \
  "http://127.0.0.1:5700/get_friend_list"
```

也支持查询参数令牌：

```text
?access_token=change-me
```

GET 查询参数、JSON 请求体和 `application/x-www-form-urlencoded` 均可作为 Action 参数。POST 请求体参数会覆盖同名查询参数。

### 正向 WebSocket

| 地址 | 角色 | 接收 Action | 接收事件 |
| --- | --- | --- | --- |
| `/` | Universal | 是 | 是 |
| `/api` | API | 是 | 否 |
| `/event` | Event | 否 | 是 |

如果 OneBot 客户端主动连接 ShiroBot，填写以下地址即可。

Universal 模式，推荐大多数客户端使用：

```text
ws://127.0.0.1:5700/
```

API/Event 分离模式：

```text
API WebSocket:   ws://127.0.0.1:5700/api
Event WebSocket: ws://127.0.0.1:5700/event
```

如果客户端与 ShiroBot 不在同一台机器，把 `127.0.0.1` 替换成 ShiroBot 所在机器的 IP 或域名。例如：

```text
ws://192.168.1.20:5700/
```

此时 ShiroBot 配置中的监听地址需要允许外部连接：

```toml
host = "0.0.0.0"
port = 5700
access_token = "change-me"

[forward_web_socket]
enabled = true
path = "/"
```

`0.0.0.0` 只用于服务端监听，不能作为客户端连接地址。客户端仍应填写 ShiroBot 的实际 IP 或域名。

配置了 `access_token` 后，客户端可使用以下任一种认证方式。

HTTP Header：

```text
Authorization: Bearer change-me
```

查询参数，适合不能设置 WebSocket Header 的客户端或浏览器：

```text
ws://127.0.0.1:5700/?access_token=change-me
ws://127.0.0.1:5700/api?access_token=change-me
ws://127.0.0.1:5700/event?access_token=change-me
```

客户端只支持填写一个 WebSocket 地址时，使用 Universal 地址 `/`。只有客户端明确支持 API/Event 双连接时，才分别填写 `/api` 和 `/event`。

连接成功时响应包含：

```text
X-Self-ID: 当前 QQ 账号
X-Client-Role: Universal | API | Event
```

Event 和 Universal 连接建立后会首先收到 `connect` 生命周期事件。

WebSocket Action 示例：

```json
{
  "action": "get_login_info",
  "params": {},
  "echo": {
    "requestId": 1
  }
}
```

响应会原样保留 `echo`。

### 反向 WebSocket

Universal 模式只建立一个连接，同时收发 Action 和事件。

反向模式用于对方程序监听 WebSocket，而 ShiroBot 主动连接对方。此时不是在对方客户端里填写 ShiroBot 地址，而是在插件配置中填写对方提供的地址：

```toml
[http]
enabled = false

[forward_web_socket]
enabled = false

[reverse_web_socket]
enabled = true
universal_urls = [
    "ws://127.0.0.1:2536/OneBotv11",
    "ws://127.0.0.1:8080/onebot/v11/ws",
]
reconnect_delay_seconds = 3
```

如果需要连接多个独立的反向 WebSocket 目标（例如分别配置不同的 `access_token`、`reconnect_delay_seconds`，或分别开关、使用 API/Event 分离模式），可以使用 `[[reverse_web_socket_targets]]`（可与 `[reverse_web_socket]` 单独或同时使用）：

```toml
[[reverse_web_socket_targets]]
name = "TRSS-Yunzai"
enabled = true
universal_url = "ws://127.0.0.1:2536/OneBotv11"
access_token = "token-a"
reconnect_delay_seconds = 5

[[reverse_web_socket_targets]]
name = "NoneBot2"
enabled = true
universal_url = "ws://127.0.0.1:8080/onebot/v11/ws"
access_token = "token-b"
reconnect_delay_seconds = 3
```

分离模式会分别建立：

- API 连接：接收 Action 并返回结果
- Event 连接：发送 OneBot 事件

对应配置：

```toml
[reverse_web_socket]
enabled = true
api_url = "ws://127.0.0.1:2536/api"
event_url = "ws://127.0.0.1:2536/event"
reconnect_delay_seconds = 3
```

连接断开后会按照 `reconnect_delay_seconds` 固定间隔重连。

### HTTP 事件上报

每个 `[[http_targets]]` 都会收到 JSON POST 请求：

```text
Content-Type: application/json
X-Self-ID: 当前 QQ 账号
X-Signature: sha1=<签名>   # 配置 secret 时
```

如果接收端返回 JSON 对象，插件会将它作为 OneBot 快速操作处理，可用于回复、撤回、踢人、禁言及处理申请。

## Action 支持

插件注册的 Action 包括：

- 38 个 OneBot 11 标准 Action
- 快速操作 Action
- LLOneBot/go-cqhttp 扩展 Action
- 群文件和私聊文件 Action
- 明确注册但底层暂不支持的扩展 Action

当前 QQ Adapter 和 `ShiroBot.Model.QQ` 能表达的操作会执行真实调用，包括：

- 私聊和群消息发送、查询、撤回、历史记录及已读标记
- 好友、群、群成员和登录信息查询
- 群名、群头像、管理员、名片、头衔、禁言、全员禁言、踢人和退群
- 好友申请、入群申请和群邀请处理
- Cookie、CSRF、QQ 实现版本
- 戳一戳、消息表情回应、群公告和精华消息
- 合并转发和单消息转发
- 群文件、私聊文件和文件夹管理
- 事件长轮询 `get_event`
- HTTP 回调快速操作 `.handle_quick_operation`

底层 SDK 暂时没有对应能力的 Action 会返回 `retcode = 1404`，例如部分匿名群功能、群荣誉、AI 语音、群相册、OCR 和二维码登录。

异步后缀兼容：

```text
action_async
action_rate_limited
action_async_rate_limited
```

异步 Action 会立即返回：

```json
{
  "status": "async",
  "retcode": 1,
  "data": null
}
```

### QQ 原始发包

能访问 OneBot 端点的客户端可以调用以下接口。端点绑定的适配器需提供 `IQPacketApi`，例如支持该接口的 Lagrange V2 适配器。

| 兼容接口 | 请求字段 | OneBot 响应的 `data` |
| --- | --- | --- |
| NapCat `send_packet` | `cmd`、`data` | 十六进制字符串 |
| Lagrange.OneBot `.send_packet` | `command`、`data` | `{ result, sequence, retcode, extra }` |
| LLOneBot `send_pb` | `cmd`、`hex` | `{ hex }` |

`cmd` 和 `command` 可互用，同时填写时必须一致。请求体使用十六进制传输，已编码的 Protobuf 和 JCE 请求都使用同一字段。三个入口均使用端点绑定的 QQ 会话。

## 消息 ID

QQ 原生消息通常由会话类型、会话 ID 和消息序列号共同定位；OneBot 11 使用单个整数 `message_id`。

插件通过 `MessageIdRegistry` 建立有界、持久化映射：

```text
OneBot message_id <-> scene + peer_id + message_seq
```

每个适配器实例使用一个 SQLite 数据库。默认配置为 `data/message-ids.sqlite3`，实际按实例隔离存放在 `data/instances/<实例 ID 的哈希>/message-ids.sqlite3`（兼容旧配置中的 `.json` 路径，会自动映射到同目录 `.sqlite3`）。映射保存到 SQLite 后，重启仍可用相同的 ID 查消息、撤回、回复、Reaction 和设置精华消息。账号隔离以 OneBot 运行时启动时解析的登录账号为准。

每实例超过 `registry_max_entries` 后，最早登记的映射会被淘汰。使用已淘汰的 ID，或在其他账号的运行时使用此 ID 时，会返回“unknown or expired”错误。

## 安全说明

- 默认只监听 `127.0.0.1`。
- 监听公网或局域网地址时必须设置 `access_token`，并使用防火墙限制来源。
- HTTP 请求体和 WebSocket 消息由中转层原样传递，不设置大小限制；是否接受由 QQ Adapter 或上游服务决定。
- WebSocket 每个连接使用有界发送队列，避免无限积压。
- 下载文件仅写入插件自身的 `storage/files` 目录。
- 本地媒体访问限制在插件允许的目录内。
- HTTP 下载有大小和超时限制。
- ZIP Release 不包含 `ShiroBot.SDK` 或 `ShiroBot.Model.*` 等宿主共享程序集。

## 构建与测试

```bash
dotnet build ShiroBot.Plugin.OneBotServer.csproj -c Release
dotnet test Tests/ShiroBot.Plugin.OneBotServer.Tests.csproj -c Release
dotnet publish ShiroBot.Plugin.OneBotServer.csproj -c Release
```

发布标签使用 `v*`，例如：

```bash
git tag v0.1.0
git push origin v0.1.0
```

GitHub Actions 会执行完整测试并生成：

```text
ShiroBot.Plugin.OneBotServer.zip
```

ZIP 中包含插件 DLL。ShiroBot 宿主会读取 DLL 内的依赖清单，首次加载时下载并缓存对应平台的 SQLite 原生库。SDK 与平台 Model 由 ShiroBot 宿主提供。

## 许可证

[MIT](./LICENSE)

配置通过宿主统一接口应用；保存后等待应用完成。修改 config.toml 也由宿主监听并应用，无需重新加载插件。
