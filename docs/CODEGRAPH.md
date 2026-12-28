# CodeGraph — AudioWebRTC (WowzaSample)

代码结构 / 依赖 / 调用流图谱。反映 2026-12-27 状态（.NET 11 GA + CallRegistry/RedisCallRegistry + CallSession + ES 模块互操作 + Startup 拆分 + N1–N12 + 修复轮 F1–F14、G1–G22）。

## 1. 项目依赖图

```mermaid
graph TD
    subgraph Solution["WowzaSample.sln"]
        S["WowzaSample.Shared<br/>(classlib · net11.0)<br/>Models + IWebRTCHub +<br/>CallSession + 桥 + ToastService"]
        C["WowzaSample.Client<br/>(Blazor WASM · net11.0)<br/>Home + Dialogs + CallTimer<br/>(interactive 页,P16)"]
        W["WowzaSample<br/>(SDK.Web · net11.0)<br/>静态壳 SSR + SignalR Hub<br/>+ Registry/Broadcaster"]
        T["WowzaSample.Tests<br/>(xUnit + Moq + bUnit · 132 tests)"]
        E["WowzaSample.Tests.E2E<br/>(Playwright · 2 browser flows)"]
    end
    W -->|ProjectReference| C
    W -->|ProjectReference| S
    C -->|ProjectReference| S
    T -->|ProjectReference| W
    T -->|ProjectReference| S
    E -->|dotnet run host| W
    W -.->|PackageReference| P1["Components.WebAssembly.Server 11.0.1<br/>SignalR.StackExchangeRedis 11.0.1(可选 backplane)"]
    C -.-> P2["Components.WebAssembly + DevServer 11.0.1"]
    T -.-> P3["xunit 2.9.3 · Moq 4.20 · Test.Sdk 17.14.1"]
```

## 2. 运行时组件图（请求路径）

```mermaid
graph LR
    subgraph Browser["浏览器 · WASM 沙箱 (P16)"]
        HOME["Home.razor + Dialogs<br/>(interactive WebAssembly)"]
        CS["CallSession<br/>可测试呼叫状态机"]
        SIG["SignalingService : ISignaling"]
        WRTC["WebRTCService : IMediaBridge"]
        TS["ToastService (scoped)"]
        SB["signalingBridge.js<br/>ES 模块 (on-demand)"]
        WI["webrtcInterop.js<br/>ES 模块 (on-demand)"]
        RTC["RTCPeerConnection<br/>getUserMedia / Web Audio"]
        HOME -->|订阅事件| CS
        CS -->|in-process| SIG & WRTC & TS
        SIG -->|JS interop| SB
        WRTC -->|JS interop| WI
        WI --> RTC
    end
    subgraph Server["ASP.NET Core (WowzaSample)"]
        SHELL["静态壳 SSR：App/Routes/MainLayout"]
        HUB["WebRTCHub : Hub&lt;IWebRTCHub&gt;<br/>/Hubs/WebRTCHub"]
        REG["ICallRegistry<br/>CallRegistry(锁) | RedisCallRegistry(Lua 原子,P15)"]
        BC["UserListBroadcaster<br/>100ms 合并窗口"]
        HUB --> REG
        HUB --> BC --> REG
    end
    SB -->|WebSocket only · MessagePack| HUB
    WI -.->|negotiate 已跳过| HUB
```

要点：
- **UI 不含业务逻辑**：`CallSession` 持有 `TransportState`/`CallPhase` 状态机，Home 仅渲染。
- **Hub 状态全部锁内访问**：`CallRegistry` 提供复合原子操作（`TryStartCall`、`LeaveCall`、`RemoveOffer`），杜绝并发撕裂。
- **JS 互操作只经 ES 模块 + 中央守卫**（`JsInteropGuard`），断开连接时静默降级（BL0016-clean）。
- `SignalR:Redis` 配置键存在时同时启用 Redis backplane（广播跨实例）与 `RedisCallRegistry` 分布式域状态（Lua 原子复合操作 + TTL 自愈），共享同一个 ConnectionMultiplexer。

## 3. 类型图（C#）

