// The Coach's storage: IndexedDB (localStorage is too small for hundreds of games and their analysis).
// Every value is a string; the C# side decides what's in it. Stores: games, analysis, meta, cards.
// One database per profile (chess.com username); "rlchess-coach" is the first one (and older visits' data).
let NAME = "rlchess-coach";
const STORES = ["games", "analysis", "meta", "cards"];
let dbPromise = null;

function open() {
  if (dbPromise) return dbPromise;
  dbPromise = new Promise((resolve, reject) => {
    const req = indexedDB.open(NAME, 1);
    req.onupgradeneeded = () => {
      const db = req.result;
      for (const s of STORES) if (!db.objectStoreNames.contains(s)) db.createObjectStore(s);
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => { dbPromise = null; reject(req.error); };
  });
  return dbPromise;
}

function run(store, mode, work) {
  return open().then(db => new Promise((resolve, reject) => {
    const tx = db.transaction(store, mode);
    const result = work(tx.objectStore(store));
    tx.oncomplete = () => resolve(result && "result" in result ? result.result : null);
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error);
  }));
}

export function put(store, key, value) { return run(store, "readwrite", s => { s.put(value, key); }); }

export function putMany(store, keys, values) {
  return run(store, "readwrite", s => { for (let i = 0; i < keys.length; i++) s.put(values[i], keys[i]); });
}

export async function get(store, key) { const v = await run(store, "readonly", s => s.get(key)); return v ?? null; }

export function remove(store, key) { return run(store, "readwrite", s => { s.delete(key); }); }

// Every key and value of a store, as one flat array [key0, value0, key1, value1, ...] (simple to pass to .NET).
export function all(store) {
  return open().then(db => new Promise((resolve, reject) => {
    const flat = [];
    const tx = db.transaction(store, "readonly");
    const req = tx.objectStore(store).openCursor();
    req.onsuccess = () => {
      const c = req.result;
      if (c) { flat.push(String(c.key), String(c.value)); c.continue(); }
    };
    tx.oncomplete = () => resolve(flat);
    tx.onerror = () => reject(tx.error);
  }));
}

export async function clearAll() {
  const db = await open();
  await new Promise((resolve, reject) => {
    const tx = db.transaction(STORES, "readwrite");
    for (const s of STORES) tx.objectStore(s).clear();
    tx.oncomplete = resolve;
    tx.onerror = () => reject(tx.error);
  });
}

// How many CPU cores the browser reports (for the number of Stockfish workers).
export function cores() { return navigator.hardwareConcurrency || 2; }

// Reads a file the user picked (PGN or a Coach backup) as text.
export function readFile(input) {
  const file = input.files && input.files[0];
  if (!file) return Promise.resolve(null);
  return file.text();
}

// Switches to another profile's database.
export function use(name) {
  if (name === NAME) return;
  if (dbPromise) dbPromise.then(db => db.close(), () => {});
  dbPromise = null;
  NAME = name;
}

// Deletes a profile's whole database.
export function drop(name) {
  if (name === NAME) { if (dbPromise) dbPromise.then(db => db.close(), () => {}); dbPromise = null; }
  return new Promise(resolve => {
    const req = indexedDB.deleteDatabase(name);
    req.onsuccess = req.onerror = req.onblocked = () => resolve();
  });
}

// The profile list (small, so localStorage).
export function loadProfiles() { return localStorage.getItem("rlchess-coach-profiles"); }
export function saveProfiles(json) { localStorage.setItem("rlchess-coach-profiles", json); }

// Every key and value of a store in another profile's database (for comparing two players), flat like all().
export function allFrom(name, store) {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(name, 1);
    req.onupgradeneeded = () => { for (const s of STORES) if (!req.result.objectStoreNames.contains(s)) req.result.createObjectStore(s); };
    req.onerror = () => reject(req.error);
    req.onsuccess = () => {
      const db = req.result;
      const flat = [];
      const tx = db.transaction(store, "readonly");
      const cur = tx.objectStore(store).openCursor();
      cur.onsuccess = () => { const c = cur.result; if (c) { flat.push(String(c.key), String(c.value)); c.continue(); } };
      tx.oncomplete = () => { db.close(); resolve(flat); };
      tx.onerror = () => { db.close(); reject(tx.error); };
    };
  });
}

