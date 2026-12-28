# WebRTC Audio Caller — Blazor Edition

[![CI](https://github.com/felixyangyicheng/AudioWebRTC/actions/workflows/ci.yml/badge.svg)](https://github.com/felixyangyicheng/AudioWebRTC/actions/workflows/ci.yml)

Peer-to-peer audio calling demo using **WebRTC** for media and **SignalR** for signaling, built with **ASP.NET Core Blazor**. Includes mesh conferences, P2P text chat (DataChannels), SQLite call-history (CDR), optional Wowza WHIP publishing and optional Redis for distributed hub state.

Originally an MVC + jQuery app (ASP.NET Core 2.1), migrated to .NET 11 and now running its interactive UI as **Blazor WebAssembly** (Web App static shell + interactive-WASM page) with a pure C# UI and minimal ES-module JS bridges.

## Architecture

Full code graph (project deps, type graph, signaling sequence, C#↔JS interop map): see [docs/CODEGRAPH.md](docs/CODEGRAPH.md).

```
Browser                                  Server
┌─────────────────────────────────┐     ┌──────────────────────────────────┐
│  WASM app (WowzaSample.Client)  │     │ Static shell: App / Routes /     │
│  Home.razor + CallSession       │◄────│ MainLayout (SSR, MapStaticAssets)│
│  SignalingService ─┐ in-process │     │                                  │
│  WebRTCService ────┤ JS bridges │     │ WebRTCHub  (/Hubs/WebRTCHub)     │
│  SignalR JS client ┼──────────────────│ CallRegistry: in-proc | Redis    │
│  WebRTC (P2P media)│            │     │ IUserListBroadcaster (coalesced) │
└────────────────────┴────────────┘     └──────────────────────────────────┘
```

- **Interactive UI runs in WebAssembly** — Home, dialogs, CallTimer and the call state machine live in `WowzaSample.Client`; user actions and JS interop never cross a network boundary (perf P16). The server keeps only the static shell plus the hub.
- **SignalR Hub** (`WebRTCHub.cs`) — unchanged signaling state machine (Join, CallUser, AnswerCall, HangUp, SendSignal)
- **Mesh calls** — dialing an in-call user joins their conference; every member keeps one WebRTC leg per partner (`callJoined`/`callStarted`); partial hangup drops one leg only
- **Perfect negotiation** — single-initiator SDP (caller/joiner offers audio+chat in one SDP; answerers only answer): no glare, no m-line reorder races
- **Text chat** — DataChannel "chat" per leg, P2P, queued while connecting, never touches the hub
- **Screen sharing (N10)** — getDisplayMedia video track added to every live leg, per-partner video lanes
- **Rooms (N9)** — named lobbies; presence, dialing and deltas are room-scoped
- **TURN REST (N11)** — optional ephemeral HMAC credentials (`Turn:ApiKey`) instead of static secrets
- **CDR** — every destroyed call recorded to SQLite (`Sqlite:Path`, on by default: `cdr.db`; set it to an empty string to disable; PostgreSQL via `Postgres:ConnectionString` for multi-instance): participants, start/end, duration, reason; lobby "Recent Calls" panel shows only YOUR calls (B10)
- **Wowza (W1)** — optional WHIP ingest publish of the mic (`Wowza:IngestUrl`), CSP-pinned
- **CallRegistry** (`Services/CallRegistry.cs`) — thread-safe singleton for users/calls/offers; compound ops (`TryStartCall`, `LeaveCall`) are atomic
- **Distributed option** — set the `SignalR:Redis` config key and hub state moves to `RedisCallRegistry` (Lua-atomic compound ops, perf/scale P15)
- **CallSession** (`Shared/Services/CallSession.cs`) — unit-testable call state machine behind `ISignaling`/`IMediaBridge`; Home.razor is a thin view
- **Signaling** — lightweight JS bridge (`signalingBridge.js`, ES module loaded on demand) maintains the browser's SignalR connection; `SignalingService` (shared) drives it in-process under WASM
- **WebRTC** — `WebRTCService` (shared) wraps all browser WebRTC APIs through `webrtcInterop.js` (ES module bridge)
- **UI** — Blazor component `Home.razor` (client) with native dialogs, toast notifications, connection status bar

## Project Structure

```
AudioWebRTC/
├── WowzaSample.Shared/              # Shared by server + WASM client
│   ├── Models/WebRTCModels.cs       # User, UserCall, CallOffer
│   ├── Hubs/IWebRTCHub.cs           # Strongly-typed hub interface
│   ├── Services/
│   │   ├── CallSession.cs           # Call state machine (unit tested)
│   │   ├── Abstractions.cs          # ISignaling / IMediaBridge contracts
│   │   ├── JsInteropGuard.cs        # BL0016-safe interop wrappers
│   │   ├── WebRTCService.cs         # WebRTC API wrapper (ES-module bridge)
│   │   └── SignalingService.cs      # SignalR client bridge (ES-module)
│   └── Dialogs/ToastService.cs      # Scoped toast events (used by client UI)
├── WowzaSample.Client/              # Interactive WebAssembly UI (perf P16)
│   ├── Program.cs                   # WASM entry + per-circuit DI
│   ├── Pages/Home.razor             # Main call UI (@rendermode interactive WASM)
│   └── Components/
│       ├── CallTimer.razor          # Self-ticking mm:ss timer (perf P1)
│       └── Dialogs/                 # UserNamePrompt / IncomingCallDialog / ToastContainer
├── WowzaSample/                     # Server: static shell + hub
│   ├── Program.cs                   # 10-line wiring skeleton only
│   ├── Startup/                     # Per-concern startup partials
│   │   ├── Startup.Cors.cs          #   CORS policy
│   │   ├── Startup.SignalR.cs       #   SignalR + optional Redis backplane
│   │   ├── Startup.State.cs         #   ICallRegistry (in-proc | Redis) + broadcaster
│   │   ├── Startup.Blazor.cs        #   Razor Components + render modes
│   │   ├── Startup.Pipeline.cs      #   Middleware order (MapStaticAssets)
│   │   └── Startup.Endpoints.cs     #   Hub + component endpoints (+ client assembly)
│   ├── Components/                  # App.razor / Routes.razor / Layout/MainLayout.razor (static SSR)
│   ├── Hubs/WebRTCHub.cs            # SignalR signaling hub
│   ├── Services/                    # CallRegistry / RedisCallRegistry / UserListBroadcaster
│   └── wwwroot/Scripts/             # signalingBridge.js + webrtcInterop.js (ES modules)
├── WowzaSample.Tests/               # xUnit + Moq + bUnit (177 unit/component tests)
├── WowzaSample.Tests.Integration/   # WebApplicationFactory pipeline tests (no browser)
└── WowzaSample.Tests.E2E/           # Playwright browser flows (opt-in, E2E_ENABLED=1)
```

## Quick Start

### Prerequisites
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (11.0.100+)
- A modern browser (Chrome, Edge, Firefox, Opera)

### Run
```bash
dotnet run --project WowzaSample
```
Open two browser tabs at `https://localhost:5001`, sign in with two different accounts (demo cookie login — any name, no password), then enter a display name in each tab and click a user to call.

### Test
```bash
dotnet test
```

Four layers: hub/session/registry **unit tests** + **bUnit** component tests (`dotnet test`, always on), an optional **Redis-backed registry suite** (set `WEBRTC_REDIS_CONNECTION`), **integration tests** over the real pipeline via `WebApplicationFactory` (auth gate, antiforgery login, CSP/nonce, hub 401, health — no browser), and a **Playwright browser E2E** of the whole call flow (`WowzaSample.Tests.E2E`, opt-in) covering: 1:1 call + chat + quality + CDR reload, 3-way mesh with partial hangup, room isolation, chat-archive persistence across reload, leave-lobby + re-join, TURN-REST credential issuance (CI `turn-rest` leg) and a mid-call **server restart** recovery (fresh sign-in, rebuilt lobby):
```bash
pwsh WowzaSample.Tests.E2E/bin/Debug/net11.0/playwright.ps1 install chromium
E2E_ENABLED=1 dotnet test WowzaSample.Tests.E2E
```
CI (`.github/workflows/ci.yml`) runs all of them, plus `dotnet format` gating and an app-boot smoke test.

Want every Redis/Postgres-backed leg locally too? `docker compose up -d` (#21)
starts redis:7 + postgres:17, and the env vars above light up each suite;
`SignalR__Redis="localhost:6379,abortConnect=false" E2E_ENABLED=1 dotnet test WowzaSample.Tests.E2E`
runs the browser flows against the DISTRIBUTED registry.

## Operations

- **Readiness**: `GET /health` (anonymous) reports the `cdr` sink always and
  `redis-state` when `SignalR:Redis` is configured — `Unhealthy` answers 503 so
  load balancers eject the node; `Degraded` (slow Redis / dead recording sink)
  still serves traffic.
- **Counters (#24)**: the hub emits a `WowzaWebRTC.Signaling` `Meter`
  (`signaling.joins`, `signaling.calls.started|ended`, `signaling.calls.mesh-joins`,
  `signaling.rejections`) — watch with `dotnet-counters monitor -p <pid>`, or
  hook any `MeterListener`/OTLP sidecar; no exporter package is bundled by design.
- **Logs**: every hub invocation runs inside a `ConnectionId` log scope (N8) and
  destroyed calls log a one-line CDR summary at Information.

## Key Features

- **Audio-only** one-to-one calls via WebRTC
- **Blazor native UI** — no jQuery, no alertify, no hand-written DOM manipulation
- **Connection status bar** — live feedback on SignalR connectivity (connected / reconnecting / disconnected)
- **Ringtone** — Web Audio API tone on incoming calls
- **Call timer** — live `mm:ss` display during active calls
- **Mute toggle** — microphone mute/unmute button
- **Tab title notification** — flashes "📞 Incoming Call" when someone calls
- **Toast notifications** — non-blocking success/warning/error messages
- **Auto-reconnect** — SignalR client reconnects on connection loss with user feedback
- **TURN/STUN** — configurable ICE servers via `window.appConfig` in `App.razor`
- **E2EE chat (R4)** — per-leg ECDH P-256 + HKDF + AES-GCM inside the DataChannel (unauthenticated demo-grade), 🔒 shown once engaged
- **i18n (R4)** — client UI ships en + zh (Ui:Language / Accept-Language); hub reason strings stay English
- **Dark mode (R4)** — full palette via `prefers-color-scheme`, no toggle needed
- **Origin isolation (R4)** — COOP/COEP/CORP locked to same-origin (crossOriginIsolated WASM)
- **Audio meters, typing hints, M/H shortcuts, leave-lobby, PWA offline shell, per-call quality summaries in the CDR** — see CHANGELOG

## Configuration

### ICE Servers
TURN settings are configuration-driven (S1) — `Turn:Urls` / `Turn:Username` /
`Turn:Credential` in `appsettings.json`, or keep secrets out of git with
user-secrets:
```bash
dotnet user-secrets --project WowzaSample set "Turn:Urls" "turn:yourserver:3478?transport=udp"
dotnet user-secrets --project WowzaSample set "Turn:Username" "your-user"
dotnet user-secrets --project WowzaSample set "Turn:Credential" "your-pass"
```
They are server-rendered (signed-in visitors only) into `window.appConfig.turnServer`
(empty or placeholder `urls` skips TURN). Production should prefer the built-in TURN
REST API: set `Turn:ApiKey` to the coturn `use-auth-secret` and browsers fetch
short-lived HMAC credentials (RFC 9304) from `/api/turn-credentials` instead (N11).
Optionally set `Auth:Password` (user-secrets) to require a shared sign-in password.

### CORS
Allowed browser origins come from configuration (S5): `Cors:AllowedOrigins` in
`appsettings.json` / environment — it falls back to the dev localhost list when unset.

### Limits
`Limits:MaxUsers` (default 500) caps the lobby; `Limits:MaxPendingOffersPerCaller`
(default 3) caps unanswered outbound calls per user (S3). Redis-backed state
(`SignalR:Redis`) additionally self-heals crashed instances via TTL + `hub.Touch`
heartbeats (C1).

### Wire protocol
SignalR uses **MessagePack** frames when the browser bundles are present
(smaller/faster than JSON — no string escaping of SDP payloads). Set
`window.appConfig.useMessagePack = false` in `App.razor` to force the JSON
protocol; the client falls back to JSON automatically if the bundles fail to load.

### SignalR scale-out
Set `SignalR:Redis` in `appsettings.json` (e.g. `localhost:6379,abortConnect=false`) and
the app becomes fully multi-instance: the same connection string enables BOTH the SignalR
broadcast backplane AND the distributed `RedisCallRegistry` domain state (Lua-atomic
compound ops + TTL self-heal, P15/C1) over ONE shared StackExchange.Redis multiplexer.
Unset = in-process `CallRegistry` + single-instance broadcast.

Hosting note (#7): the app assumes **same-origin** hosting (page, hub and WebSocket
share one host; the auth cookie stays `SameSite=Lax`, which browsers do NOT send on
cross-site WebSocket handshakes). If you must split origins, set `Auth:CookieSameSite`
to `None` (Secure is then forced) and list the frontend origin in `Cors:AllowedOrigins`.

## Tech Stack

| Layer | Technology |
|-------|-----------|
| Framework | ASP.NET Core 11.0.1 (GA) |
| UI | Blazor Web App — static shell + interactive WebAssembly page (P16) |
| Real-time | SignalR (signaling) + WebRTC (media) |
| Testing | xUnit 2.9 + Moq 4.20 + bUnit 1.40 + WebApplicationFactory + Playwright E2E (177 unit/component + 7 integration + 7 browser flows) |
| Browser APIs | getUserMedia, RTCPeerConnection, Web Audio API |