```mermaid
classDiagram
    class User { +string Username; +string ConnectionId; +bool InCall }
    class UserCall { +List~User~ Users }
    class CallOffer { +User Caller; +User Callee }
    class IWebRTCHub {
        <<interface · 客户端契约(camelCase=JS on 名)>>
        +updateUserList(List~User~) Task
        +incomingCall(User) Task
        +callAccepted(User) Task
        +callDeclined(User,string) Task
        +callEnded(User,string) Task
        +receiveSignal(User,string) Task
    }
    class WebRTCHub {
        <<Hub~IWebRTCHub~>>
        +Join(string username, string room) Task~string~
        +CallUser(string targetConnId) Task
        +AnswerCall(bool, string targetConnId) Task
        +HangUp() Task
        +SendSignal(string, string) Task
        +Touch() ValueTask
        +GetRecentCalls() Task~List~CallSummary~~
        +OnDisconnectedAsync(Exception) Task
    }
    class CallRegistry {
        <<singleton · Lock>>
        -Dictionary~string,User~ _users
        -List~UserCall~ _calls
        -List~CallOffer~ _offers
        -Dictionary~string,UserCall~ _callIndex
        +TryStartCall(User,User) bool
        +LeaveCall(string) LeaveOutcome
        +JoinCall(User,string) List~User~
        +RemoveOffer(callerId,calleeId) int
        +GetUserListSnapshot(room) List~User~
        +AreInSameCall(string,string) bool
    }
    class CallSession {
        <<scoped · 状态机>>
        +Transport : TransportState
        +Phase : CallPhase
        +Users / Partners / Muted / RtcConnected / Quality / Chat / RecentCalls
        +event Changed / IncomingCallReceived / StartFailed
        +StartAsync(hubUrl, username, room) Task
        +CallAsync(User) / AcceptIncomingAsync() / DeclineIncomingAsync()
        +HangUpAsync() / ToggleMuteAsync() / ToggleWowzaPublishAsync() / ToggleShareAsync() / SendChatAsync()
    }
    class ISignaling { <<interface>> }
    class IMediaBridge {
        <<interface>>
        +SetTitleAsync(string) Task
        +CreatePeerConnectionAsync(connId, polite) / SetRemoteDescriptionAsync / AddIceCandidateAsync
        +CloseConnectionAsync / CloseAllConnectionsAsync / StopLocalStreamAsync / GetPeerStatsJsonAsync
        +SendChatAsync / StartShareAsync / StopShareAsync / WhipPublishAsync / WhipStopAsync
        +events OnIceCandidate / OnPeerState / OnLocalDescription / OnChat / OnWhipStopped
    }
    class SignalingService { <<IJSObjectReference 模块桥>> }
    class WebRTCService { <<IJSObjectReference 模块桥>> }
    class AppConfiguration {
        <<static partial · Startup/*.cs>>
        +AddAppCors / AddAppSignalR / AddAppState / AddAppBlazor
        +UseAppPipeline / MapAppEndpoints
    }
    Home ..> CallSession : inject (thin view)
    CallSession --> ISignaling & IMediaBridge & ToastService
    SignalingService ..|> ISignaling
    WebRTCService ..|> IMediaBridge
    WebRTCHub --> CallRegistry
    WebRTCHub ..> IWebRTCHub
    CallRegistry --> User & UserCall & CallOffer
    IWebRTCHub --> User
    Program ..> AppConfiguration : 按用途调用
```

## 4. 一次通话的信令时序

```mermaid
sequenceDiagram
    participant A as 主叫浏览器
    participant H as WebRTCHub/CallRegistry
    participant B as 被叫浏览器
    A->>H: Join("Alice")
    H-->>A: updateUserList
    B->>H: Join("Bob")
    H-->>A: updateUserList
    A->>H: CallUser("conn-Bob")
    H-->>B: incomingCall(Alice)
    Note over H: AddOffer(Alice→Bob)（锁内）
    B->>H: AnswerCall(true, "conn-Alice")
    Note over H: RemoveOffer → TryStartCall(Alice,Bob)（原子）
    H-->>A: callAccepted(Bob)
    A->>A: createOffer → SDP
    A->>H: SendSignal(sdpOffer, "conn-Bob")
    H-->>B: receiveSignal(Alice, sdpOffer)
    B->>B: setRemote + createAnswer
    B->>H: SendSignal(sdpAnswer, "conn-Alice")
    par ICE 候选交换
        A->>H: SendSignal({"candidate":{...}})
        H-->>B: receiveSignal
    and
        B->>H: SendSignal({"candidate":null})
        H-->>A: receiveSignal
    end
    Note over A,B: P2P 音频流建立（媒体不经服务器）
    A->>H: HangUp()
    Note over H: LeaveCall → 移除 offers（锁内）
    H-->>B: callEnded(Alice, "has hung up")
```

## 5. C# ↔ JS 互操作映射（ES 模块，2026-12 重构后）

加载方式：服务经 `IJSRuntime.InvokeAsync<IJSObjectReference>("import", path)` 获取模块引用，
所有调用经 `JsInteropGuard` 扩展（`InvokeVoidSafeAsync` / `InvokeSafeAsync`）包裹 try/catch。

