/**
 * WebRTC JS Interop Bridge — ES module.
 * Imported by WebRTCService.cs via IJSRuntime "import"; every export is a plain
 * module function so Blazor never touches global namespace pollution and the
 * JS→.NET callback id (OnIceCandidate) stays in sync with [JSInvokable] names.
 */

const state = {
    connections: {},
    localStream: null,
    dotNetRef: null,
    ringtoneStop: null,
    audioCtx: null,
    // R1: remote ICE candidates arriving before the RTCPeerConnection exists
    // (a real trickle race) are queued here and flushed on creation, instead
    // of being silently dropped.
    pendingCandidates: {},
    // C1: per-partner "chat" DataChannels (P2P text, never touches the hub).
    channels: {},
    // N6: getStats baselines for per-leg quality (RTT/loss/kbps).
    lastStats: {},
    // Lines sent before the channel reaches "open" are queued and flushed.
    chatQueue: {},
    // FIX (R1 analogue): remote tracks can land BEFORE Blazor renders the
    // partner's <audio>/<video data-partner> lane — the old ontrack silently
    // dropped the stream in that race (mesh join: callJoined → render → track).
    // Stranded { stream, kind } entries are flushed by a MutationObserver the
    // moment their lane appears in the DOM.
    pendingTracks: {},
};

let trackObserver = null;

// ── #11: audio levels (local mic + per remote leg) ──
// Tap each stream through an AnalyserNode (NOT to destination — that would
// echo) and RMS-sample it when the quality poller asks. The shared AudioContext
// is reused (P10); it is unlocked by the getUserMedia gesture at join time.
let micTap = null;                  // { an, data }
const remoteTaps = {};              // partnerId -> { an, data }

function makeTap(stream) {
    try {
        if (!stream || stream.getAudioTracks().length === 0) return null;
        const Ctor = window.AudioContext || window.webkitAudioContext;
        if (!Ctor) return null;
        if (!state.audioCtx) state.audioCtx = new Ctor();
        if (state.audioCtx.state === "suspended") state.audioCtx.resume();
        const an = state.audioCtx.createAnalyser();
        an.fftSize = 512;
        state.audioCtx.createMediaStreamSource(stream).connect(an);
        return { an, data: new Uint8Array(an.fftSize) };
    } catch (e) {
        return null;
    }
}

function levelOf(tap) {
    if (!tap) return 0;
    try {
        tap.an.getByteTimeDomainData(tap.data);
        let sum = 0;
        for (let i = 0; i < tap.data.length; i++) {
            const v = (tap.data[i] - 128) / 128;
            sum += v * v;
        }
        return Math.min(1, Math.round(100 * Math.sqrt(sum / tap.data.length)) / 100);
    } catch (e) {
        return 0;
    }
}

/** Attach a stranded remote stream if its lane now exists; true when flushed. */
function tryAttachPending(partnerId) {
    const entry = state.pendingTracks[partnerId];
    if (!entry) return false;
    const el = document.querySelector(
        (entry.kind === "video" ? "video" : "audio") + '[data-partner="' + partnerId + '"]');
    if (!el) return false;
    el.srcObject = entry.stream;
    if (el.play) { el.play().catch(() => { /* autoplay policies */ }); }
    if (entry.kind === "video") { el.style.display = "block"; }
    if (entry.kind !== "video" && !remoteTaps[partnerId]) remoteTaps[partnerId] = makeTap(entry.stream);
    delete state.pendingTracks[partnerId];
    if (Object.keys(state.pendingTracks).length === 0 && trackObserver) {
        trackObserver.disconnect();
        trackObserver = null;
    }
    return true;
}

function watchForLanes() {
    if (trackObserver || typeof MutationObserver === "undefined") return;
    trackObserver = new MutationObserver(() => {
        Object.keys(state.pendingTracks).forEach((id) => {
            if (tryAttachPending(id)) {
                console.log("WebRTC: attached deferred stream for " + id);
            }
        });
    });
    trackObserver.observe(document.body, { childList: true, subtree: true });
}

// N7: chat transcript persistence (browser localStorage, keyed by display name).
// The hub never sees chat payloads (P2P), so the browser is the archive.
window.chatStore = {
    save(account, json) {
        try {
            localStorage.setItem("webrtc-chat-" + account, json);
        } catch (e) { /* storage unavailable (private mode / quota) */ }
    },
    load(account) {
        try {
            return localStorage.getItem("webrtc-chat-" + account) || "[]";
        } catch (e) {
            return "[]";
        }
    },
};

