/**
 * SignalR Signaling Bridge — ES module.
 * Maintains the browser-side SignalR connection to the WebRTCHub and forwards
 * hub callbacks to .NET through the DotNetObjectReference passed by
 * SignalingService. Loaded on demand via IJSRuntime "import".
 * Requires the @microsoft/signalr UMD global (lib/signalr.min.js) loaded by App.razor.
 */

let connection = null;
let dotNetRef = null;

/** Connect to the hub, wire callbacks and join as username. Resolves to the connection id. */
export async function start(hubUrl, ref, username) {
    dotNetRef = ref;

    connection = new signalR.HubConnectionBuilder()
        .withUrl(hubUrl)
        .withAutomaticReconnect()
        .configureLogging(signalR.LogLevel.Warning)
        .build();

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
