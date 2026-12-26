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
    // T1 E2E: offer-collision bookkeeping (who initiated the current SDP round).
    initiating: {},
};

// Peer connection config — TURN from server-rendered appConfig, STUN defaults.
// Resolved lazily: window.appConfig is set by App.razor before the circuit starts.
function peerConfig() {
    const servers = [
        { urls: "stun:stun.l.google.com:19302" },
    ];
    // S1: TURN is now config-driven; skip when the admin left it blank.
    const turn = window.appConfig && window.appConfig.turnServer;
    if (turn && turn.urls) {
        servers.push(window.appConfig.turnServer);
    }
    return { iceServers: servers };
}

    // Perf P12: with window.appConfig.nonTrickle = true, ICE candidates are NOT
    // relayed one-by-one over the hub; instead createOffer/createAnswer wait
    // (bounded) for gathering to finish, so the full candidate set rides inside
    // the SDP — one hub round-trip per side instead of one per candidate.
    // Trade-off: connection setup is delayed by the gathering time (usually
    // 100–800 ms on good networks; the wait is capped below).
    const NON_TRICKLE_GATHER_TIMEOUT_MS = 1500;
    const gatherWaiters = {};

    function isNonTrickle() {
    return !!(window.appConfig && window.appConfig.nonTrickle === true);
    }

function makeRemarkable(pc, partnerId, polite) {
    pc.onnegotiationneeded = async () => {
        try {
            state.initiating[partnerId] = polite;
            await pc.setLocalDescription();
            await waitForIceGathering(pc, partnerId); // P12 no-op in trickle mode
            if (state.dotNetRef) {
                state.dotNetRef.invokeMethodAsync(
                    "OnLocalDescription", partnerId, JSON.stringify(pc.localDescription));
            }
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

/** Set document title safely (value passed as a parameter, never eval'd) */
export function setTitle(title) {
    document.title = title;
}

// ── Media ──

/** Get user audio media */
export async function getUserMedia() {
    try {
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
        console.log("WebRTC: Got audio stream: " + label);
        return label;
    } catch (err) {
        console.error("WebRTC: getUserMedia error", err);
        throw new Error(err.message || JSON.stringify(err));
    }
}

/** Stop all local tracks */
export function stopLocalStream() {
    if (state.localStream) {
        state.localStream.getTracks().forEach((t) => t.stop());
        state.localStream = null;
    }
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

/** Check if currently muted */
export function isMuted() {
    if (state.localStream) {
        const audioTracks = state.localStream.getAudioTracks();
        return audioTracks.length > 0 && !audioTracks[0].enabled;
    }
    return false;
}

// ── Ringtone (Web Audio) ──
//
// Perf P10: the AudioContext is created once and kept alive for the whole
// circuit. Every incoming call previously constructed a new context (several
// ms of setup, an OS audio-device handoff and a context leak risk in some
// browsers). An idle suspended context costs nothing, so we never close it;
// stopRingtone only silences the oscillator.
let osc = null;

export function playRingtone() {
    try {
        const Ctor = window.AudioContext || window.webkitAudioContext;
        if (!Ctor) return;

        if (!state.audioCtx) {
            state.audioCtx = new Ctor();
            osc = state.audioCtx.createOscillator();
            const gain = state.audioCtx.createGain();
            gain.gain.value = 0.15;
            osc.type = "sine";
            osc.connect(gain);
            gain.connect(state.audioCtx.destination);
            osc.start();
        }

        // Browsers park contexts until a user gesture; StartAsync's
        // getUserMedia prompt has already unlocked audio by call time.
        if (state.audioCtx.state === "suspended") {
            state.audioCtx.resume();
        }

        let playing = true;
        state.ringtoneStop = () => {
            playing = false;
            osc.frequency.value = 440;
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
        state.ringtoneStop = null;
    }
}

// ── Peer Connection ──

/** Create a new RTCPeerConnection for a partner */
// polite: T1 E2E perfect negotiation — the caller is impolite (its offer wins
// on collision), the answering side is polite (rolls back its own offer).
export function createPeerConnection(partnerId, polite) {
    if (state.connections[partnerId]) {
        console.log("WebRTC: Connection already exists for " + partnerId);
        return;
    }

    const pc = new RTCPeerConnection(peerConfig());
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
        // M2 mesh: each partner has its own <audio data-partner="…"> lane.
        const audio = document.querySelector('audio[data-partner="' + partnerId + '"]');
        if (audio) {
            audio.srcObject = evt.streams[0];
            console.log("WebRTC: Attached remote stream to audio element");
        }
    };

    // ICE candidates, negotiation-needed and connection state → .NET.
    makeRemarkable(pc, partnerId, !!polite);

    console.log("WebRTC: Created peer connection for " + partnerId);
}

/** Create an SDP offer */
export async function createOffer(partnerId) {
    const pc = requireConnection(partnerId);
    const offer = await pc.createOffer();
    await pc.setLocalDescription(offer);
    await waitForIceGathering(pc, partnerId); // P12: bundle candidates in the SDP
    console.log("WebRTC: Offer created");
    return JSON.stringify(pc.localDescription);
}

/** Create an SDP answer */
export async function createAnswer(partnerId) {
    const pc = requireConnection(partnerId);
    const answer = await pc.createAnswer();
    await pc.setLocalDescription(answer);
    await waitForIceGathering(pc, partnerId); // P12: bundle candidates in the SDP
    console.log("WebRTC: Answer created");
    return JSON.stringify(pc.localDescription);
}

/** Set remote SDP description */
export async function setRemoteDescription(partnerId, sdpJson) {
    const pc = requireConnection(partnerId);
    const desc = JSON.parse(sdpJson);

    if (desc.type === "offer") {
        if (pc.signalingState === "stable") {
            await pc.setRemoteDescription(new RTCSessionDescription(desc));
            // An answer will be produced and relayed by onnegotiationneeded.
            return;
        }
        // Toggling offer (collision): only the polite peer rolls back.
        if (pc.signalingState === "have-local-offer" && state.polite[partnerId]) {
            await pc.setLocalDescription({ type: "rollback" });
            await pc.setRemoteDescription(new RTCSessionDescription(desc));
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

/** Close a specific peer connection */
export function closeConnection(partnerId) {
    const pc = state.connections[partnerId];
    if (pc) {
        pc.close();
        delete state.connections[partnerId];
        console.log("WebRTC: Closed connection for " + partnerId);
    }
    delete state.pendingCandidates[partnerId];

    const audio = document.querySelector('audio[data-partner="' + partnerId + '"]');
    if (audio) {
        audio.srcObject = null;
    }
}

/** Close all peer connections */
export function closeAllConnections() {
    Object.keys(state.connections).forEach((id) => closeConnection(id));
}

function requireConnection(partnerId) {
    const pc = state.connections[partnerId];
    if (!pc) throw new Error("No connection for " + partnerId);
    return pc;
}