function bindChatChannel(partnerId, channel) {
    state.channels[partnerId] = channel;
    // Debug surface for E2E diagnostics.
    window.__chatState = window.__chatState || {};
    window.__chatState[partnerId] = channel.readyState;
    channel.onstatechange = () => { window.__chatState[partnerId] = channel.readyState; };
    window.__pcDump = () => {
        const out = {};
        for (const [id, pc] of Object.entries(state.connections)) {
            out[id] = {
                conn: pc.connectionState,
                ice: pc.iceConnectionState,
                sig: pc.signalingState,
                remote: pc.remoteDescription ? pc.remoteDescription.type : "none",
                local: pc.localDescription ? pc.localDescription.type : "none",
            };
        }
        return out;
    };
    channel.onopen = () => {
        // R4 E2EE: handshake starts at OPEN (k-frames sent while "connecting"
        // are silently dropped); both sides fire it, the shares cross, each
        // derives the same AES-GCM key. Unauthenticated ECDH = demo-grade.
        startChatCrypto(partnerId);
        const queued = state.chatQueue[partnerId];
        delete state.chatQueue[partnerId];
        if (queued) {
            queued.forEach((text) => { try { sendChat(partnerId, text); } catch (e) { /* ignore */ } });
        }
    };
    channel.onmessage = (ev) => {
        handleChatMessage(partnerId, String(ev.data));
    };
    channel.onclose = () => { delete state.channels[partnerId]; };
}

/* ── R4 chat E2EE ─────────────────────────────────────────────────────────
 * Frame vocabulary on the "chat" DataChannel (all human text is prefix-free):
 *   k<b64>   ECDH public key share (sent by both sides on open)
 *   ok                both keys derived → encryption engaged
 *   e<b64 iv|ct> AES-GCM encrypted chat line
 *   typing        #12 hint (always cleartext, freshness-only)
 * Pre-key human lines travel as plaintext; the transition is seamless.
 * ------------------------------------------------------------------------ */
const CRYPT_PREFIX = "";
const HKDF_INFO = "audiorrtc-chat-v1";
const cryptoStates = {}; // partnerId -> { priv, pubB64, theirPubB64, key, notified }

function toB64(buf) {
    return btoa(String.fromCharCode(...new Uint8Array(buf)));
}
function fromB64(s) {
    return Uint8Array.from(atob(s), (c) => c.charCodeAt(0));
}

async function startChatCrypto(partnerId) {
    try {
        if (!window.crypto || !crypto.subtle) return; // insecure ctx → plaintext mode
        const pair = await crypto.subtle.generateKey({ name: "ECDH", namedCurve: "P-256" }, true, ["deriveBits"]);
        const rawPub = await crypto.subtle.exportKey("raw", pair.publicKey);
        const st = cryptoStates[partnerId] = cryptoStates[partnerId] || {};
        st.priv = pair.privateKey; // the PAIR is not a CryptoKey — store privateKey
        st.pubB64 = toB64(rawPub);
        sendControl(partnerId, "k" + st.pubB64);
        console.info("Chat E2EE: share sent for " + partnerId);
        // the peer's share may have arrived while this keypair was generating
        await deriveKey(partnerId);
    } catch (e) {
        // WebCrypto unavailable — stay in plaintext mode
    }
}

function sendControl(partnerId, body) {
    const ch = state.channels[partnerId];
    if (ch && ch.readyState === "open") {
        try { ch.send(CRYPT_PREFIX + body); } catch (e) { /* ignore */ }
    }
}

async function deriveKey(partnerId) {
    const st = cryptoStates[partnerId];
    if (!st || !st.priv || !st.theirPubB64 || st.key) return;
    try {
        const theirPub = await crypto.subtle.importKey(
            "raw", fromB64(st.theirPubB64), { name: "ECDH", namedCurve: "P-256" }, false, []);
        const bits = await crypto.subtle.deriveBits({ name: "ECDH", public: theirPub }, st.priv, 256);
        const hkdf = await crypto.subtle.importKey("raw", bits, "HKDF", false, ["deriveKey"]);
        st.key = await crypto.subtle.deriveKey(
            { name: "HKDF", hash: "SHA-256", salt: new Uint8Array(32), info: new TextEncoder().encode(HKDF_INFO) },
            hkdf, { name: "AES-GCM", length: 128 }, false, ["encrypt", "decrypt"]);
        sendControl(partnerId, "ok");
        notifyCryptoState(partnerId, true);
        console.info("Chat E2EE: key derived for " + partnerId);
    } catch (e) {
        console.warn("Chat E2EE derivation failed for " + partnerId, e);
    }
}

function notifyCryptoState(partnerId, on) {
    const st = cryptoStates[partnerId];
    if (st && st.notified !== on) {
        st.notified = on;
        if (state.dotNetRef) {
            try { state.dotNetRef.invokeMethodAsync("OnChatCrypto", partnerId, on); } catch (e) { /* disposed */ }
        }
    }
}