| C# 侧 (调用方) | 模块函数 (signalingBridge.js) | JS→.NET 回调 id | C# 接收 ([JSInvokable]) |
|---|---|---|---|
| `SignalingService.StartAsync` | `start(hubUrl, ref, username, room)` | `OnUserListUpdated` | `OnUserListUpdatedFromJS` |
| `SignalingService.CallUserAsync` | `invoke("CallUser", id)` | `OnIncomingCall` | `OnIncomingCallFromJS` |
| `SignalingService.AnswerCallAsync` | `invoke("AnswerCall", accept, id)` | `OnCallAccepted` / `OnCallDeclined` | `OnCall*FromJS` |
| `SignalingService.HangUpAsync` | `invoke("HangUp")` | `OnCallEnded` / `OnSignalReceived` | `OnCallEndedFromJS` 等 |
| `SignalingService.RejoinAsync` | `invoke("Join", username, room)` | `OnReconnecting` / `OnReconnected` / `OnDisconnected` | 同名 FromJS ×3 |
| `SignalingService.Touch`（经 bridge `invoke("Touch")` 20 s 心跳） | `invoke("Touch")` | — | — |
| `WebRTCService.*` | `setDotNetRef/getUserMedia/stopLocalStream/createPeerConnection/setRemoteDescription/addIceCandidate/toggleMute/playRingtone/stopRingtone/closeConnection/closeAllConnections/setTitle/sendChat/peerStats/startShare/stopShare/whipPublish/whipStop` | `OnIceCandidate(partnerId, json)` / `OnPeerState` / `OnLocalDescription` / `OnChat` / `OnWhipState` | `WebRTCService` 同名 `[JSInvokable]` ×5 |

> ⚠️ 教训：JS 的 `invokeMethodAsync(id)` 必须与 `[JSInvokable("id")]` 完全一致。默认取方法名曾导致 10 个回调全部静默失效（提交 0bb7b02 修复）。

## 6. Hub 方法与 IWebRTCHub 事件对照（信号状态机）

| Hub 方法 (server-bound) | 校验分支 | 下行事件 (client-bound) |
|---|---|---|
| `Join(username, room)` | 名字非 1–32 字符 / lobby 满（S3）/ 后端不可用（T） | `callDeclined` → caller，返回 EMPTY id（客户端视为启动失败） |
| | OK | `updateUserList`（仅 caller 的本房间全量）+ 入 SignalR group + 增量广播 |
| `CallUser(string targetId)` | target 离线/跨房间 | `callDeclined("has left"/"different room")` |
| | target 忙 · caller 空闲同房间 | `JoinCall` 原子合并（M1）：`callJoined` → 各成员，`callStarted` → caller |
| | target 忙（不可加入） | `callDeclined("already in a call")` |
| | caller pending 超限（S3） | `callDeclined("too many pending calls")` |
| | OK | `incomingCall` → target；`AddOffer` |
| `AnswerCall(bool, string targetId)` | 应答者已消失 | （静默返回） |
| | caller 离线 | `callEnded("has left")` |
| | 拒绝 | `callDeclined("did not accept")` |
| | 无有效 offer | `callEnded("already hung up")` |
| | 任一方已在通话中（`TryStartCall` 原子）| `callDeclined("someone elses call")` |
| | OK | `callAccepted` → caller；`updateUserList` |
| `HangUp()` | 在通话中（`LeaveCall` 原子）| `callEnded("has hung up")` → 对端 |
| | 任意 | 清本端 offers；`updateUserList` |
| `SendSignal(sdpOrCandidate, targetId)` | 双方同在一通话（`AreInSameCall`）| `receiveSignal` → target |
| `OnDisconnectedAsync` | — | 复用 `HangUpCore("disconnect")`（含 CDR）+ `RemoveUser` + 增量广播 |
| `Touch()` | — | 无（仅续期 Redis TTL，C1） |
| `GetRecentCalls()` | — | 返回值：CDR 最近 10 条 |

## 7. 服务器装配（Startup/ 分部文件）

```
Program.cs                    ← 10 行装配骨架（唯一入口）
Startup/Startup.Cors.cs       ← AddAppCors       CORS 白名单（配置化，S5）
Startup/Startup.Auth.cs       ← AddAppAuth       Cookie 认证 + /account/login|logout（S2）
Startup/Startup.SignalR.cs    ← AddAppSignalR    AddSignalR + msgpack + 可选 Redis backplane + WS-only/keepalive
Startup/Startup.State.cs      ← AddAppState      ICallRegistry（内存|Redis 二选一）+ Broadcaster
Startup/Startup.Blazor.cs     ← AddAppBlazor     RazorComponents + Server/WASM 渲染模式
Startup/Startup.Pipeline.cs   ← UseAppPipeline   异常/HSTS/HTTPS → StaticAssets → Cors → Antiforgery → Auth → 登录闸
Startup/Startup.Endpoints.cs  ← MapAppEndpoints  /Hubs/WebRTCHub + Razor components + Client 附加程序集
```

