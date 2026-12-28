/**
 * SignalR Signaling Bridge — ES module.
 * Maintains the browser-side SignalR connection to the WebRTCHub and forwards
 * hub callbacks to .NET through the DotNetObjectReference passed by
 * SignalingService. Loaded on demand via IJSRuntime "import".
 * Requires the @microsoft/signalr UMD global (lib/signalr.min.js) loaded by App.razor.
 */

let connection = null;
let dotNetRef = null;

// R4: withAutomaticReconnect only covers transient network drops. When the
// SERVER restarts, onclose fires, the hub state is gone and the tab would
// sit disconnected forever — reconnect with backoff and re-Join instead.
const RECONNECT_MAX_ATTEMPTS = 6;
let restartParams = null;      // { hubUrl, username } captured at start()
let stopRequested = false;
let reconnectAttempts = 0;
let touchTimer = null;         // C1 heartbeat

// Perf P11: the SignalR UMD bundles (~270 KB raw, ~85 KB compressed) are no
// longer loaded on every page render. They are injected on demand the first
// time start() runs — i.e. after the user has entered a name and granted mic
// access. The browser caches them, and MapStaticAssets serves them compressed.
function loadScript(src) {
    return new Promise((resolve, reject) => {
        const s = document.createElement("script");
        s.src = src;
        s.onload = resolve;
        s.onerror = () => reject(new Error("Failed to load " + src));
        document.head.appendChild(s);
    });
}

let scriptsLoaded = null;

function ensureSignalR() {
    if (!scriptsLoaded) {
        scriptsLoaded = loadScript("/lib/signalr.min.js");
    }
    return scriptsLoaded;
}

let msgpackLoaded = null;

function ensureMessagePack() {
    // Load order matters: signalr core first, then the protocol bundle which
    // ATTACHES to the signalR global (v11: signalR.protocols.msgpack, and the
    // @msgpack/msgpack parser is bundled IN — the separate msgpack5 UMD from
    // the 3.1 era is gone).
    msgpackLoaded ??= ensureSignalR()
        .then(() => loadScript("/lib/signalr-protocol-msgpack.min.js"))
        .catch((e) => {
            console.warn("SignalR: MessagePack bundles failed to load, using JSON", e);
        });
    return msgpackLoaded;
}