async function handleChatMessage(partnerId, data) {
    if (data.startsWith(CRYPT_PREFIX)) {
        const body = data.slice(1);
        if (body.startsWith("k")) {
            const st = cryptoStates[partnerId] = cryptoStates[partnerId] || {};
            st.theirPubB64 = body.slice(1);
            console.info("Chat E2EE: share received from " + partnerId);
            await deriveKey(partnerId);
        } else if (body.startsWith("ok")) {
            console.info("Chat E2EE: peer confirmed for " + partnerId);
            notifyCryptoState(partnerId, true);
        } else if (body.startsWith("e")) {
            const st = cryptoStates[partnerId];
            if (!st || !st.key) return; // cannot decrypt → drop (never show garbage)
            try {
                const packed = fromB64(body.slice(1));
                const plain = await crypto.subtle.decrypt(
                    { name: "AES-GCM", iv: packed.slice(0, 12) }, st.key, packed.slice(12));
                if (state.dotNetRef) {
                    state.dotNetRef.invokeMethodAsync("OnChat", partnerId, new TextDecoder().decode(plain));
                }
            } catch (e) {
                console.warn("Chat E2EE: undecryptable frame dropped", e);
            }
        }
        return;
    }
    if (state.dotNetRef) {
        state.dotNetRef.invokeMethodAsync("OnChat", partnerId, data);
    }
}

// N11: peer ICE config. When appConfig.turnApi is set, ephemeral HMAC TURN
// credentials (RFC 9304) are fetched on demand and cached until expiry;
// otherwise the static TURN block from config is used (S1).
let cachedTurn = null; // { urls, username, credential, expires }

async function peerConfig() {
    const servers = [
        { urls: "stun:stun.l.google.com:19302" },
    ];

    const api = window.appConfig && window.appConfig.turnApi;
    if (api) {
        const now = Math.floor(Date.now() / 1000);
        if (!cachedTurn || (cachedTurn.expires || 0) - 30 < now) {
            try {
                const res = await fetch(api, { credentials: "same-origin" });
                if (res.ok) {
                    cachedTurn = await res.json();
                }
            } catch (e) {
                console.warn("WebRTC: TURN REST fetch failed", e);
            }
        }
        const exp = cachedTurn ? cachedTurn.expires || 0 : 0;
        if (cachedTurn && cachedTurn.urls && cachedTurn.username && exp - 30 >= now) {
            servers.push({
                urls: cachedTurn.urls,
                username: cachedTurn.username,
                credential: cachedTurn.credential,
            });
        }
    } else {
        const turn = window.appConfig && window.appConfig.turnServer;
        if (turn && turn.urls) {
            servers.push(turn);
        }
    }
    return { iceServers: servers };
}

// Perf P12: with window.appConfig.nonTrickle = true, ICE candidates are NOT
// relayed one-by-one over the hub; instead setLocalDescription waits (bounded)
// for gathering to finish, so the full candidate set rides inside the SDP —
// one hub round-trip per side instead of one per candidate.
// Trade-off: connection setup is delayed by the gathering time (usually
// 100–800 ms on good networks; the wait is capped below).
const NON_TRICKLE_GATHER_TIMEOUT_MS = 1500;
const gatherWaiters = {};

function isNonTrickle() {
    return !!(window.appConfig && window.appConfig.nonTrickle === true);
}

// Perfect negotiation shared step: generate the local description (offer or
// answer), optionally wait for ICE gathering (P12), relay it to .NET.
async function setLocalAndRelay(pc, partnerId) {
    await pc.setLocalDescription();
    await waitForIceGathering(pc, partnerId);
    if (state.dotNetRef) {
        state.dotNetRef.invokeMethodAsync(
            "OnLocalDescription", partnerId, JSON.stringify(pc.localDescription));
    }
}