## 8. 资产清单（wwwroot，2026-12 清理后）

| 路径 | 状态 |
|---|---|
| `Scripts/signalingBridge.js` · `Scripts/webrtcInterop.js` | ✅ 在用（ES 模块，按需 import；`node --check` 语法闸门可本地跑） |
| `lib/signalr.min.js` | ✅ 在用（**@microsoft/signalr 11.0.0** UMD `signalR` 全局，signalingBridge 按需注入，P11） |
| `lib/signalr-protocol-msgpack.min.js` | ✅ 在用（MessagePack 协议 **11.0.0**：挂载 `signalR.protocols.msgpack`、自带 @msgpack/msgpack 解析器——旧 3.1 时代的 msgpack5.min.js 已删除；bridge 特性检测，失败自动回退 JSON） |
| `Content/site-bootstrap.css`（5.1 KB） | ✅ 在用（W1：手制 Bootstrap-3 子集，替代 138 KB 原包） |
| `Content/bootstrap-icons`（980 B woff2） | ✅ 在用（P13：6 字形子集） |
| `Content/Site.css` | ✅ 在用（W1 同步清掉 MVC 死规则，补基础排版） |
| ~~lib/jquery · lib/bootstrap · adapter.js · utilsRTC.js · 非min signalr~~ | 🗑 已删除（提交 8334e4f，−2.8 MB） |
| ~~Content/bootstrap(3) 138 KB · icomoon 全家 · favicon 32 KB~~ | 🗑 已删除/替换（P13/W1/W2，−190 KB） |

## 9. 性能要点速览（P1–P16 已落地）

| # | 位置 | 手段 |
|---|---|---|
| P1 | `CallTimer.razor` | 秒级计时自渲染组件，circuit 不再每秒整页重渲染 |
| P2 | `UserListBroadcaster` | updateUserList 100 ms 合并窗口，突发状态变更 → 1 帧广播 |
| P3 | `MapStaticAssets()` | 预压缩（gzip/br）+ publish 指纹不可变缓存（signalr.min.js 传输 69→16 KB） |
| P4 | `icomoon.woff2` 子集 | 仅 7 个字形：17.1 KB woff → 1.2 KB woff2 |
| P5 | `CallRegistry._callIndex` | connId→UserCall 索引：busy/同线/挂断检查 O(1) |
| P6 | MessagePack 协议 | 帧二进制化，SDP 免转义（`appConfig.useMessagePack=false` 可关；缺 bundle 自动回退 JSON） |
| P7 | WS-only + skipNegotiation | negotiate 只列 WebSockets；连接省一次往返；keepAlive 15s / clientTimeout 60s |
| P8 | `webrtcInterop.js` | 显式 AEC/NS/AGC + Opus maxAudioBitrate 32 kbps |
| P9 | `App.razor` | 关 SSR 预渲染（首屏 8.6→5.7 KB，少一轮渲染） |
| P10 | `webrtcInterop.js` | 来电铃声复用单一 AudioContext，不再每次构造 |
| P11 | `App.razor` + bridge | signalr/msgpack UMD 由 bridge 按需注入，首屏 JS −270 KB（raw） |
| P12 | `webrtcInterop.js` | `appConfig.nonTrickle`：候选打包进 SDP，往返 1 次/端（默认 trickle） |
| P13 | `bootstrap-icons` | 6 字形 woff2 子集（980 B）替换从未渲染的 icomoon；用户列表 `@key`；bUnit 组件测试 |
| P15 | `RedisCallRegistry` | 复合操作 = 单条 Lua 原子脚本；`SignalR:Redis` 一键切换分布式状态 |
| P16 | `WowzaSample.Client` | Home/Dialogs/CallTimer/CallSession 迁至 **interactive WebAssembly**：动作与 JS interop 不再过网络 |

至此 P1–P16 全部落地。运维提示：Redis 集成测试通过 `WEBRTC_REDIS_CONNECTION` 环境变量开启（共享行为套件对两种实现跑同一套契约测试）；P16 交互行为需在真实浏览器验证一次。

## 10. 安全与信令加固（S/R/C/A/E/W 轮，2026-12-26）