/** Connect to the hub, wire callbacks and join as username in room (N9). Resolves to the connection id. */
export async function start(hubUrl, ref, username, room) {
    dotNetRef = ref;
    restartParams = { hubUrl, username, room: room || "Main" };
    stopRequested = false;
    reconnectAttempts = 0;

    await ensureSignalR();

    var builder = new signalR.HubConnectionBuilder()
        .withUrl(hubUrl, {
            // Perf P7: server is WebSockets-only — skip the negotiate round-trip.
            skipNegotiation: true,
            transport: signalR.HttpTransportType.WebSockets,
        })
        .withAutomaticReconnect()
        .configureLogging(signalR.LogLevel.Warning);

    // Perf P6: prefer the MessagePack hub protocol (smaller/faster frames than
    // JSON — no string escaping of SDP blobs). Feature-detected and deferred
    // (perf P11); missing bundles or appConfig.useMessagePack = false fall
    // back to the default JSON protocol.
    var allowMsgpack = !(window.appConfig && window.appConfig.useMessagePack === false);
    if (allowMsgpack) {
        await ensureMessagePack();
        var mp = window.signalR && signalR.protocols && signalR.protocols.msgpack;
        if (mp && mp.MessagePackHubProtocol) {
            try {
                builder.withHubProtocol(new mp.MessagePackHubProtocol());
            } catch (e) {
                console.warn("SignalR: MessagePack unavailable, using JSON protocol", e);
            }
        }
    }

    connection = builder.build();

    // ── Hub → .NET callbacks (ids must match [JSInvokable("...")] names) ──
    const on = (event, handler) => connection.on(event, (...args) => {
        // During hub churn the .NET handler can reject (its outbound RPC hits
        // the dying connection) — swallow HERE or every frame during a
        // restart/deploy becomes an unhandled Promise rejection (pageerror).
        Promise.resolve(dotNetRef.invokeMethodAsync(handler, ...args))
            .catch((e) => console.warn("Signaling: handler " + handler + " failed", e));
    });

    on("updateUserList", "OnUserListUpdated");
    // D1: delta events.
    on("userJoined", "OnUserJoined");
    on("userLeft", "OnUserLeft");
    on("userBusy", "OnUserBusy");
    on("incomingCall", "OnIncomingCall");
    // M1/M2: mesh join notifications.
    on("callStarted", "OnCallStarted");
    on("callJoined", "OnCallJoined");
    on("callAccepted", "OnCallAccepted");
    on("callDeclined", "OnCallDeclined");
    on("callEnded", "OnCallEnded");
    on("receiveSignal", "OnSignalReceived");
    on("serverShuttingDown", "OnServerShutdown"); // #10

    // ── Connection state → .NET ──
    connection.onreconnecting((error) =>
        Promise.resolve(dotNetRef.invokeMethodAsync("OnReconnecting", error ? error.message : ""))
            .catch((e) => console.warn("Signaling: OnReconnecting failed", e)));
    connection.onreconnected((connectionId) =>
        Promise.resolve(dotNetRef.invokeMethodAsync("OnReconnected", connectionId || ""))
            .catch((e) => console.warn("Signaling: OnReconnected failed", e)));
    connection.onclose((error) =>
    {
        Promise.resolve(dotNetRef.invokeMethodAsync("OnDisconnected", error ? error.message : ""))
            .catch((e) => console.warn("Signaling: OnDisconnected failed", e));
        scheduleColdReconnect(); // R4
    });

    await connection.start();
    console.log("Signaling: Connected, joining as " + username);
    // Join returns the authoritative connection id — under skipNegotiation the
    // client's connection.connectionId is undefined (E2E bug found by T1).
    const connectionId = await connection.invoke("Join", username, restartParams.room);

    // C1: heartbeat so Redis presence/call TTLs survive an idle lobby session.
    // C16: with the in-process registry nothing carries a TTL, so skip the
    // pointless RPC entirely (the hub-side Touch stays for Redis deployments).
    clearInterval(touchTimer);
    if (window.appConfig && window.appConfig.distributed) {
        touchTimer = setInterval(() => {
            try { connection.invoke("Touch").catch(() => { /* reconnect path handles loss */ }); }
            catch (e) { /* connection already gone */ }
        }, 20000);
    }

    return connectionId;
}

/** Invoke a hub method, forwarding extra arguments to the server. */
export function invoke(methodName, ...args) {
    // #20: a dead/restarting hub must never reject into the WASM handler
    // chain (unhandled rejections at the bridge boundary); callers see the
    // consequence through connection-state events instead.
    return connection.invoke(methodName, ...args).catch((e) => {
        console.warn("Signaling: " + methodName + " failed", e);
        return undefined;
    });
}

// R4: exponential backoff (1,2,4,8,16,30 s) re-connection after a server
// restart; success re-Joins (fresh connection id) and notifies .NET through
// the standard OnReconnected callback so the session re-syncs.
function scheduleColdReconnect() {
    if (stopRequested || !restartParams || reconnectAttempts >= RECONNECT_MAX_ATTEMPTS) {
        return;
    }

    const attempt = ++reconnectAttempts;
    const delay = Math.min(30000, 1000 * Math.pow(2, attempt - 1));
    console.log("Signaling: connection closed, retrying in " + (delay / 1000) + "s (attempt " + attempt + ")");

    setTimeout(() => {
        if (stopRequested || !restartParams) return;
        start(restartParams.hubUrl, dotNetRef, restartParams.username, restartParams.room)
            .then((connectionId) =>
                dotNetRef.invokeMethodAsync("OnReconnected", connectionId || ""))
            .catch((err) => {
                // T2: the auth cookie expired (hub [Authorize] answers 401/403) —
                // retrying is pointless, send the user back to the login page.
                const status = err && (err.statusCode || (err.response && err.response.status));
                if (status === 401 || status === 403) {
                    console.warn("Signaling: session expired, returning to login");
                    stopRequested = true;
                    window.location.assign("/login?expired=1");
                    return;
                }
                scheduleColdReconnect();
            });
    }, delay);
}

/** Stop and disconnect */
export function stop() {
    stopRequested = true;
    clearInterval(touchTimer);
    touchTimer = null;
    if (connection) {
        return connection.stop();
    }
}