function makeRemarkable(pc, partnerId, polite) {
    pc.onnegotiationneeded = async () => {
        // Deterministic single-initiator negotiation (T1/M2): ONLY the
        // impolite side (caller / joiner) initiates offers — it already owns
        // the chat DataChannel, so the first SDP carries audio + application
        // m-lines together. The polite side answers and never re-offers,
        // which removes glare AND m-line reordering races entirely.
        // FIX (A6): with ONE exception — after an N5 restartIce() that THIS
        // side detected (ICE failure can be one-sided), the polite peer must
        // be allowed its re-offer, or the restart marks the pc dirty and
        // nothing ever negotiates again. If the impolite side restarts too,
        // the collision is resolved by the normal polite-rollback path.
        if (polite && !pc._mayReoffer) return;
        pc._mayReoffer = false; // one budget per restart
        try {
            await setLocalAndRelay(pc, partnerId);
        } catch (e) {
            console.warn("WebRTC: negotiation failed for " + partnerId, e);
        }
    };

    pc.onicecandidate = (evt) => {
        if (evt.candidate) {
            if (!isNonTrickle() && state.dotNetRef) {
                state.dotNetRef.invokeMethodAsync("OnIceCandidate", partnerId, JSON.stringify(evt.candidate));
            }
        } else {
            console.log("WebRTC: ICE gathering complete");
            const waiter = gatherWaiters[partnerId];
            delete gatherWaiters[partnerId];
            if (waiter) waiter();
            // The "end of candidates" marker only matters while trickling;
            // in nonTrickle mode candidates ride inside the description.
            if (!isNonTrickle() && state.dotNetRef) {
                state.dotNetRef.invokeMethodAsync("OnIceCandidate", partnerId, null);
            }
        }
    };

    pc.onconnectionstatechange = () => {
        console.log("WebRTC: connection state for " + partnerId + ": " + pc.connectionState);
        window.__connState = window.__connState || {};
        window.__connState[partnerId] = {
            conn: pc.connectionState,
            ice: pc.iceConnectionState,
            sig: pc.signalingState,
            remote: pc.remoteDescription ? pc.remoteDescription.type : "none",
        };

        // N5: transient ICE failures (network handoff, brief unreachability)
        // get ONE automatic ICE-restart before .NET is told "failed".
        // restartIce() marks the pc dirty → onnegotiationneeded re-offers with a
        // fresh ICE ufrag/pwd (impolite side offers; polite just answers).
        if (pc.connectionState === "failed") {
            if (!pc._iceRetried && pc.signalingState !== "closed") {
                pc._iceRetried = true;
                pc._mayReoffer = true; // A6: let onnegotiationneeded through once
                console.warn("WebRTC: connection failed for " + partnerId + " — restarting ICE once");
                try {
                    pc.restartIce();
                } catch (e) { /* report below on next failure */ }
                return; // swallow this first failure
            }
        } else if (pc.connectionState === "connected") {
            pc._iceRetried = false; // recovery resets the one-shot budget
        }

        if (state.dotNetRef) {
            state.dotNetRef.invokeMethodAsync("OnPeerState", partnerId, pc.connectionState);
        }
    };
}

function waitForIceGathering(pc, partnerId) {
    if (!isNonTrickle() || pc.iceGatheringState === "complete") {
        return Promise.resolve();
    }
    return new Promise((resolve) => {
        gatherWaiters[partnerId] = resolve;
        setTimeout(() => {
            const waiter = gatherWaiters[partnerId];
            delete gatherWaiters[partnerId];
            if (waiter) waiter();
        }, NON_TRICKLE_GATHER_TIMEOUT_MS);
    });
}

// ── Initialization ──

/** Store the .NET object reference for callbacks */
export function setDotNetRef(dotNetRef) {
    state.dotNetRef = dotNetRef;
}