| # | 位置 | 内容 |
|---|---|---|
| S1 | `App.razor` + appsettings + user-secrets | TURN 凭证出仓（历史明文口令需在 numb.viagenie.ca 侧轮换） |
| S2 | `Startup.Auth.cs` + `Login.razor` | Cookie 登录（antiforgery 表单）、hub `[Authorize]`、`/Hubs` 下 401 而非 302、页面登录闸 |
| S3 | `ICallRegistry.TryAddUser/TryAddOffer` | `Limits:MaxUsers`(500)/`MaxPendingOffersPerCaller`(3)，Redis 侧 Lua 原子检查 |
| S4 | `Startup.Pipeline.cs` | UseExceptionHandler(/Error) + HSTS(prod) + HTTPS 重定向 + /not-found 状态码页 |
| S5 | `Startup.Cors.cs` | 允许源改 `Cors:AllowedOrigins` 配置 |
| R1 | `webrtcInterop.js` | 早到的远端 ICE 候选入队，pc 创建时冲刷（修 trickle 竞态丢包） |
| R2 | bridge→WebRTCService→CallSession | pc connectionState 回传：failed/disconnected/closed 自动挂断 + 警告 toast |
| R3 | `CallSession` | 振铃超时（默 30 s，可注入）无人应答自动回 idle |
| R4 | `signalingBridge.js` | 服务器重启后指数退避冷重连 + 自动 rejoin（经 OnReconnected 通道） |
| C1 | `RedisCallRegistry` + hub `Touch` | 每实体独立 key + TTL(120 s)，浏览器 20 s 心跳 Lua 原子续期；进程崩溃状态自愈 |
| E1/E3 | `.github/workflows/ci.yml` | Release `-warnaserror` + 测试（含 redis:7 服务的契约套件）+ publish + 启动冒烟 |
| E2 | `Directory.Packages.props` + `global.json` | CPM 集中版本 + SDK 11.0.100 锁定 |
| E4 | `WebRTCHub` | Join/Disconnect Debug、容量拒绝 Information 结构化日志 |
| A1/A2/A3 | Client dialogs + Home + MainLayout | role=dialog/aria-modal、Esc 拒接、列表项真 button、shell 显示登录账号 |
| W1/W2 | `site-bootstrap.css` / favicon | Bootstrap3 138 KB→5.1 KB 手制子集；favicon 32 KB→618 B；Site.css 死规则清理 |

## 11. 第二轮加固（T 系列，2026-12-26）

| # | 位置 | 内容 |
|---|---|---|
| T1 | `WowzaSample.Tests.E2E` | **Playwright 双浏览器 E2E**（假麦克风，登录→拨号→振铃→接听→计时→挂断，零 pageerror）。顺带揪出并修复 3 个真实 bug：skipNegotiation 下 connectionId 丢失（Join 改为服务端返回）、`getParameters` 同步 API 误用、**双 offer 碰撞**——SDP 协商整体切换为 perfect negotiation（polite/impolite + rollback，`OnLocalDescription` 中继） |
| T2 | bridge / Login | cookie 过期时冷重连识别 401/403 → 停止退避并跳 `/login?expired=1` |
| T3 | `RedisCallRegistry` | 全部 `KEYS` → 索引 SET + 读时自愈；offer 上限的 live-check 修正为真实前缀 |
| T5 | `Startup.Auth/Pipeline` | `/account/login` 限流 10/min、logout antiforgery、`/health` |
| T6 | `Startup.Pipeline` | CSP 头（wasm-unsafe-eval 等，E2E 验证无违规） |
| T7 | `HomeTests`（bUnit） | client Home 流程回归（prompt→connect→列表渲染→aria-label 拨号→来电对话框） |
| T8 | CI + dotnet format | `--verify-no-changes` 风格闸门 |

## 12. 产品扩展（Mesh / Chat / CDR / Wowza / AOT，2026-12-26）

| # | 位置 | 内容 |
|---|---|---|
| M1/M2 | hub + registry + session + 桥 | **mesh 会议**：拨打占线用户 = 加入其通话（`JoinCall` Lua/内存原子合并）；`callJoined`/`callStarted` 事件；session 多 `Partners`，每伙伴独立 pc + `<audio data-partner>` 分轨；部分挂断只拆单腿（<2 人时才整线拆除） |
| 协商 | `webrtcInterop.js` | **确定性单向 perfect negotiation**：impolite 方（主叫/加入者）创建含 chat DataChannel 的初始 offer（audio+application 一条 SDP），polite 方只应答绝不 re-offer——消除 glare 与 m-line 乱序；session 提前记录每对端角色，早期信号无法翻转 |
| C1 | 桥 + session + Home | **DataChannel 文本聊天**（P2P，不经 hub）：connecting 期间发送自动排队，onopen 冲刷；聊天面板 + 400 字限制 |
| CDR | `CdrService`(SQLite) + hub | 通话被销毁时恰写一条记录（`LeaveCallAsync` 返回 `LeaveOutcome{Peers,StartedUtc,CallDestroyed}`，Redis 版透传 started 戳）；reason=hangup/disconnect；`Sqlite:Path` 配置；大厅 **Recent Calls** 面板（E2E 走真库验证） |
| W1 | 桥 + App.razor + CSP | **Wowza WHIP ingest**：`whipPublish()` POST SDP（sendonly），URL 配置 `Wowza:IngestUrl` → `window.appConfig.wowzaIngest`；CSP `connect-src` 自动加入 ingest origin；通话内 Publish/Stop 按钮，未配置优雅报错 |
| A1 | `WowzaSample.Client.csproj` | `RunAOTCompilation`（Release publish 生效）：WASM 产物 AOT，需 wasm-tools（CI 已装） |
| 测试 | E2E | 三人 mesh 加入 + 部分挂断 + P2P 聊天 + CDR 重载展示 + WHIP 未配置路径全部浏览器级验证；单元 109 |

