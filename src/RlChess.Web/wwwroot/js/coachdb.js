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