// #15: global call shortcuts (M mute, H hang up) — ignored while typing or
// with modifiers, so they never eat chat input.
let hotkeysBound = false;
export function bindHotkeys(dotNetRef) {
    if (hotkeysBound) return;
    hotkeysBound = true;
    document.addEventListener("keydown", (ev) => {
        if (ev.ctrlKey || ev.altKey || ev.metaKey) return;
        const t = ev.target;
        if (t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA" || t.isContentEditable)) return;
        const k = (ev.key || "").toLowerCase();
        if ((k === "m" || k === "h") && dotNetRef) {
            dotNetRef.invokeMethodAsync("OnHotkey", k);
        }
    });
}

/** Set document title safely (value passed as a parameter, never eval'd) */
export function setTitle(title) {
    document.title = title;
}

// ── Media ──

/** Get user audio media */
export async function getUserMedia() {
    try {
        // Re-acquire after a release: stop the PREVIOUS stream first, or its
        // tracks leak (two live mics, double AEC work, stuck recording light).
        if (state.localStream) {
            state.localStream.getTracks().forEach((t) => t.stop());
            state.localStream = null;
        }

        // Perf P8: explicit processing chain + audio-only (no video pipeline).
        const stream = await navigator.mediaDevices.getUserMedia({
            audio: {
                echoCancellation: true,
                noiseSuppression: true,
                autoGainControl: true,
            },
            video: false,
        });
        state.localStream = stream;
        const tracks = stream.getAudioTracks();
        const label = tracks.length > 0 ? tracks[0].label : "Unknown";
        micTap = makeTap(stream); // #11
        console.log("WebRTC: Got audio stream: " + label);
        return label;
    } catch (err) {
        console.error("WebRTC: getUserMedia error", err);
        // #14: raw DOMException names are useless to users — map the causes.
        const friendly = {
            NotAllowedError: "Microphone permission was denied — allow it in the address bar and retry.",
            NotFoundError: "No microphone found — plug one in (or check Bluetooth profile) and retry.",
            NotReadableError: "The microphone is busy or unreadable — close other apps using it and retry.",
            OverconstrainedError: "No microphone matches the requested settings.",
            AbortError: "Microphone capture was aborted.",
            SecurityError: "Microphone needs a secure (HTTPS) page.",
        }[err && err.name];
        throw new Error(friendly || (err && err.message) || String(err));
    }
}

/** Stop all local tracks */
export function stopLocalStream() {
    if (state.localStream) {
        state.localStream.getTracks().forEach((t) => t.stop());
        state.localStream = null;
    }
    micTap = null; // #11
}

/** Toggle mute on the local audio track */
export function toggleMute() {
    if (state.localStream) {
        const audioTracks = state.localStream.getAudioTracks();
        audioTracks.forEach((t) => (t.enabled = !t.enabled));
        return !audioTracks[0].enabled; // true if now muted
    }
    return false;
}

// ── Ringtone (Web Audio) ──
//
// Perf P10: the AudioContext is created once and kept alive for the whole
// circuit. Every incoming call previously constructed a new context (several
// ms of setup, an OS audio-device handoff and a context leak risk in some
// browsers). An idle suspended context costs nothing, so we never close it;
// stopRingtone MUTES the oscillator via the gain node — FIX: the P10 refactor
// only reset the frequency, so the kept-alive oscillator droned a steady
// 440 Hz at 0.15 gain forever after the very first ring. A second ring while
// one was pending also orphaned the old beep loop (its stop closure was
// overwritten and the old chain flipped the frequency behind the new one).
let osc = null;
let ringGain = null;

export function playRingtone() {
    try {
        const Ctor = window.AudioContext || window.webkitAudioContext;
        if (!Ctor) return;

        // One live beep loop at a time: silence + detach any previous first.
        stopRingtone();

        if (!state.audioCtx) {
            state.audioCtx = new Ctor();
            osc = state.audioCtx.createOscillator();
            ringGain = state.audioCtx.createGain();
            ringGain.gain.value = 0;
            osc.type = "sine";
            osc.connect(ringGain);
            ringGain.connect(state.audioCtx.destination);
            osc.start();
        }

        // Browsers park contexts until a user gesture; StartAsync's
        // getUserMedia prompt has already unlocked audio by call time.
        if (state.audioCtx.state === "suspended") {
            state.audioCtx.resume();
        }

        let playing = true;
        ringGain.gain.value = 0.15;
        // E27: buzz along with the tone on mobile (cancel on stop).
        try { if (navigator.vibrate) { navigator.vibrate([500, 200, 500, 200, 500]); } } catch (e) { /* no vibrator */ }
        state.ringtoneStop = () => {
            playing = false;
            state.ringtoneStop = null;
            if (ringGain) {
                ringGain.gain.value = 0; // truly silence the persistent osc
            }
            try { if (navigator.vibrate) { navigator.vibrate(0); } } catch (e) { /* ignore */ }
        };

        const beep = (freq, nextFreq) => {
            if (!playing) return;
            osc.frequency.value = freq;
            setTimeout(() => {
                if (!playing) return;
                beep(nextFreq, freq);
            }, 500);
        };
        beep(440, 550);
    } catch (e) { /* No audio context available */ }
}

export function stopRingtone() {
    if (state.ringtoneStop) {
        state.ringtoneStop();
    }
}

// ── Peer Connection ──

/** Create a new RTCPeerConnection for a partner */
// polite: T1 E2E perfect negotiation — the caller is impolite (its offer wins
// on collision), the answering side is polite (rolls back its own offer).
export async function createPeerConnection(partnerId, polite) {
    if (state.connections[partnerId]) {
        // The role may be (re)asserted by the session after an early signal
        // created the pc with a default — latest explicit role wins.
        state.polite = state.polite || {};
        if (state.polite[partnerId] !== !!polite) {
            console.log("WebRTC: role updated for " + partnerId + " polite=" + !!polite);
        }
        state.polite[partnerId] = !!polite;
        return;
    }

    const pc = new RTCPeerConnection(await peerConfig());
    state.connections[partnerId] = pc;
    state.polite = state.polite || {};
    state.polite[partnerId] = !!polite;

    // R1: flush candidates that arrived before this connection existed.
    const queued = state.pendingCandidates[partnerId];
    if (queued) {
        delete state.pendingCandidates[partnerId];
        queued.forEach((json) => {
            try {
                pc.addIceCandidate(new RTCIceCandidate(JSON.parse(json)))
                    .catch((err) => console.error("WebRTC: queued candidate failed", err));
            } catch (e) {
                console.error("WebRTC: bad queued candidate", e);
            }
        });
        console.log("WebRTC: flushed " + queued.length + " queued ICE candidate(s) for " + partnerId);
    }

    if (state.localStream) {
        state.localStream.getTracks().forEach((track) => {
            pc.addTrack(track, state.localStream);
        });

        // Perf P8: cap Opus bitrate — voice telephony quality is ~24-32 kbps,
        // default uncapped Opus can push far more across the P2P link.
        // NOTE (T1 E2E): getParameters() is SYNCHRONOUS in the WebRTC spec
        // (setParameters is the async one) — do not .then() it.
        const audioSender = pc.getSenders().find((s) => s.track && s.track.kind === "audio");
        if (audioSender && audioSender.getParameters) {
            try {
                const params = audioSender.getParameters();
                if (params.encodings && params.encodings[0]) {
                    params.encodings[0].maxAudioBitrate = 32000;
                    Promise.resolve(audioSender.setParameters(params)).catch((err) =>
                        console.warn("WebRTC: maxAudioBitrate not applied", err));
                }
            } catch (err) {
                console.warn("WebRTC: maxAudioBitrate not applied", err);
            }
        }
    }

    // Remote track → attach to audio element
    pc.ontrack = (evt) => {
        console.log("WebRTC: Remote track received");
        const stream = evt.streams[0];
        const kind = evt.track ? evt.track.kind : "audio";
        if (!stream) return;
        // M2 mesh: each partner has its own lane; N10 adds a video lane.
        // Try now; if Blazor has not rendered the lane yet, queue + observe.
        state.pendingTracks[partnerId] = { stream, kind };
        if (kind !== "video" && !remoteTaps[partnerId]) remoteTaps[partnerId] = makeTap(stream); // #11
        if (tryAttachPending(partnerId)) {
            console.log("WebRTC: Attached remote " + kind + " stream for " + partnerId);
        } else {
            watchForLanes();
            console.log("WebRTC: no lane for " + partnerId + " yet, deferring " + kind + " stream");
        }
    };

    // ICE candidates, negotiation-needed and connection state → .NET.
    makeRemarkable(pc, partnerId, !!polite);

    // C1: the impolite side creates the chat channel BEFORE the first offer so
    // both m-lines ride the initial negotiation; the polite side receives it.
    if (!polite) {
        bindChatChannel(partnerId, pc.createDataChannel("chat"));
    } else {
        pc.ondatachannel = (evt) => bindChatChannel(partnerId, evt.channel);
    }

    console.log("WebRTC: Created peer connection for " + partnerId);
}

/** Send a chat line to one partner over its DataChannel; false if not open. */
export async function sendChat(partnerId, text) {
    const ch = state.channels[partnerId];
    const st = cryptoStates[partnerId];
    if (ch && ch.readyState === "open") {
        if (st && st.key) {
            // R4 E2EE: AES-GCM with a fresh 12-byte IV per line
            try {
                const iv = crypto.getRandomValues(new Uint8Array(12));
                const ct = await crypto.subtle.encrypt(
                    { name: "AES-GCM", iv }, st.key, new TextEncoder().encode(text));
                const packed = new Uint8Array(iv.length + ct.byteLength);
                packed.set(iv, 0);
                packed.set(new Uint8Array(ct), iv.length);
                ch.send(CRYPT_PREFIX + "e" + toB64(packed));
            } catch (e) {
                ch.send(text); // fall back rather than drop the line
            }
        } else {
            ch.send(text);
        }
        return true;
    }
    if (ch && ch.readyState === "connecting") {
        // Queue: flushed by onopen. A7: bounded — if the channel never opens,
        // the oldest queued lines are dropped instead of growing forever.
        const queue = state.chatQueue[partnerId] || (state.chatQueue[partnerId] = []);
        if (queue.length >= 50) {
            console.warn("WebRTC: chat queue full for " + partnerId + ", dropping oldest");
            queue.shift();
        }
        queue.push(text);
        return true;
    }
    return false;
}

/** #12: fire-and-forget typing hint on the same channel — control frame
 *  prefixed with US (0x1E), which human chat can never start with (the
 *  session trims input). Not queued: staleness beats replay. */
export function sendTyping(partnerId) {
    const ch = state.channels[partnerId];
    if (ch && ch.readyState === "open") {
        try { ch.send("typing"); return true; } catch (e) { return false; }
    }
    return false;
}

/** N6/C15: compute per-leg call quality (RTT, packet loss %, receive kbps). */
async function computeStats(partnerId) {
    const pc = state.connections[partnerId];
    if (!pc) return null;

    const report = await pc.getStats();
    let rttSec = null;
    let jitter = 0, lost = 0, received = 0, bytes = 0;
    report.forEach((s) => {
        if (s.type === "candidate-pair" && s.state === "succeeded" &&
            typeof s.currentRoundTripTime === "number") {
            rttSec = s.currentRoundTripTime;
        }
        if (s.type === "inbound-rtp" && s.kind === "audio") {
            jitter = s.jitter || 0;
            lost = s.packetsLost || 0;
            received = s.packetsReceived || 0;
            bytes = s.bytesReceived || 0;
        }
    });

    const now = performance.now();
    const prev = state.lastStats[partnerId] || {};
    const dt = (now - (prev.t || now)) / 1000;
    const kbps = prev.b != null && dt > 0
        ? ((bytes - prev.b) * 8 / 1000) / dt
        : (prev.kbps || 0);

    // FIX: loss must be measured OVER THE INTERVAL (kbps already was) — the
    // cumulative counters made every long call show its lifetime average.
    const dLost = prev.l != null ? Math.max(0, lost - prev.l) : 0;
    const dRecv = prev.r != null ? Math.max(0, received - prev.r) : 0;
    state.lastStats[partnerId] = { t: now, b: bytes, kbps, l: lost, r: received };

    const lossPct = dRecv + dLost > 0 ? (100 * dLost) / (dRecv + dLost) : 0;
    return JSON.stringify({
        rttMs: rttSec == null ? null : Math.round(rttSec * 1000),
        lossPct: Math.round(lossPct * 10) / 10,
        kbps: Math.round(kbps),
        jitterMs: Math.round(jitter * 1000),
    });
}

/** C15: ONE interop hop per poll for the whole conference; #11 folds the
 *  audio-level meters in: { mic: 0..1, entries: [{partnerId, rttMs, …, level}] }. */
export async function peerStatsAll(partnerIdsJson) {
    const out = [];
    for (const id of JSON.parse(partnerIdsJson)) {
        const stats = await computeStats(id);
        if (stats) {
            out.push({ partnerId: id, ...JSON.parse(stats), level: levelOf(remoteTaps[id]) });
        }
    }
    return JSON.stringify({ mic: levelOf(micTap), entries: out });
}

// ── W1: Wowza WHIP ingest (RFC 9477 publish of the local mic stream) ──
//
// The stream is pushed sendonly to the ingest endpoint configured in
// window.appConfig.wowzaIngest (server-side appsettings "Wowza:IngestUrl");
// Wowza Streaming Engine (4.9+) re-serves it via WHEP/HLS/WebRTC to viewers.
let whip = null;

export async function whipPublish() {
    const url = window.appConfig && window.appConfig.wowzaIngest;
    if (!url) {
        throw new Error("Wowza ingest URL not configured (Wowza:IngestUrl)");
    }
    if (!state.localStream) {
        throw new Error("microphone stream not available — join the lobby first");
    }
    if (whip) {
        return true;
    }

    // FIX: the WHIP leg negotiates with the ingest server over the SAME ICE
    // config as everything else — an empty iceServers list made publishing work
    // only when Wowza was directly reachable (host/LAN), never across a NAT.
    const pc = new RTCPeerConnection(await peerConfig());
    state.localStream.getTracks().forEach((track) => {
        pc.addTransceiver(track, { direction: "sendonly" });
    });

    const offer = await pc.createOffer();
    await pc.setLocalDescription(offer);

    const res = await fetch(url, {
        method: "POST",
        headers: { "Content-Type": "application/sdp" },
        body: pc.localDescription.sdp,
    });
    if (!res.ok) {
        pc.close();
        throw new Error("WHIP POST failed: HTTP " + res.status);
    }

    const answerSdp = await res.text();
    await pc.setRemoteDescription({ type: "answer", sdp: answerSdp });
    whip = { pc };
    pc.onconnectionstatechange = () => {
        if (pc.connectionState === "failed" || pc.connectionState === "closed") {
            // FIX: a silently-dropped publish left the .NET UI claiming
            // "Publishing to Wowza" forever — report the death to .NET.
            const wasLive = !!whip;
            whipStop();
            if (wasLive && state.dotNetRef) {
                state.dotNetRef.invokeMethodAsync("OnWhipState", "stopped");
            }
        }
    };
    console.log("WebRTC: WHIP publish connected to " + url);
    return true;
}

export function whipStop() {
    if (whip) {
        whip.pc.close();
        whip = null;
        console.log("WebRTC: WHIP publish stopped");
    }
    return true;
}

/** Set remote SDP description */
export async function setRemoteDescription(partnerId, sdpJson) {
    const pc = requireConnection(partnerId);
    const desc = JSON.parse(sdpJson);

    if (desc.type === "offer") {
        if (pc.signalingState === "stable") {
            await pc.setRemoteDescription(new RTCSessionDescription(desc));
            // Perfect negotiation: the offer RECEIVER must answer immediately —
            // setRemoteDescription alone does NOT fire onnegotiationneeded.
            await setLocalAndRelay(pc, partnerId);
            return;
        }
        // Toggling offer (collision): only the polite peer rolls back.
        if (pc.signalingState === "have-local-offer" && state.polite[partnerId]) {
            await pc.setLocalDescription({ type: "rollback" });
            await pc.setRemoteDescription(new RTCSessionDescription(desc));
            await setLocalAndRelay(pc, partnerId);
            return;
        }
        if (pc.signalingState !== "have-remote-offer") {
            console.warn("WebRTC: ignoring duplicate offer for " + partnerId +
                " (state: " + pc.signalingState + ")");
            return;
        }
        // Already answering an offer; ignore the extra one (perfect negotiation).
        console.warn("WebRTC: ignoring offer while answering for " + partnerId);
        return;
    }

    // answer while stable: already answered (or a late duplicate) — ignore.
    if (desc.type === "answer" && pc.signalingState === "stable") {
        console.warn("WebRTC: ignoring answer while stable for " + partnerId);
        return;
    }

    await pc.setRemoteDescription(new RTCSessionDescription(desc));
    console.log("WebRTC: Remote description set (" + desc.type + ")");
}

/** Add a remote ICE candidate (null = end of candidates) */
export function addIceCandidate(partnerId, candidateJson) {
    const pc = state.connections[partnerId];
    if (!pc) {
        // R1: queue instead of dropping when the connection is not up yet.
        if (candidateJson) {
            const queue = state.pendingCandidates[partnerId] || (state.pendingCandidates[partnerId] = []);
            queue.push(candidateJson);
            console.log("WebRTC: queued ICE candidate for " + partnerId + " (connection not ready)");
        }
        return;
    }

    if (candidateJson) {
        const candidate = JSON.parse(candidateJson);
        pc.addIceCandidate(new RTCIceCandidate(candidate))
            .then(() => console.log("WebRTC: ICE candidate added"))
            .catch((err) => console.error("WebRTC: Failed to add ICE candidate", err));
    } else {
        console.log("WebRTC: End of ICE candidates");
    }
}

// ── N10: screen sharing (getDisplayMedia → video track added to every leg) ──

let shareStream = null;

async function renegotiateForShare(pc, partnerId) {
    // Argument-less setLocalDescription yields an offer (stable) or an answer
    // (have-remote-offer) — both are exactly what a share toggle needs.
    try {
        await pc.setLocalDescription();
        if (state.dotNetRef) {
            state.dotNetRef.invokeMethodAsync(
                "OnLocalDescription", partnerId, JSON.stringify(pc.localDescription));
        }
    } catch (e) {
        console.warn("WebRTC: share renegotiation failed for " + partnerId, e);
    }
}

export async function startShare() {
    if (shareStream) return true;
    try {
        shareStream = await navigator.mediaDevices.getDisplayMedia({ video: true, audio: false });
    } catch (e) {
        console.warn("WebRTC: getDisplayMedia denied", e);
        return false;
    }

    const track = shareStream.getVideoTracks()[0];
    // OS-level "stop sharing" ends the track → clean up both ends gracefully.
    track.addEventListener("ended", () => stopShare());

    for (const id of Object.keys(state.connections)) {
        state.connections[id].addTrack(track, shareStream);
        await renegotiateForShare(state.connections[id], id);
    }
    console.log("WebRTC: screen sharing started on " + Object.keys(state.connections).length + " leg(s)");
    return true;
}

export function stopShare() {
    if (!shareStream) return true;
    for (const id of Object.keys(state.connections)) {
        const sender = state.connections[id].getSenders().find(s => s.track && s.track.kind === "video");
        if (sender) {
            try { sender.replaceTrack(null); } catch (e) { /* leg closing */ }
        }
    }
    shareStream.getTracks().forEach((t) => { try { t.stop(); } catch (e) { /* already stopped */ } });
    shareStream = null;
    console.log("WebRTC: screen sharing stopped");
    return true;
}

/** Close a specific peer connection */
export function closeConnection(partnerId) {
    const pc = state.connections[partnerId];
    if (pc) {
        pc.close();
        delete state.connections[partnerId];
        console.log("WebRTC: Closed connection for " + partnerId);
    }
    delete state.pendingCandidates[partnerId];
    delete state.channels[partnerId];
    delete state.lastStats[partnerId];
    delete state.pendingTracks[partnerId];
    delete cryptoStates[partnerId]; // R4 E2EE
    delete remoteTaps[partnerId]; // #11
    if (Object.keys(state.pendingTracks).length === 0 && trackObserver) {
        trackObserver.disconnect();
        trackObserver = null;
    }

    const audio = document.querySelector('audio[data-partner="' + partnerId + '"]');
    if (audio) {
        audio.srcObject = null;
    }
    const video = document.querySelector('video[data-partner="' + partnerId + '"]');
    if (video) {
        video.srcObject = null;
        video.style.display = "none"; // N10
    }
}

/** Close all peer connections */
export function closeAllConnections() {
    Object.keys(state.connections).forEach((id) => closeConnection(id));
    stopShare(); // N10: hanging up must end any active share too
}

function requireConnection(partnerId) {
    const pc = state.connections[partnerId];
    if (!pc) throw new Error("No connection for " + partnerId);
    return pc;
}
