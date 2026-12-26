# CodeGraph — AudioWebRTC (WowzaSample)

代码结构 / 依赖 / 调用流图谱。反映 2026-12-25 优化后状态（.NET 11 GA + CallRegistry + CallSession + ES 模块互操作 + Startup 拆分）。

## 1. 项目依赖图

```mermaid
graph TD
    subgraph Solution["WowzaSample.sln"]
        S["WowzaSample.Shared<br/>(classlib · net11.0)<br/>Models + IWebRTCHub +<br/>CallSession + 桥 + ToastService"]
        C["WowzaSample.Client<br/>(Blazor WASM · net11.0)<br/>Home + Dialogs + CallTimer<br/>(interactive 页,P16)"]
        W["WowzaSample<br/>(SDK.Web · net11.0)<br/>静态壳 SSR + SignalR Hub<br/>+ Registry/Broadcaster"]
        T["WowzaSample.Tests<br/>(xUnit + Moq + bUnit · 66 tests)"]
    end
    W -->|ProjectReference| C
    W -->|ProjectReference| S
    C -->|ProjectReference| S
    T -->|ProjectReference| W
    T -->|ProjectReference| S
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
- `SignalR:Redis` 配置键存在时启用 Redis backplane（广播跨实例）；`CallRegistry` 仍是单进程域状态，多实例写扩展需换分布式存储。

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
        +Join(string) Task
        +CallUser(string targetConnId) Task
        +AnswerCall(bool, string targetConnId) Task
        +HangUp() Task
        +SendSignal(string, string) Task
        +OnDisconnectedAsync(Exception) Task
    }
    class CallRegistry {
        <<singleton · Lock>>
        -Dictionary~string,User~ _users
        -List~UserCall~ _calls
        -List~CallOffer~ _offers
        +TryStartCall(User,User) bool
        +LeaveCall(string) List~User~
        +RemoveOffer(callerId,calleeId) int
        +GetUserListSnapshot() List~User~
        +AreInSameCall(string,string) bool
    }
    class CallSession {
        <<scoped · 状态机>>
        +Transport : TransportState
        +Phase : CallPhase
        +Users / Partner / Muted / RtcConnected / Duration
        +event Changed / IncomingCallReceived / StartFailed
        +StartAsync(hubUrl, username) Task
        +CallAsync(User) / AcceptIncomingAsync() / DeclineIncomingAsync()
        +HangUpAsync() / ToggleMuteAsync()
    }
    class ISignaling { <<interface>> }
    class IMediaBridge {
        <<interface>>
        +SetTitleAsync(string) Task
        +CreateOfferAsync/CreateAnswerAsync/SetRemoteDescriptionAsync
        +AddIceCandidateAsync/ToggleMuteAsync/PlayRingtoneAsync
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
| `SignalingService.StartAsync` | `start(hubUrl, ref, username)` | `OnUserListUpdated` | `OnUserListUpdatedFromJS` |
| `SignalingService.CallUserAsync` | `invoke("CallUser", id)` | `OnIncomingCall` | `OnIncomingCallFromJS` |
| `SignalingService.AnswerCallAsync` | `invoke("AnswerCall", accept, id)` | `OnCallAccepted` / `OnCallDeclined` | `OnCall*FromJS` |
| `SignalingService.HangUpAsync` | `invoke("HangUp")` | `OnCallEnded` / `OnSignalReceived` | `OnCallEndedFromJS` 等 |
| `SignalingService.RejoinAsync` | `invoke("Join", username)` | `OnReconnecting` / `OnReconnected` / `OnDisconnected` | 同名 FromJS ×3 |
| `WebRTCService.*` ×13 | `setDotNetRef/getUserMedia/createPeerConnection/createOffer/createAnswer/setRemoteDescription/addIceCandidate/toggleMute/isMuted/playRingtone/stopRingtone/closeConnection(s)/stopLocalStream/setTitle` | `OnIceCandidate(partnerId, json)` | `WebRTCService.OnIceCandidateFromJS` |

> ⚠️ 教训：JS 的 `invokeMethodAsync(id)` 必须与 `[JSInvokable("id")]` 完全一致。默认取方法名曾导致 10 个回调全部静默失效（提交 0bb7b02 修复）。

## 6. Hub 方法与 IWebRTCHub 事件对照（信号状态机）

| Hub 方法 (server-bound) | 校验分支 | 下行事件 (client-bound) |
|---|---|---|
| `Join(username)` | — | `updateUserList` → All |
| `CallUser(string targetId)` | target 离线 | `callDeclined("has left")` |
| | target 忙 | `callDeclined("already in a call")` |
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
| `OnDisconnectedAsync` | — | 复用 `HangUp()` + `RemoveUser` + `updateUserList` |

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
| `Scripts/signalingBridge.js` · `Scripts/webrtcInterop.js` | ✅ 在用（ES 模块，按需 import） |
| `lib/signalr.min.js` | ✅ 在用（**@microsoft/signalr 3.1.31** UMD，signalingBridge 按需注入，P11） |
| `lib/msgpack5.min.js` + `lib/signalr-protocol-msgpack.min.js` | ✅ 在用（MessagePack 协议，3.1.31；bridge 特性检测，失败自动回退 JSON） |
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
