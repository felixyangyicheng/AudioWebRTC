/**
 * SignalR Signaling Bridge — ES module.
 * Maintains the browser-side SignalR connection to the WebRTCHub and forwards
 * hub callbacks to .NET through the DotNetObjectReference passed by
 * SignalingService. Loaded on demand via IJSRuntime "import".
 * Requires the @microsoft/signalr UMD global (lib/signalr.min.js) loaded by App.razor.
 */

let connection = null;
let dotNetRef = null;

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
    // Load order matters: msgpack5 parser first, then the protocol bundle
    // which extends signalR.MessagePackHubProtocol.
    msgpackLoaded ??= ensureSignalR()
        .then(() => loadScript("/lib/msgpack5.min.js"))
        .then(() => loadScript("/lib/signalr-protocol-msgpack.min.js"))
        .catch((e) => {
            console.warn("SignalR: MessagePack bundles failed to load, using JSON", e);
        });
    return msgpackLoaded;
}

/** Connect to the hub, wire callbacks and join as username. Resolves to the connection id. */
export async function start(hubUrl, ref, username) {
    dotNetRef = ref;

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
        if (typeof msgpack5 === "function" && signalR.MessagePackHubProtocol) {
            try {
                builder.withHubProtocol(new signalR.MessagePackHubProtocol());
            } catch (e) {
                console.warn("SignalR: MessagePack unavailable, using JSON protocol", e);
            }
        }
    }

    connection = builder.build();

    // ── Hub → .NET callbacks (ids must match [JSInvokable("...")] names) ──
    const on = (event, handler) => connection.on(event, (...args) =>
        dotNetRef.invokeMethodAsync(handler, ...args));

    on("updateUserList", "OnUserListUpdated");
    on("incomingCall", "OnIncomingCall");
    on("callAccepted", "OnCallAccepted");
    on("callDeclined", "OnCallDeclined");
    on("callEnded", "OnCallEnded");
    on("receiveSignal", "OnSignalReceived");

    // ── Connection state → .NET ──
    connection.onreconnecting((error) =>
        dotNetRef.invokeMethodAsync("OnReconnecting", error ? error.message : ""));
    connection.onreconnected((connectionId) =>
        dotNetRef.invokeMethodAsync("OnReconnected", connectionId || ""));
    connection.onclose((error) =>
        dotNetRef.invokeMethodAsync("OnDisconnected", error ? error.message : ""));

    await connection.start();
    console.log("Signaling: Connected, joining as " + username);
    await connection.invoke("Join", username);
    return connection.connectionId;
}

/** Invoke a hub method, forwarding extra arguments to the server. */
export function invoke(methodName, ...args) {
    return connection.invoke(methodName, ...args);
}

/** Stop and disconnect */
export function stop() {
    if (connection) {
        return connection.stop();
    }
}
