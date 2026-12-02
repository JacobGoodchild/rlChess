// Play a friend online: a direct browser-to-browser connection (WebRTC) set up with PeerJS
// (MIT licence, loaded from unpkg only when this page is used). PeerJS's free public server only
// introduces the two browsers; the moves then go straight between them.
const PEERJS = "https://unpkg.com/peerjs@1.5.4/dist/peerjs.min.js";
let peer = null, conn = null, dotnet = null;

function loadPeerJs() {
    if (window.Peer) return Promise.resolve();
    return new Promise((resolve, reject) => {
        const s = document.createElement("script");
        s.src = PEERJS;
        s.onload = resolve;
        s.onerror = () => reject(new Error("Couldn't load the connection library (PeerJS)."));
        document.head.appendChild(s);
    });
}

function wire(c) {
    conn = c;
    c.on("open", () => dotnet?.invokeMethodAsync("OnOpen"));
    c.on("data", d => dotnet?.invokeMethodAsync("OnData", typeof d === "string" ? d : JSON.stringify(d)));
    c.on("close", () => dotnet?.invokeMethodAsync("OnClosed"));
    c.on("error", e => dotnet?.invokeMethodAsync("OnError", String(e?.message ?? e)));
}

function newPeer(id) {
    return new Promise((resolve, reject) => {
        const p = id ? new window.Peer(id) : new window.Peer();
        p.on("open", () => resolve(p));
        p.on("error", e => {
            if (!peer) reject(new Error(e?.type === "unavailable-id" ? "That game code is taken." : String(e?.message ?? e)));
            else dotnet?.invokeMethodAsync("OnError", e?.type === "peer-unavailable" ? "Your friend's game wasn't found (closed, or the link is wrong)." : String(e?.message ?? e));
        });
        p.on("disconnected", () => { try { p.reconnect(); } catch { } });
    });
}

/** Host a game: returns the code your friend joins with. */
export async function host(ref, code) {
    dotnet = ref;
    await loadPeerJs();
    peer = await newPeer(code);
    peer.on("connection", c => {
        if (conn && conn.open) { c.on("open", () => { c.send(JSON.stringify({ t: "busy" })); setTimeout(() => c.close(), 500); }); return; }
        wire(c);
    });
    return peer.id;
}

/** Join a friend's game by its code. */
export async function join(ref, code) {
    dotnet = ref;
    await loadPeerJs();
    peer = await newPeer();
    wire(peer.connect(code, { reliable: true }));
}

export function send(text) {
    if (conn && conn.open) { conn.send(text); return true; }
    return false;
}

export function close() {
    try { conn?.close(); } catch { }
    try { peer?.destroy(); } catch { }
    conn = null; peer = null; dotnet = null;
}
