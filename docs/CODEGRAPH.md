# CodeGraph — AudioWebRTC (WowzaSample)

代码结构 / 依赖 / 调用流图谱。基于 2026-12-25 仓库状态（.NET 11 GA 升级后）。

## 1. 项目依赖图

```mermaid
graph TD
    subgraph Solution["WowzaSample.sln"]
        S["WowzaSample.Shared<br/>(classlib · net11.0)<br/>Models + IWebRTCHub"]
        C["WowzaSample.Client<br/>(Blazor WASM · net11.0)<br/>Auto 模式引导"]
        W["WowzaSample<br/>(SDK.Web · net11.0)<br/>Blazor Web App + SignalR Hub"]
        T["WowzaSample.Tests<br/>(xUnit + Moq)<br/>WebRTCHub 状态机测试"]
    end
    W -->|ProjectReference| C
    W -->|ProjectReference| S
    C -->|ProjectReference| S
    T -->|ProjectReference| W
    T -->|ProjectReference| S
    W -.->|PackageReference| P1["Microsoft.AspNetCore.Components<br/>.WebAssembly.Server 11.0.1"]
    C -.-> P2["Components.WebAssembly + DevServer 11.0.1"]
    T -.-> P3["xunit 2.9 · Moq 4.20 · Test.Sdk"]
```

## 2. 运行时组件图（请求路径）

```mermaid
graph LR
    subgraph Browser["浏览器"]
        SR["SignalR JS Client<br/>wwwroot/lib/signalr.min.js"]
        SB["signalingBridge.js<br/>(window.signalingBridge)"]
        WI["webrtcInterop.js<br/>(window.webrtcBridge)"]
        RTC["RTCPeerConnection<br/>getUserMedia / Web Audio"]
        BJ["blazor.web.js<br/>(circuit /_blazor)"]
        SB --> SR
        SB -->|invokeMethodAsync<br/>OnUserListUpdated 等 9 个回调| SIG
        WI -->|DotNetObjectReference<br/>OnIceCandidateFromJS| WRTC
        WI --> RTC
    end
    subgraph Server["ASP.NET Core (WowzaSample)"]
        HOME["Home.razor<br/>页面 + 呼叫状态机 UI"]
        SIG["SignalingService<br/>(scoped · JS 桥接)"]
        WRTC["WebRTCService<br/>(scoped · JS 桥接)"]
        HUB["WebRTCHub : Hub&lt;IWebRTCHub&gt;<br/>/Hubs/WebRTCHub"]
        TS["ToastService (scoped)"]
        DI["Singleton 状态<br/>List&lt;User&gt; / List&lt;UserCall&gt; / List&lt;CallOffer&gt;"]
        HOME --> SIG & WRTC & TS
        SIG -->|IJSRuntime| SB
        WRTC -->|IJSRuntime| WI
        HUB <-->|进程内共享实例| DI
    end
    SR <-->|WebSocket / LongPolling| HUB
    BJ <-->|SignalR circuit| HOME
```

关键点：**Hub 状态（用户/通话/邀约）是进程内 Singleton `List<>`**；`SignalingService`/`WebRTCService` 只是 C# → JS 的哑管道，真正的 SignalR 连接活在浏览器里（`signalingBridge.js`），不占用服务端出站连接。

## 3. 类型图（C#）

```mermaid
classDiagram
    class User {
        +string Username
        +string ConnectionId
        +bool InCall
    }
    class UserCall {
        +List~User~ Users
    }
    class CallOffer {
        +User Caller
        +User Callee
    }
    class IWebRTCHub {
        <<interface · 客户端契约>>
        +updateUserList(List~User~) Task
        +incomingCall(User) Task
        +callAccepted(User) Task
        +callDeclined(User, string) Task
        +callEnded(User, string) Task
        +receiveSignal(User, string) Task
    }
    class WebRTCHub {
        <<Hub~IWebRTCHub~>>
        +Join(string) Task
        +CallUser(User) Task
        +AnswerCall(bool, User) Task
        +HangUp() Task
        +SendSignal(string, string) Task
        +OnDisconnectedAsync(Exception) Task
        -SendUserListUpdate() Task
        -GetUserCall(string) UserCall?
    }
    class SignalingService {
        <<IAsyncDisposable>>
        +StartAsync(hubUrl, username) Task
        +CallUserAsync/AnswerCallAsync/HangUpAsync/SendSignalAsync/RejoinAsync
        -JSInvokable 回调 ×9
    }
    class WebRTCService {
        <<IAsyncDisposable>>
        +InitializeAsync/GetUserMediaAsync/…PeerConnection…/CreateOfferAsync/CreateAnswerAsync
        +ToggleMuteAsync/PlayRingtoneAsync/StopRingtoneAsync
        +event OnIceCandidate
    }
    class ToastService {
        +ShowInfo/ShowError/ShowSuccess/ShowWarning()
        +event OnToastAdded
    }
    Home ..> SignalingService : 订阅 9 事件
    Home ..> WebRTCService : 订阅 OnIceCandidate
    Home ..> ToastService
    WebRTCHub ..> IWebRTCHub : Clients 强类型
    WebRTCHub --> User & UserCall & CallOffer
    IWebRTCHub --> User
```

