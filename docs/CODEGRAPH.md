# CodeGraph — AudioWebRTC (WowzaSample)

代码结构 / 依赖 / 调用流图谱。反映 2026-12-25 优化后状态（.NET 11 GA + CallRegistry + CallSession + ES 模块互操作 + Startup 拆分）。

## 1. 项目依赖图

```mermaid
graph TD
    subgraph Solution["WowzaSample.sln"]
        S["WowzaSample.Shared<br/>(classlib · net11.0)<br/>Models + IWebRTCHub"]
        C["WowzaSample.Client<br/>(Blazor WASM · net11.0)<br/>Auto 模式引导"]
        W["WowzaSample<br/>(SDK.Web · net11.0)<br/>Blazor Web App + SignalR Hub"]
        T["WowzaSample.Tests<br/>(xUnit + Moq · 39 tests)"]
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
    subgraph Browser["浏览器"]
        SR["SignalR JS Client<br/>lib/signalr.min.js (UMD global)"]
        SB["signalingBridge.js<br/>ES 模块 (import 按需加载)"]
        WI["webrtcInterop.js<br/>ES 模块 (import 按需加载)"]
        RTC["RTCPeerConnection<br/>getUserMedia / Web Audio"]
        BJ["blazor.web.js<br/>(circuit /_blazor)"]
        SB --> SR
        SB -->|invokeMethodAsync<br/>10 个 JSInvokable id| SIG
        WI -->|DotNetObjectReference<br/>OnIceCandidate| WRTC
        WI --> RTC
    end
    subgraph Server["ASP.NET Core (WowzaSample)"]
        HOME["Home.razor<br/>薄视图：渲染 + 转发"]
        CS["CallSession<br/>可测试呼叫状态机"]
        SIG["SignalingService : ISignaling"]
        WRTC["WebRTCService : IMediaBridge"]
        HUB["WebRTCHub : Hub&lt;IWebRTCHub&gt;<br/>/Hubs/WebRTCHub"]
        REG["CallRegistry (singleton)<br/>lock 保护 users/calls/offers"]
        TS["ToastService (scoped)"]
        HOME -->|订阅 Changed /<br/>IncomingCallReceived| CS
        CS --> SIG & WRTC & TS
        SIG -->|IJSObjectReference| SB
        WRTC -->|IJSObjectReference| WI
        HUB <--> REG
    end
    SR <-->|WebSocket / LongPolling<br/>+ 可选 Redis backplane| HUB
    BJ <-->|SignalR circuit| HOME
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
Startup/Startup.SignalR.cs    ← AddAppSignalR    AddSignalR + 可选 Redis backplane
Startup/Startup.State.cs      ← AddAppState      CallRegistry / Toast / 桥 / CallSession
Startup/Startup.Blazor.cs     ← AddAppBlazor     RazorComponents + Server/WASM 渲染模式
Startup/Startup.Pipeline.cs   ← UseAppPipeline   StaticFiles → Cors → Antiforgery
Startup/Startup.Endpoints.cs  ← MapAppEndpoints  /Hubs/WebRTCHub + Razor components
```

## 8. 资产清单（wwwroot，2026-12 清理后）

| 路径 | 状态 |
|---|---|
| `Scripts/signalingBridge.js` · `Scripts/webrtcInterop.js` | ✅ 在用（ES 模块，按需 import） |
| `lib/signalr.min.js` | ✅ 在用（App.razor 引入 UMD 全局） |
| `Content/bootstrap/css` + `Content/icomoon` + `Content/Site.css` | ✅ 在用（样式/图标） |
| ~~lib/jquery · lib/bootstrap · adapter.js · utilsRTC.js · 非min signalr~~ | 🗑 已删除（提交 8334e4f，−2.8 MB） |