// A summary picture to share (drawn here, nothing is uploaded). card: { user, games, gauges: [{label, text, value (0..1), tone}], leak, habit, site }.
export async function shareCard(json) {
  const card = JSON.parse(json);
  const W = 1200, H = 630, c = document.createElement("canvas");
  c.width = W; c.height = H;
  const g = c.getContext("2d");
  const font = (w, s) => `${w} ${s}px "Noto Sans", "Segoe UI", system-ui, sans-serif`;
  const bg = g.createLinearGradient(0, 0, W, H);
  bg.addColorStop(0, "#1f3550"); bg.addColorStop(0.6, "#262421"); bg.addColorStop(1, "#1b1a17");
  g.fillStyle = bg; g.fillRect(0, 0, W, H);
  g.fillStyle = "#e6e2dc"; g.font = font(700, 44); g.fillText(card.user, 60, 92);
  g.fillStyle = "#8a8783"; g.font = font(400, 24); g.fillText(`Chess coach report · ${card.games} games`, 60, 132);
  const tones = { good: "#7aa64a", fair: "#eda100", weak: "#e0654f" };
  card.gauges.forEach((gg, i) => {
    const cx = 60 + 135 + i * 270, cy = 300, r = 95;
    g.lineCap = "round"; g.lineWidth = 20;
    g.strokeStyle = "rgba(255,255,255,.10)"; g.beginPath(); g.arc(cx, cy, r, Math.PI, 2 * Math.PI); g.stroke();
    if (gg.value > 0.005) { g.strokeStyle = tones[gg.tone] || "#5aa0ea"; g.beginPath(); g.arc(cx, cy, r, Math.PI, Math.PI + Math.PI * Math.min(1, gg.value)); g.stroke(); }
    g.textAlign = "center";
    g.fillStyle = "#e6e2dc"; g.font = font(700, 42); g.fillText(gg.text, cx, cy - 8);
    g.fillStyle = "#bababa"; g.font = font(600, 22); g.fillText(gg.label, cx, cy + 40);
    g.textAlign = "left";
  });
  if (card.leak) {
    g.fillStyle = "rgba(255,255,255,.06)"; g.fillRect(60, 400, W - 120, 160);
    g.fillStyle = "#5aa0ea"; g.fillRect(60, 400, 6, 160);
    g.fillStyle = "#8a8783"; g.font = font(700, 18); g.fillText("#1 LEAK", 90, 435);
    g.fillStyle = "#e6e2dc"; g.font = font(700, 32); g.fillText(card.leak, 90, 477);
    g.fillStyle = "#bababa"; g.font = font(400, 22);
    const words = ("Habit: " + card.habit).split(" "); let line = "", y = 515;
    for (const w of words) { if (g.measureText(line + w).width > W - 200) { g.fillText(line, 90, y); line = ""; y += 30; if (y > 550) break; } line += w + " "; }
    if (y <= 550) g.fillText(line, 90, y);
  }
  g.fillStyle = "#8a8783"; g.font = font(400, 20); g.textAlign = "right"; g.fillText(card.site, W - 60, 92); g.textAlign = "left";
  const blob = await new Promise(r => c.toBlob(r, "image/png"));
  const file = new File([blob], `chess-report-${card.user}.png`, { type: "image/png" });
  if (navigator.canShare && navigator.canShare({ files: [file] })) {
    try { await navigator.share({ files: [file], title: `${card.user}'s chess report` }); return "shared"; } catch (e) { if (e.name === "AbortError") return "cancelled"; }
  }
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob); a.download = file.name; document.body.appendChild(a); a.click(); a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 2000);
  return "downloaded";
}