## 4. 一次通话的信令时序

```mermaid
sequenceDiagram
    participant A as 主叫浏览器
    participant H as WebRTCHub
    participant B as 被叫浏览器
    A->>H: Join("Alice")
    H-->>A: updateUserList
    H-->>B: updateUserList
    B->>H: Join("Bob")
    A->>H: CallUser(Bob)
    H-->>B: incomingCall(Alice)
    Note over H: _CallOffers += {Caller, Callee}
    B->>H: AnswerCall(true, Alice)
    Note over H: _CallOffers−, _UserCalls += {Alice,Bob}
    H-->>A: callAccepted(Bob)
    A->>A: createOffer → SDP
    A->>H: SendSignal(sdpOffer, Bob)
    H-->>B: receiveSignal(Alice, sdpOffer)
    B->>B: setRemote + createAnswer
    B->>H: SendSignal(sdpAnswer, Alice)
    par ICE 候选交换
        A->>H: SendSignal({candidate…}, Bob)
        H-->>B: receiveSignal
    and
        B->>H: SendSignal({candidate…}, Alice)
        H-->>A: receiveSignal
    end
    Note over A,B: P2P 音频流建立（媒体不经服务器）
    A->>H: HangUp()
    H-->>B: callEnded(Alice, "has hung up")
```

## 5. C# ↔ JS 互操作映射表

| C# 侧 (调用方) | JS 函数 | JS 侧 (回调方) | C# 接收 |
|---|---|---|---|
| `SignalingService.StartAsync` | `signalingBridge.start` | `invokeMethodAsync('OnUserListUpdated')` | `[JSInvokable] OnUserListUpdatedFromJS`（默认命名） |
| `SignalingService.*Async` | `signalingBridge.invoke('Join'/'CallUser'/'AnswerCall'/'HangUp'/'SendSignal')` | `onIncomingCall` / `onCallAccepted` / `onCallDeclined` / `onCallEnded` / `onSignalReceived` | `On*FromJS` ×5 |
| — | — | `onreconnecting/onreconnected/onclose` | `OnReconnecting/OnReconnected/OnDisconnected` |
| `SignalingService.DisposeAsync` | `signalingBridge.stop` | — | — |
| `WebRTCService.InitializeAsync` | `webrtcBridge.setDotNetRef` | `OnIceCandidateFromJS(partnerId, json)` | `WebRTCService.[JSInvokable]` |
| `WebRTCService.*Async` ×12 | `webrtcBridge.getUserMedia/createPeerConnection/createOffer/createAnswer/setRemoteDescription/addIceCandidate/toggleMute/playRingtone/stopRingtone/closeAllConnections/…` | — | — |

## 6. Hub 方法与 IWebRTCHub 事件对照（信号状态机）

| Hub 方法 (server-bound) | 校验分支 | 下行事件 (client-bound) |
|---|---|---|
| `Join(username)` | — | `updateUserList` → All |
| `CallUser(target)` | target 离线 | `callDeclined("has left")` |
| | target 忙 | `callDeclined("already in a call")` |
| | OK | `incomingCall` → target；创建 `CallOffer` |
| `AnswerCall(accept, caller)` | 应答者已消失 | （静默返回） |
| | caller 离线 | `callEnded("has left")` |
| | 拒绝 | `callDeclined("did not accept")` |
| | 无有效 offer | `callEnded("already hung up")` |
| | caller 已在他线 | `callDeclined("someone elses call")` |
| | OK | `callAccepted` → caller；创建 `UserCall`；`updateUserList` |
| `HangUp()` | 在通话中 | `callEnded("has hung up")` → 对端 |
| | 任意 | 清理本端 offers；`updateUserList` |
| `SendSignal(sdpOrCandidate, target)` | 双方有效且同在一通话 | `receiveSignal` → target |
| `OnDisconnectedAsync` | — | 复用 `HangUp()` + 移除用户 + `updateUserList` |

## 7. 资产清单（wwwroot，含死代码标记）

| 路径 | 状态 |
|---|---|
| `Scripts/signalingBridge.js` · `Scripts/webrtcInterop.js` | ✅ 在用（核心桥接） |
| `lib/signalr.min.js` | ✅ 在用（App.razor 引入） |
| `lib/adapter.js` (192 KB) | ⚠️ 未被引用 — 历史 adapter.js |
| `lib/utilsRTC.js` | ⚠️ 未被引用 |
| `lib/signalr.js` + `.map`（非 min 版） | ⚠️ 冗余副本 |
| `lib/jquery` · `lib/jquery-validation*` · `lib/bootstrap`（less 源码 + map） | ⚠️ Blazor 版不再使用，约 1.9 MB 死资产 |
| `Content/bootstrap`（v3） · `Content/icomoon` | ✅ 在用（样式 + 图标字体） |
