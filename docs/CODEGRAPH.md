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
Startup/Startup.Cors.cs       ← AddAppCors       CORS 白名单
Startup/Startup.SignalR.cs    ← AddAppSignalR    AddSignalR + msgpack + 可选 Redis backplane + WS-only/keepalive
Startup/Startup.State.cs      ← AddAppState      ICallRegistry（内存|Redis 二选一）+ Broadcaster
Startup/Startup.Blazor.cs     ← AddAppBlazor     RazorComponents + Server/WASM 渲染模式
Startup/Startup.Pipeline.cs   ← UseAppPipeline   StaticFiles → Cors → Antiforgery
Startup/Startup.Endpoints.cs  ← MapAppEndpoints  /Hubs/WebRTCHub + Razor components + Client 附加程序集
```

## 8. 资产清单（wwwroot，2026-12 清理后）

| 路径 | 状态 |
|---|---|
| `Scripts/signalingBridge.js` · `Scripts/webrtcInterop.js` | ✅ 在用（ES 模块，按需 import） |
| `lib/signalr.min.js` | ✅ 在用（**@microsoft/signalr 3.1.31** UMD 全局，App.razor 引入） |
| `lib/msgpack5.min.js` + `lib/signalr-protocol-msgpack.min.js` | ✅ 在用（MessagePack 协议，3.1.31；bridge 特性检测，失败自动回退 JSON） |
| `Content/bootstrap/css` + `Content/icomoon` + `Content/Site.css` | ✅ 在用（样式/图标） |
| `Content/icomoon/fonts/icomoon.woff2` | ✅ 在用（**7 字形子集**，1.2 KB；woff 为旧浏览器回退） |
| ~~lib/jquery · lib/bootstrap · adapter.js · utilsRTC.js · 非min signalr~~ | 🗑 已删除（提交 8334e4f，−2.8 MB） |

## 9. 性能要点速览（P1–P9 已落地）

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