SDP 协商现遵循 **perfect negotiation**：bridge 在 `onnegotiationneeded` 里生成 offer/answer 经 `OnLocalDescription` 交 .NET 走 hub 中继；碰撞时仅 polite 端（应答者）回滚。信令帧格式：SDP = `{type,sdp}` 本体，ICE = `{candidate:…|null}`。

## 13. 规模与体验层（N 系列，2026-12-26/27）

| # | 位置 | 内容 |
|---|---|---|
| N1 | `CdrService` | PostgreSQL CDR 写入器（`Postgres:ConnectionString` 优先于 SQLite，多实例共享一份记录）|
| N2/N8 | `ThrottlingHubFilter` | 每连接令牌桶 + connectionId 日志作用域；**修复：超预算时的 `{type,sdp}` 帧不再被丢**（丢 SDP 会永久卡死一条腿，候选/Touch 仍可丢）|
| N3 | `RedisCallRegistry` | `{webrtc}` hash tag → Redis Cluster 单槽兼容 |
| N4 | E2E | Playwright tracing + CI 失败工件上传 |
| N5/N6 | 桥 + `CallSession` | 失败后一次自动 `restartIce`；每腿质量面板（RTT/丢包/码率/抖动，5 s 轮询；**丢包改为区间测量**，经 `PeerStatsWire` 强类型解析）|
| N7 | Home + 桥 | 聊天转录 localStorage 持久化（**修复：合并追加而非整表覆盖**——旧逻辑首条消息即冲掉历史、挂断再写空）|
| N9 | 全链路 | 大厅房间：`Join(username, room)` + SignalR group 定向增量；**修复：Rejoin 携带房间** |
| N10 | 桥 + session | 屏幕共享（视频轨注入每条活动腿）|
| N11 | `Startup.Auth` + 桥 + `MainLayout` | TURN REST API（`Turn:ApiKey` → `/api/turn-credentials`，RFC 9304 HMAC 临时凭证，桥缓存）+ 可选共享登录密码（`Auth:Password`）；`window.appConfig` 从 `<head>` 移入 `MainLayout`（登录页不再泄露 TURN 凭证，占位 TURN 视为未配置）|

## 14. 缺陷修复轮（F 系列，2026-12-27 审查）

| # | 缺陷 → 修复 |
|---|---|
| F1 | Redis `Touch` Lua 对 `c:` 前缀做 GET（而非 `c:{connId}`）→ 通话 key TTL 从不续期，>120 s 的通话中继静默失效；现以真实 key 为 KEYS[2] |
| F2 | `RejoinAsync` 丢失 room → 重连回到 Main（见 N9）|
| F3 | N7 历史覆盖（见 N7）|
| F4 | `stopRingtone` 只改频率不改增益 → P10 常驻振荡器首次来电后 440 Hz 长鸣；现 gain 节点门控（0/0.15），且 `playRingtone` 先终止旧 beep 链 |
| F5 | WHIP 腿 `iceServers: []`（只能直连 Wowza）→ 复用 `peerConfig()`；发布自行死亡时桥经 `OnWhipState` 上报，`CallSession.PublishingToWowza` 对账并 toast |
| F6 | 节流丢 SDP 死锁（见 N2）|
| F7 | 振铃期间第二路来电覆盖单槽 `_incomingCaller`，首路成孤儿 → 自动 decline 旧路再接新 |
| F8 | `ontrack` 早于 Blazor 渲染 partner 分轨即丢流 → 待挂队列 + MutationObserver 冲刷（R1 的媒体版）|
| F9 | lobby 满/后端 down 时 `Join` 仍返回 connectionId → UI 显示 Connected；现返回 **EMPTY**，客户端关连接并走启动失败重试路径 |
| F10 | hub `Join` 校验显示名 1–32 字符（登录上限此前只在表单侧）|
| F11 | 断线终态释放麦克风（closeAll + stopLocalStream），下次拨号惰性重取；桥 `getUserMedia` 先停旧流防轨道泄漏 |
| F12 | 共享单 Redis multiplexer；`ResilientCallRegistry` 转发 Dispose（此前内层 registry 释放从不执行）|
| F13 | 浏览器 SignalR UMD 3.1.31 → **11.0.0**（msgpack5.min.js 删除，协议 bundle 自带解析器）；真实浏览器 E2E 验证 |
| F14 | 死代码清除：桥 `createOffer/createAnswer/chatReady/isMuted/whipActive/isSharing` 导出、`state.initiating`；C# `IsMutedAsync/WhipActiveAsync/IsSharingAsync`（`OnWhipStopped` 事件取代状态轮询）|

