# Changelog

## Round 4 — R4 series (2026-12-28)

Origin isolation (COOP/COEP/CORP), dark mode (prefers-color-scheme), full client i18n
(en + zh UiText dictionary via appConfig.lang), and E2EE chat: per-leg ECDH P-256 +
HKDF → AES-GCM negotiated ON the DataChannel (0x1F k/ok/e frame protocol, per-line
random IV, 🔒 indicator) — found & fixed two real handshake bugs along the way
(key share sent pre-open; ECDH key PAIR passed where privateKey expected).


Notable milestones of the audit→fix cycles (detailed rationale lives in every
commit body; the living architecture is [docs/CODEGRAPH.md](docs/CODEGRAPH.md)).

## Round 3 — G-series (2026-12-28)

Hot-path scale + product polish: SendSignal relay collapsed to ONE store
operation with a 30 s TTL-touch gate (Redis: single Lua; in-proc: single lock)
then switched to EVALSHA script-hash execution; broadcaster periodic per-room
FULL resync bounds multi-instance delta drift; lobby list render cap;
Permissions-Policy + Referrer-Policy + configurable cookie SameSite; CSP
script-src moves from unsafe-inline to per-request nonces; per-IP new-connection
rate limit; graceful-shutdown broadcast (`serverShuttingDown`) with honest
client state; live audio-level meters folded into the existing stats hop;
typing indicators (control frames on the chat channel); per-call quality
summaries recorded into the CDR (SQLite/Postgres auto-migrate a `quality`
column); friendly mic-error texts; M/H global shortcuts; account pre-fill +
room discovery (`GET /api/rooms` datalist); PWA offline shell (manifest +
network-first service worker); 3 new browser E2E flows (leave/re-join, TURN
REST leg, mid-call server restart), docker-compose for the full local matrix,
CI cache/concurrency/timeout, metrics runbook.

## Round 2 — F-series (2026-12-27, same day as first release on .NET 11)

Nine suspected defects fixed (Redis Touch renewed the wrong key; rejoin dropped
the room; chat archive clobbered; ringtone droned forever; WHIP desync + no ICE;
throttler could deadlock SDP negotiation; orphaned second incoming; remote-track
attach race; rejected joins reported success), security hardening (hub-side
display-name validation, per-request CSP WebSocket pinning, auth-gated
window.appConfig + placeholder-TURN skip, returnUrl + logout rate limiting),
architecture (shared Redis multiplexer, disposal forwarding, mic release on
disconnect, typed+interval-correct stats, browser SignalR UMD 3.1→11),
dead-code sweep and full doc realignment; test base 120→132 unit, E2E 2→4.

## Round 1 — P/S/R/T/C/N/M/W/A/E/B/S2 series (2026-12-25/26)

MVC+jQuery → Blazor (interactive WASM) migration; CallSession state machine;
CallRegistry atomic in-proc store + Redis distributed store (Lua compound ops,
TTL self-heal, cluster hash tags); perfect negotiation; DataChannel chat;
C1 chat/rooms/screen-share; CDR on SQLite/PostgreSQL; WHIP ingest; token-bucket
hub throttle; antiforgery/cookie auth; Playwright E2E; bUnit suite; CI gates
(format, warnaserror, boot smoke, Redis + Postgres services).