当前测试基线：**177** unit/component（xUnit+Moq+bUnit）+ **7** 集成（C13/G11 WebApplicationFactory，无浏览器）+ **7** 浏览器 E2E（真实 Chromium：1:1 全流程、三人 mesh、N9 房间隔离、N7 历史 reload、#16 预填/房间 datalist + 离开大厅重进、#19 TURN REST（CI turn-rest 腿）、#20 通话中服务端重启恢复）。本地一键全腿：`docker compose up -d`（#21）。

## 16. 第三轮：热路径 + 产品化（R 系列，2026-12-28）

| # | 项 → 处置 |
|---|---|
| R1(#1/#2) | SendSignal 中继 5-6 次存储往返 → 单次 `RelayCheckAsync`（内存单锁；Redis 单 Lua：双 presence + 同话校验 + 30 s NX 门控的 TTL touch）|
| R2(#3) | 全部 Lua 走 EVALSHA（EvalAsync 包装：EVAL 首跑 + 后台 ScriptLoad 暖摘要；NOSCRIPT 回退一次 + 重暖）|
| R3(#4) | 广播器多实例漂移封顶：每 5 min（FullSyncEvery）改发每房间全量 updateUserList，治愈 left/busy 幽灵 |
| R4(#5) | 大厅列表渲染封顶 200 行（计数仍真实）|
| R5(#6/#7) | Permissions-Policy + Referrer-Policy 每响应下发；auth cookie SameSite 成为部署键（None ⇒ 强制 Secure），README 记录跨站 WS 不带 Lax cookie 的坑 |
| R6(#8) | script-src 弃 unsafe-inline → 每请求 CSP nonce（128-bit hex，base64 '+' 会被 Razor 属性编码的事实被修掉）|
| R7(#9) | 每 IP 每分钟新建连接限额（HubException 拒接；非 HTTP 宿主跳过）|
| R8(#10) | 优雅停机广播 serverShuttingDown → 客户端诚实显示"服务器更新中"（IWebRTCHub/桥/session 三层）|
| R9(#11) | 音量计：本地麦 + 每入腿 AnalyserNode（不接 destination 防回声），随 peerStatsAll 单次互操作回传 {mic, entries[…level]} |
| R10(#12) | typing 指示：0x1E 前缀控制帧走 chat 通道（不入转录、不排队）；NotifyTyping 2 s 节流全员广播 |
| R11(#13) | CDR `quality` 列（双实现 ADD COLUMN 原位迁移）；挂断携带可选质量摘要（legs/avgRtt/maxLoss/avgKbps），SignalR 可选参数兼容旧桥 |
| R12(#14) | getUserMedia 错误分型（NotAllowed/NotFound/NotReadable/Overconstrained/Security 人话文案）|
| R13(#15) | 全局快捷键 M/H（桥 document keydown，跳过输入焦点/修饰键 → session 状态守卫）|
| R14(#16) | 登录账号预填显示名（不覆盖已输入）+ `GET /api/rooms`（认证）驱动房间 datalist 提示 |
| R15(#17) | 最小 PWA：manifest + 版本化 SW（导航 network-first、静态 cache-first、/Hubs|/api|/account 不缓存）|
| R16(#18-#20) | E2E +3：离开大厅重进（E26 真实浏览器回归）、turn-rest CI 腿（凭据形状断言）、通话中杀进程重启 → 重新登录全流程恢复（DP 键轮换致旧 cookie 失效路径）|
| R17(#21/#23-#25) | docker-compose（redis+postgres）、CI cache/concurrency/timeout、运维 README（readiness/counters/日志）、CHANGELOG.md |
| R18(#26) | CallSession 拆分：TimeoutGuard（双闹钟）+ QualityMonitor（5 s 轮询循环）——行为不变、168 测全绿 |

## 17. 第四轮：剩余候选清零（R4 系列，2026-12-28 下午）

| # | 项 → 处置 |
|---|---|
| R4-COOP/COEP | 全响应 COOP same-origin + COEP require-corp + CORP same-origin（资产全同源/data:，零成本获得窗口隔离与 crossOriginIsolated WASM）；集成测试钉三头 |
| R4-dark | 暗色模式：`color-scheme` meta + Site.css 全局调色板 + Home 作用域 media（追加在文件末尾保证覆盖顺序）；UA 驱动无开关 |
| R4-i18n | Shared `UiText` 代码词典（en+zh ≈65 键 + 格式化 + 键兜底 + Normalize 解析），客户端全部硬编码文案接入（Home/对话框/toast/session 状态与提示）；语言经 appConfig.lang 一次性下发（Ui:Language → Accept-Language），默认 en 保测试选择器稳定；hub 下行 reason 文案仍服务端英文（已文档化）；+8 单测（177 绿）|
| R4-E2EE | 聊天端到端加密（WebCrypto）：chat 通道上双方各自 ECDH P-256 key share → HKDF-SHA256 → AES-GCM-128；帧协议 0x1F 前缀（k/ok/e），握手前明文、握手后逐帧随机 IV 加密、解密失败丢帧不花屏；桥上报 OnChatCrypto → CallSession.EncryptedPeerCount → Home 🔒（title 注明未认证 ECDH=演示级）；typing 保持 0x1E 明文；closeConnection 清理态；E2E TwoUsers 增双端 🔒 断言 |
| 顺带 | PS 5.1 Get/Set-Content 曾把 CallSession UTF-8 em-dash 写成 mojibake（当场回滚重做）→ 仓库文本编辑统一走编码安全通道；R4 E2E 断言文本对齐 en 词典值 |

## 15. 第二轮审查修复（G 系列，2026-12-27）

| # | 项 → 处置 |
|---|---|
| G1(A1) | decline 不删 offer → 拒接记录吃主叫 pending 限额（Redis 下还被 Touch 无限续命）；decline 现移除 offer + 空表回归 |
| G2(A2) | 被叫振铃无超时 → 与 R3 对称的自动拒接（toast + 释放铃声/标题），接听即取消 |
| G3(A3) | 呼叫态互斥：通话/拨号中来的来电礼貌自动拒接；进入通话先释放 pending 来电 |
| G4(A4) | CallTimer ≥1h 渲染 `h:mm:ss`（不再 60 分钟回绕）|
| G5(A5) | 聊天改为“先投递后回显”：无一腿接收只告警，不再幻影已发送 |
| G6(A6) | polite 端每次 ICE restart 获得一次性 reoffer 预算（单边失败的重启不再空转，glare 走 rollback）|
| G7(A7) | Session.Chat 封顶 500（AppendChat 丢最旧）；JS connecting 队列封顶 50 |
| G8(B8) | 房间名白名单（非法显式拒接，不再静默回落 Main）+ `Limits:MaxRooms`（Redis idx:rooms：预算/回收/快照自愈）|
| G9(B9) | 房间内重名自动 `(2)` 后缀（大小写不敏感、≤32、re-join 稳定）|
| G10(E25) | `Limits:MaxCallParticipants`（6）：JoinCall 两实现原子拒超限（Redis “FULL”）|
| G11(C13) | 新 WowzaSample.Tests.Integration 项目（WebApplicationFactory，7 例）；Program 暴露 partial |
| G12(C14) | 下行 payload 一律 `User.ToWire()` 拷贝（消锁外序列化撕裂）|
| G13(B10) | GetRecentCalls 只回本人参与的记录 |
| G14(B11) | ICdrWriter async-first；Postgres 去 sync-over-async，hub await 写 |
| G15(B12) | /health = readiness（cdr 探针 + 条件 redis PING，Unhealthy→503）|
| G16(C15) | 质量轮询单次 interop（`peerStatsAll` + 含 partnerId 的强类型数组）|
| G17(C16) | 无 Redis 时桥不再空转 20s Touch RPC（`appConfig.distributed`）|
| G18(C17) | 全部 Lua 收进类顶 const 区（KEYS/ARGV 注全；修一条 Lua 内 C# 式注释）|
| G19(C18) | `Limits:PresenceTtlSeconds`（≥60 clamp，Redis TTL 可配）|
| G20(C19) | WASM `InvariantGlobalization`（省 ICU；浏览器实测）|
| G21(D20–23) | .gitattributes、MIT LICENSE+dependabot+CI 徽章、README 对齐、实现类 internal+IVT |
| G22(E24–27) | Toast（aria-live/封顶/手动关）、离开大厅（LeaveAsync+复用 dotNetRef+可重入）、来电震动 |
