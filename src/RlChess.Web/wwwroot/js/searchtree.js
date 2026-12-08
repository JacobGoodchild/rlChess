// "Inside the engine": acts out a recorded bot search as an animated tree.
// Data comes from SearchTrace.ToJson (C#). Scores are centipawns from White's point of view.
//
// Shape of the code:
//   parse()   → nodes with kids, ply, mate distance
//   story()   → which positions to draw (best line, runner-ups, a refuted capture, a few cut-offs);
//               everything else becomes a "+N more" bubble you can click open
//   layout()  → x by ply, y by row (left to right tree)
//   steps     → the tour: one step per event of a drawn position (tried / scored / cut off)
//   render(seq) draws the tree as it was at that moment of the search; CSS does the motion

const SVG = 'http://www.w3.org/2000/svg';
const COL = 232, ROW = 66, R = 24, RROOT = 30;
const MATE = 99_000;
const SPEEDS = [0.5, 1, 2, 4];

const el = (tag, attrs = {}, parent) => {
    const e = tag.startsWith('svg:') ? document.createElementNS(SVG, tag.slice(4)) : document.createElement(tag);
    for (const [k, v] of Object.entries(attrs)) {
        if (k === 'text') e.textContent = v;
        else if (k === 'class') e.setAttribute('class', v);
        else e.setAttribute(k, v);
    }
    if (parent) parent.appendChild(e);
    return e;
};
const ease = t => t < .5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2;
const lerp = (a, b, t) => a + (b - a) * t;
const reduceMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

// ------------------------------------------------------------------ scores and colours

function pawns(cp) { const p = Math.round(cp / 100); return p === 0 ? 0 : p; }

function scoreText(n) {
    if (n.score == null) return '';
    if (Math.abs(n.score) >= MATE) {
        if (n.end === 'mate') return '#';
        const m = n.mate == null ? '' : Math.max(1, Math.ceil(n.mate / 2));
        return (n.score > 0 ? 'M' : '−M') + m;
    }
    const p = pawns(n.score);
    return p > 0 ? '+' + p : p < 0 ? '−' + (-p) : '0';
}

const NEUTRAL = [178, 173, 165];
const GREEN = [[164, 209, 150], [26, 122, 58]];
const RED = [[236, 163, 150], [170, 34, 30]];

function strength(cp) {
    if (Math.abs(cp) >= MATE) return 1;
    return Math.pow(Math.min(1, Math.abs(cp) / 900), 0.6);
}

function fillFor(cp) {
    if (cp == null) return null;
    const t = strength(cp);
    if (Math.abs(cp) < 50) return { fill: rgb(NEUTRAL), ink: '#1d1b18' };
    const [pale, deep] = cp > 0 ? GREEN : RED;
    // Neutral → pale (first third), pale → deep.
    const c = t < .3 ? mix(NEUTRAL, pale, t / .3) : mix(pale, deep, (t - .3) / .7);
    const lum = (0.299 * c[0] + 0.587 * c[1] + 0.114 * c[2]) / 255;
    return { fill: rgb(c), ink: lum > .55 ? '#1d1b18' : '#fff' };
}
const mix = (a, b, t) => a.map((v, i) => Math.round(lerp(v, b[i], t)));
const rgb = c => `rgb(${c[0]},${c[1]},${c[2]})`;

function words(cp) {
    if (Math.abs(cp) >= MATE) return cp > 0 ? 'White gives checkmate' : 'Black gives checkmate';
    const p = pawns(cp);
    if (p === 0) return "it's level";
    const n = Math.abs(p);
    return `${p > 0 ? 'White' : 'Black'} is ${n} pawn${n === 1 ? '' : 's'} ahead`;
}

// ------------------------------------------------------------------ chess (just enough to show a line)

function parseFen(fen) {
    const [placement, side, , , , full] = fen.split(' ');
    const b = new Array(64).fill(null);
    placement.split('/').forEach((row, i) => {
        let f = 0;
        for (const ch of row) {
            if (/\d/.test(ch)) f += +ch;
            else { b[(7 - i) * 8 + f] = (ch === ch.toUpperCase() ? 'w' : 'b') + ch.toUpperCase(); f++; }
        }
    });
    return { board: b, white: side === 'w', fullmove: +full || 1 };
}

const sqIndex = s => (s.charCodeAt(1) - 49) * 8 + (s.charCodeAt(0) - 97);

function applyUci(b, uci) {
    const from = sqIndex(uci.slice(0, 2)), to = sqIndex(uci.slice(2, 4)), promo = uci[4];
    const p = b[from];
    if (!p) return;
    if (p[1] === 'K' && Math.abs((to % 8) - (from % 8)) === 2) {
        const rank = from - (from % 8);
        if (to % 8 === 6) { b[rank + 5] = b[rank + 7]; b[rank + 7] = null; }
        else { b[rank + 3] = b[rank]; b[rank] = null; }
    }
    if (p[1] === 'P' && (to % 8) !== (from % 8) && !b[to]) b[from - (from % 8) + (to % 8)] = null;
    b[to] = promo ? p[0] + promo.toUpperCase() : p;
    b[from] = null;
}

// ------------------------------------------------------------------ the viewer

export function mount(host, json) {
    const v = new Viewer(host);
    v.load(json);
    return v;
}

class Viewer {
    constructor(host) {
        this.host = host;
        host.innerHTML = '';
        host.classList.add('st');
        this.cam = { x: 0, y: 0, k: 1 };
        this.camAnim = null;
        this.manual = false;
        this.playing = false;
        this.speed = 1;
        this.timer = null;
        this.pos = new Map();      // element id → {x, y} as drawn
        this.items = new Map();    // element id → DOM bits
        this.expanded = new Set();
        this.boardPieces = [];
        this.pieceId = 0;
        this.build();
        this.onKey = e => this.key(e);
        window.addEventListener('keydown', this.onKey);
        this.resize = new ResizeObserver(() => { if (!this.manual) this.aim(false); });
        this.resize.observe(this.stage);
    }

    dispose() {
        clearTimeout(this.timer);
        cancelAnimationFrame(this.frame);
        window.removeEventListener('keydown', this.onKey);
        this.resize.disconnect();
        this.host.innerHTML = '';
    }

    // ---------------------------------------------------------------- DOM skeleton

    build() {
        const h = this.host;
        this.stage = el('div', { class: 'st-stage' }, h);
        this.svg = el('svg:svg', { class: 'st-svg' }, this.stage);
        this.camG = el('svg:g', {}, this.svg);
        this.linkG = el('svg:g', { class: 'st-links' }, this.camG);
        this.nodeG = el('svg:g', { class: 'st-nodes' }, this.camG);

        const top = el('div', { class: 'st-top' }, this.stage);
        this.counter = el('div', { class: 'st-counter' }, top);
        this.counterPos = el('b', { text: '0' }, this.counter);
        el('span', { text: ' positions looked at' }, this.counter);
        this.counterCut = el('b', { class: 'cut', text: '0' }, this.counter);
        el('span', { text: ' skipped' }, this.counter);
        this.resumeBtn = el('button', { class: 'st-resume', type: 'button', text: 'Back to the tour' }, top);
        this.resumeBtn.onclick = () => this.resume();

        this.caption = el('div', { class: 'st-caption' }, this.stage);
        this.captionText = el('div', { class: 'st-caption-text' }, this.caption);

        const legend = el('div', { class: 'st-legend', 'aria-hidden': 'true' }, this.stage);
        el('span', { text: 'Black better' }, legend);
        el('i', {}, legend);
        el('span', { text: 'White better' }, legend);

        // Controls
        const ctl = el('div', { class: 'st-controls' }, h);
        const btn = (label, title, fn, cls = '') => {
            const b = el('button', { class: 'st-btn ' + cls, type: 'button', title, 'aria-label': title }, ctl);
            b.innerHTML = label;
            b.onclick = fn;
            return b;
        };
        btn('<svg viewBox="0 0 24 24"><path class="stroke" d="M4 12a8 8 0 1 0 2.4-5.7M4 4v4h4"/></svg>', 'Start again', () => this.restart());
        btn('<svg viewBox="0 0 24 24"><path d="M6 5h2v14H6zM19 5v14l-10-7z"/></svg>', 'Step back (←)', () => this.step(-1));
        this.playBtn = btn('', 'Play / pause (space)', () => this.toggle(), 'play');
        btn('<svg viewBox="0 0 24 24"><path d="M16 5h2v14h-2zM5 5v14l10-7z"/></svg>', 'Step forward (→)', () => this.step(1));
        this.scrub = el('input', { class: 'st-scrub', type: 'range', min: '0', max: '0', value: '0', 'aria-label': 'Position in the tour' }, ctl);
        this.scrub.oninput = () => { this.pause(); this.go(+this.scrub.value); };
        const sp = el('div', { class: 'st-speeds', role: 'group', 'aria-label': 'Speed' }, ctl);
        this.speedBtns = SPEEDS.map(s => {
            const b = el('button', { class: 'chip small', type: 'button', text: s === .5 ? '½×' : s + '×' }, sp);
            b.onclick = () => { this.speed = s; this.syncButtons(); };
            return b;
        });

        // Side: board and the line it shows
        const side = el('div', { class: 'st-side' }, h);
        const wrap = el('div', { class: 'st-board-wrap' }, side);
        this.board = el('div', { class: 'board st-board' }, wrap);
        this.lineBox = el('div', { class: 'st-line' }, side);
        this.lineTitle = el('div', { class: 'st-line-title' }, this.lineBox);
        this.lineMoves = el('div', { class: 'st-line-moves' }, this.lineBox);
        this.info = el('div', { class: 'st-info' }, side);

        this.bindPointer();
    }

    // ---------------------------------------------------------------- data

    load(json) {
        const d = typeof json === 'string' ? JSON.parse(json) : json;
        this.data = d;
        this.pause();
        cancelAnimationFrame(this.frame);
        cancelAnimationFrame(this.layoutFrame);
        this.items.clear(); this.pos.clear();
        this.linkG.innerHTML = ''; this.nodeG.innerHTML = '';
        const nodes = d.nodes.map((a, i) => ({
            id: i, parent: a[0], san: a[1], uci: a[2], score: a[3], enter: a[4], leave: a[5], cut: a[6],
            size: a[7], end: a[8], skipped: a[9] ? a[9].split(' ') : [], hidden: a[10], alpha: a[11], beta: a[12],
            kids: [], ply: 0, mate: null,
        }));
        for (const n of nodes) if (n.parent >= 0) { nodes[n.parent].kids.push(n.id); n.ply = nodes[n.parent].ply + 1; }
        for (let i = nodes.length - 1; i >= 0; i--) {
            const n = nodes[i];
            if (n.score == null || Math.abs(n.score) < MATE) continue;
            if (n.end === 'mate') { n.mate = 0; continue; }
            for (const k of n.kids) {
                const c = nodes[k];
                if (c.score === n.score && c.mate != null && (n.mate == null || c.mate + 1 < n.mate)) n.mate = c.mate + 1;
            }
        }
        this.nodes = nodes;
        const root = this.root = nodes[0];
        const fen = parseFen(d.fen);
        this.rootBoard = fen.board;
        this.rootWhite = fen.white;
        this.fullmove = fen.fullmove;
        this.chosen = d.chosen >= 0 ? root.kids[d.chosen] : null;
        this.botName = d.bot;

        // Counters: positions seen and moves skipped, as the search goes on.
        this.enterSeqs = nodes.slice(1).map(n => n.enter).sort((a, b) => a - b);
        const extra = [];
        for (const n of nodes) if (n.hidden > 0) {
            const shown = n.kids.reduce((s, k) => s + nodes[k].size, 0);
            extra.push([n.leave, n.size - 1 - shown]);
        }
        this.extra = extra.sort((a, b) => a[0] - b[0]);
        this.cuts = nodes.filter(n => n.cut >= 0).map(n => [n.cut, n.skipped.length]).sort((a, b) => a[0] - b[0]);

        this.storySet = this.story();
        this.expanded = new Set();
        this.selected = null;
        this.manual = false;
        this.buildSteps();
        this.relayout(false);
        this.scrub.max = String(this.steps.length - 1);
        this.stepIndex = 0;
        this.go(0, true);
        this.play();
    }

    whiteToMove(n) { return (n.ply % 2 === 0) === this.rootWhite; }
    sideName(white) { return white ? 'White' : 'Black'; }
    /** The move that gave this node its score: for the root the move played, else the first child with the same score. */
    bestKid(n) {
        if (n.id === 0) return this.chosen;
        const k = n.kids.find(k => this.nodes[k].score === n.score);
        return k ?? null;
    }

    story() {
        const nodes = this.nodes, root = this.root, vis = new Set([0]);
        const add = id => { while (id != null && id >= 0 && !vis.has(id)) { vis.add(id); id = nodes[id].parent; } };
        const line = id => {
            add(id);
            let n = nodes[id];
            for (let b = this.bestKid(n); b != null; b = this.bestKid(n)) { add(b); n = nodes[b]; }
        };
        this.pv = [];
        if (this.chosen != null) {
            line(this.chosen);
            for (let id = this.chosen; id != null; id = this.bestKid(nodes[id])) this.pv.push(id);
        }
        const pov = this.rootWhite ? 1 : -1;
        const byScore = [...root.kids].sort((a, b) => (nodes[b].score - nodes[a].score) * pov);
        const best = nodes[byScore[0]]?.score ?? 0;
        if (root.kids.length <= 6) root.kids.forEach(line);
        else {
            byScore.filter(k => k !== this.chosen).slice(0, 2).forEach(line);
            // A capture that looked tempting but got refuted.
            const trap = root.kids.filter(k => !vis.has(k) && nodes[k].san.includes('x') && (best - nodes[k].score) * pov >= 200)
                .sort((a, b) => (nodes[a].score - nodes[b].score) * pov)[0];
            if (trap != null) line(trap);
        }
        // A few cut-offs: in drawn positions, show a reply the search dropped early, and the answer that refuted it.
        let cuts = 0;
        const order = [...vis].sort((a, b) => (this.pv.includes(b) - this.pv.includes(a)) || nodes[a].ply - nodes[b].ply);
        for (const id of order) {
            if (cuts >= 4 || vis.size > 44) break;
            const n = nodes[id];
            const c = n.kids.filter(k => !vis.has(k) && nodes[k].cut >= 0)
                .sort((a, b) => nodes[b].skipped.length - nodes[a].skipped.length)[0];
            if (c == null) continue;
            const kid = nodes[c];
            add(kid.kids[kid.kids.length - 1]);
            cuts++;
        }
        return vis;
    }

    visible() {
        const vis = new Set(this.storySet);
        for (const id of this.expanded) for (const k of this.nodes[id].kids) vis.add(k);
        return vis;
    }

    // ---------------------------------------------------------------- the tour

    buildSteps() {
        const nodes = this.nodes, root = this.root, ev = [];
        for (const id of this.storySet) {
            if (id === 0) continue;
            const n = nodes[id];
            ev.push({ seq: n.enter, kind: 'enter', id });
            ev.push({ seq: n.leave, kind: 'leave', id });
            if (n.cut >= 0) ev.push({ seq: n.cut, kind: 'cut', id });
        }
        ev.sort((a, b) => a.seq - b.seq);
        const steps = [{ seq: 0, kind: 'start', id: 0 }, ...ev, { seq: root.leave, kind: 'final', id: 0 }];
        let bestSoFar = null, firstRoot = true;
        const pov = this.rootWhite ? 1 : -1;
        for (const s of steps) {
            const n = nodes[s.id];
            s.caption = null;
            if (s.kind === 'start') {
                const side = this.sideName(this.rootWhite);
                s.caption = `${this.botName} looks ${this.data.depth} move${this.data.depth === 1 ? '' : 's'} deep (both sides' moves count). ${side} to move, with ${root.kids.length} choices.`;
                if (this.data.depth < 3) s.caption += ' Shortcuts only start at 3 moves deep.';
            } else if (s.kind === 'enter' && n.ply === 1) {
                s.caption = firstRoot ? `First idea: ${n.san}.` : `Next, ${this.sideName(this.rootWhite)} tries ${n.san}.`;
                firstRoot = false;
            } else if (s.kind === 'leave' && n.ply === 1) {
                const reply = this.bestKid(n);
                const rs = reply != null ? nodes[reply].san : null;
                const better = bestSoFar == null || (n.score - bestSoFar) * pov > 0;
                if (n.end === 'mate') s.caption = `${n.san} is checkmate!`;
                else if (better) s.caption = `${n.san} is the best so far: ${rs ? `after ${rs}, ` : ''}${words(n.score)}.`;
                else if (n.san.includes('x') && bestSoFar != null && (bestSoFar - n.score) * pov >= 200 && rs)
                    s.caption = `${n.san} grabs material, but ${rs} hits back: ${words(n.score)}.`;
                else s.caption = `${n.san} is no better${rs ? `: after ${rs}, ${words(n.score)}` : ''}.`;
                if (bestSoFar == null || (n.score - bestSoFar) * pov > 0) bestSoFar = n.score;
            } else if (s.kind === 'cut') {
                s.caption = this.cutCaption(n);
            } else if (s.kind === 'final') {
                const c = this.chosen != null ? nodes[this.chosen] : null;
                if (c) {
                    const line = this.pv.map(id => nodes[id].san);
                    s.caption = `${this.botName} plays ${c.san}. It expects ${this.numbered(line, 0)}: ${words(root.score)}.`;
                }
            }
            s.dur = { start: 3200, enter: n.ply === 1 ? 1700 : 900, leave: n.ply === 1 ? 2300 : 650, cut: 3600, final: 6000 }[s.kind];
        }
        this.steps = steps;
    }

    cutCaption(n) {
        const nodes = this.nodes;
        const me = this.whiteToMove(n);           // the side that found the strong answer
        const them = this.sideName(!me);           // the side that played n.san and won't now
        const refute = nodes[n.kids[n.kids.length - 1]];
        const bound = me ? n.beta : n.alpha;
        // Who set the bound: an earlier move of `them` higher up the tree with that score.
        let alt = null;
        for (let a = nodes[n.parent], below = n; a && !alt; below = a, a = nodes[a.parent]) {
            if (this.whiteToMove(a) === me) continue;
            alt = a.kids.map(k => nodes[k]).find(k => k.score === bound && k.leave < below.enter && k.id !== below.id) ?? null;
            if (a.id === 0) break;
        }
        const skipped = n.skipped.length;
        const other = `the other ${skipped} repl${skipped === 1 ? 'y' : 'ies'}`;
        const already = alt ? `${them} already has ${alt.san}, which is at least as good` : `${them} already has something at least as good`;
        return `After ${n.san}, ${this.sideName(me)} answers ${refute.san} (${scoreText(refute)}). ${already}, so there's no need to look at ${other}.`;
    }

    numbered(sans, startPly) {
        // Move numbers for a line starting startPly half-moves after the root.
        let out = [], white = (startPly % 2 === 0) === this.rootWhite;
        let num = this.fullmove + Math.floor((startPly + (this.rootWhite ? 0 : 1)) / 2);
        sans.forEach((s, i) => {
            if (white) out.push(`${num}.${s}`);
            else out.push(i === 0 ? `${num}…${s}` : s);
            if (!white) num++;
            white = !white;
        });
        return out.join(' ');
    }

    play() { if (this.stepIndex >= this.steps.length - 1) this.go(0); this.playing = true; this.syncButtons(); this.schedule(); }
    pause() { this.playing = false; clearTimeout(this.timer); this.syncButtons(); }
    toggle() { this.playing ? this.pause() : this.play(); }
    restart() { this.pause(); this.manual = false; this.selected = null; this.go(0); this.play(); }
    step(d) { this.pause(); this.go(Math.max(0, Math.min(this.steps.length - 1, this.stepIndex + d))); }
    resume() { this.manual = false; this.selected = null; this.go(this.stepIndex); this.play(); }

    schedule() {
        clearTimeout(this.timer);
        if (!this.playing) return;
        if (this.stepIndex >= this.steps.length - 1) { this.pause(); return; }
        const s = this.steps[this.stepIndex];
        this.timer = setTimeout(() => { this.go(this.stepIndex + 1); this.schedule(); }, s.dur / this.speed);
    }

    syncButtons() {
        this.playBtn.innerHTML = this.playing
            ? '<svg viewBox="0 0 24 24"><path d="M7 5h3.5v14H7zM13.5 5H17v14h-3.5z"/></svg>'
            : '<svg viewBox="0 0 24 24"><path d="M7 4.5v15l12-7.5z"/></svg>';
        this.speedBtns.forEach((b, i) => b.classList.toggle('chosen', SPEEDS[i] === this.speed));
        this.resumeBtn.classList.toggle('show', this.manual);
    }

    key(e) {
        if (e.target.closest('input, select, textarea') && e.target !== this.scrub) return;
        if (e.key === ' ') { e.preventDefault(); this.toggle(); }
        else if (e.key === 'ArrowRight') { e.preventDefault(); this.step(1); }
        else if (e.key === 'ArrowLeft') { e.preventDefault(); this.step(-1); }
    }

    /** Shows the tour at step i. */
    go(i, instant = false) {
        this.stepIndex = i;
        const s = this.steps[i];
        this.seq = s.seq;
        this.scrub.value = String(i);
        this.render();
        // Caption: the latest one at or before this step.
        let c = null;
        for (let j = i; j >= 0 && c == null; j--) c = this.steps[j].caption;
        this.setCaption(c);
        this.syncButtons();
        if (!this.manual) {
            this.showLine(this.focusOf(s));
            this.aim(!instant);
        }
    }

    focusOf(s) {
        if (s.kind === 'cut') { const n = this.nodes[s.id]; return n.kids[n.kids.length - 1]; }
        if (s.kind === 'final') return this.pv[this.pv.length - 1] ?? 0;
        return s.id;
    }

    setCaption(text) {
        if (this.captionText.textContent === (text ?? '')) return;
        this.caption.classList.remove('in');
        void this.caption.offsetWidth;
        this.captionText.textContent = text ?? '';
        if (text) this.caption.classList.add('in');
    }

    // ---------------------------------------------------------------- layout

    relayout(animate = true) {
        const nodes = this.nodes, vis = this.visible();
        const target = new Map(), rows = new Map(), links = [];
        let row = 0;
        const place = (id, depth) => {
            const n = nodes[id];
            const kids = n.kids.filter(k => vis.has(k));
            const rest = n.kids.filter(k => !vis.has(k));
            const children = [];
            for (const k of kids) { place(k, depth + 1); children.push('n' + k); links.push(['n' + id, 'n' + k]); }
            if (n.cut >= 0) {
                const c = 'c' + id;
                target.set(c, { x: (depth + 1) * COL - 40, y: row * ROW }); row++;
                children.push(c); links.push(['n' + id, c]);
            }
            if (rest.length || n.hidden > 0) {
                const b = 'b' + id;
                target.set(b, { x: (depth + 1) * COL + 30, y: row * ROW }); row++;
                children.push(b); links.push(['n' + id, b]);
                rows.set(b, rest);
            }
            let y;
            if (children.length === 0) y = row++ * ROW;
            else {
                const ys = children.map(c => target.get(c).y);
                y = (Math.min(...ys) + Math.max(...ys)) / 2;
            }
            target.set('n' + id, { x: depth * COL, y });
        };
        place(0, 0);
        this.target = target;
        this.bubbleMembers = rows;
        this.links = links;

        // Create missing elements, drop gone ones.
        for (const [id, item] of this.items) if (!target.has(id)) { item.g.remove(); item.link?.remove(); item.label?.remove(); this.items.delete(id); this.pos.delete(id); }
        for (const [parent, child] of links) if (!this.items.has(child)) this.create(child, parent);
        if (!this.items.has('n0')) this.create('n0', null);

        const from = new Map();
        for (const id of target.keys()) {
            const parentId = this.items.get(id).parent;
            from.set(id, this.pos.get(id) ?? this.pos.get(parentId) ?? target.get(id));
        }
        if (!animate || reduceMotion()) { for (const [id, p] of target) this.pos.set(id, { ...p }); this.place(); return; }
        const t0 = performance.now();
        const tick = now => {
            const t = Math.min(1, (now - t0) / 500), e = ease(t);
            for (const [id, p] of target) { const f = from.get(id); this.pos.set(id, { x: lerp(f.x, p.x, e), y: lerp(f.y, p.y, e) }); }
            this.place();
            if (t < 1) this.layoutFrame = requestAnimationFrame(tick);
        };
        cancelAnimationFrame(this.layoutFrame);
        this.layoutFrame = requestAnimationFrame(tick);
    }

    create(id, parent) {
        const kind = id[0], nid = +id.slice(1);
        const item = { id, kind, nid, parent };
        if (parent) {
            item.link = el('svg:path', { class: 'st-link', pathLength: '1' }, this.linkG);
            if (kind === 'n') {
                item.label = el('svg:text', { class: 'st-move', 'text-anchor': 'middle', text: this.nodes[nid].san }, this.linkG);
            }
        }
        const g = item.g = el('svg:g', { class: 'st-item st-' + kind, 'data-id': id }, this.nodeG);
        const pop = item.pop = el('svg:g', { class: 'st-pop' }, g);
        if (kind === 'n') {
            const r = nid === 0 ? RROOT : R;
            item.circle = el('svg:circle', { r, class: 'st-dot' }, pop);
            item.text = el('svg:text', { class: 'st-score', 'text-anchor': 'middle', dy: '.35em' }, pop);
            if (nid === 0) {
                el('svg:text', { class: 'st-root-label', 'text-anchor': 'middle', y: -RROOT - 12, text: 'Now' }, pop);
                item.text.classList.add('root');
            }
            if (this.nodes[nid].end) {
                el('svg:text', { class: 'st-end', 'text-anchor': 'middle', y: R + 18, text: this.nodes[nid].end === 'mate' ? 'checkmate' : 'stalemate' }, pop);
            }
            el('svg:title', { text: this.tooltip(nid) }, g);
        } else if (kind === 'b') {
            item.rect = el('svg:rect', { class: 'st-bubble', x: 0, y: -22, rx: 22, height: 44, width: 170 }, pop);
            item.dot = el('svg:circle', { class: 'st-bubble-dot', cx: 22, cy: 0, r: 9 }, pop);
            item.t1 = el('svg:text', { class: 'st-bubble-t1', x: 40, y: -3 }, pop);
            item.t2 = el('svg:text', { class: 'st-bubble-t2', x: 40, y: 14 }, pop);
        } else if (kind === 'c') {
            const n = this.nodes[nid];
            item.piece = el('svg:path', { class: 'st-cut-piece', d: 'M 0 0 L 70 0' }, pop);
            el('svg:text', { class: 'st-scissors', x: -8, y: 6, 'text-anchor': 'middle', text: '✂' }, pop);
            el('svg:text', { class: 'st-cut-label', x: 10, y: 6, text: `${n.skipped.length} skipped` }, pop);
            el('svg:title', { text: 'Never looked at: ' + n.skipped.join(', ') }, g);
        }
        this.items.set(id, item);
    }

    tooltip(id) {
        const n = this.nodes[id];
        if (id === 0) return 'The position now';
        return `${this.numbered(this.lineOf(id).map(i => this.nodes[i].san), 0)}\n${n.size.toLocaleString()} position${n.size === 1 ? '' : 's'} looked at from here`;
    }

    place() {
        for (const [id, item] of this.items) {
            const p = this.pos.get(id);
            if (!p) continue;
            item.g.setAttribute('transform', `translate(${p.x},${p.y})`);
            if (item.link) {
                const q = this.pos.get(item.parent);
                const r0 = item.parent === 'n0' ? RROOT : R;
                const x0 = q.x + r0, y0 = q.y;
                const x1 = item.kind === 'n' ? p.x - R : item.kind === 'c' ? p.x - 22 : p.x;
                const mx = (x0 + x1) / 2;
                item.link.setAttribute('d', `M${x0},${y0} C${mx},${y0} ${mx},${p.y} ${x1},${p.y}`);
                if (item.label) { item.label.setAttribute('x', p.x - R - 62); item.label.setAttribute('y', p.y - 10); }
            }
        }
    }

    // ---------------------------------------------------------------- drawing the search at one moment

    render() {
        const seq = this.seq, nodes = this.nodes;
        const final = this.stepIndex === this.steps.length - 1;
        const pvSet = new Set(final ? this.pv : []);
        const focus = this.manual ? this.selected : this.focusOf(this.steps[this.stepIndex]);
        const focusLine = new Set(focus != null ? this.lineOf(focus) : []);
        for (const [id, item] of this.items) {
            const n = nodes[item.nid];
            const g = item.g;
            if (item.kind === 'n') {
                const shown = n.enter <= seq;
                const scored = n.id === 0 ? final : n.leave <= seq;
                g.classList.toggle('shown', shown);
                item.link?.classList.toggle('shown', shown);
                item.label?.classList.toggle('shown', shown);
                g.classList.toggle('scored', scored);
                const f = scored ? fillFor(n.score) : null;
                item.circle.style.fill = f ? f.fill : '';
                item.text.style.fill = f ? f.ink : '';
                item.text.textContent = scored ? scoreText(n) : n.id === 0 ? '' : '…';
                item.circle.classList.toggle('mate', scored && Math.abs(n.score) >= MATE);
                // Passed over: its parent has decided and this wasn't the choice.
                const p = n.parent >= 0 ? nodes[n.parent] : null;
                const lost = p && (p.id === 0 ? final : p.leave <= seq) && this.bestKid(p) !== n.id;
                for (const e of [g, item.link, item.label]) e?.classList.toggle('lost', !!lost);
                const onPv = pvSet.has(n.id) || (final && n.id === 0);
                for (const e of [g, item.link, item.label]) e?.classList.toggle('pv', onPv);
                g.classList.toggle('focus', focusLine.has(n.id) && !final);
                item.link?.classList.toggle('focus', focusLine.has(n.id) && !final);
                g.classList.toggle('selected', this.selected === n.id);
            } else if (item.kind === 'c') {
                const shown = n.cut <= seq;
                g.classList.toggle('shown', shown);
                item.link.classList.toggle('shown', shown);
                item.link.classList.add('cutlink');
            } else if (item.kind === 'b') {
                const members = this.bubbleMembers.get(item.id) ?? [];
                const seen = members.filter(m => nodes[m].enter <= seq).length + (n.hidden > 0 && n.leave <= seq ? n.hidden : 0);
                const done = members.every(m => nodes[m].leave <= seq) && n.leave <= seq;
                const shown = seen > 0;
                g.classList.toggle('shown', shown);
                item.link.classList.toggle('shown', shown);
                item.link.classList.add('bubblelink');
                const moverWhite = this.whiteToMove(n);
                item.t1.textContent = `+${seen} more`;
                const pos = members.reduce((s, m) => s + nodes[m].size, 0);
                item.t2.textContent = !done ? 'looking…' : members.length ? `none better for ${this.sideName(moverWhite)}` : 'not drawn';
                g.querySelector('title')?.remove();
                el('svg:title', { text: `${seen} more moves, ${pos.toLocaleString()} positions in all. Click to show them.` }, g);
                const scores = members.filter(m => nodes[m].leave <= seq).map(m => nodes[m].score);
                const bestM = scores.length ? (moverWhite ? Math.max(...scores) : Math.min(...scores)) : null;
                const f = fillFor(bestM);
                item.dot.style.fill = f ? f.fill : '';
                const w = 58 + Math.max(item.t1.getComputedTextLength?.() || 90, item.t2.getComputedTextLength?.() || 90);
                item.rect.setAttribute('width', Math.max(120, w));
            }
        }
        // Counters
        const nPos = this.countUpTo(this.enterSeqs, seq) + this.sumUpTo(this.extra, seq);
        const nCut = this.sumUpTo(this.cuts, seq);
        this.counterPos.textContent = (final ? this.data.total : nPos).toLocaleString();
        this.counterCut.textContent = (final ? this.data.pruned : nCut).toLocaleString();
        this.host.classList.toggle('final', final);
    }

    countUpTo(sorted, seq) { let lo = 0, hi = sorted.length; while (lo < hi) { const m = (lo + hi) >> 1; if (sorted[m] <= seq) lo = m + 1; else hi = m; } return lo; }
    sumUpTo(pairs, seq) { let s = 0; for (const [q, v] of pairs) { if (q > seq) break; s += v; } return s; }

    lineOf(id) { const out = []; for (let n = this.nodes[id]; n && n.id !== 0; n = this.nodes[n.parent]) out.unshift(n.id); return out; }

    // ---------------------------------------------------------------- the camera

    viewSize() { return { w: this.svg.clientWidth || 800, h: this.svg.clientHeight || 500 }; }

    /** Where the camera should look for the current step. */
    aimBox() {
        const s = this.steps[this.stepIndex], nodes = this.nodes;
        const ids = new Set();
        const addSub = id => {
            ids.add('n' + id);
            for (const k of nodes[id].kids) if (this.items.has('n' + k)) addSub(k);
            if (this.items.has('b' + id)) ids.add('b' + id);
            if (this.items.has('c' + id)) ids.add('c' + id);
        };
        let focus = null;
        if (s.kind === 'start' || s.kind === 'final' || (s.kind === 'leave' && nodes[s.id].ply === 1)) {
            for (const id of this.items.keys()) if (this.isShown(id)) ids.add(id);
            if (s.kind === 'start') { ids.add('n0'); for (const k of this.root.kids) if (this.items.has('n' + k)) ids.add('n' + k); }
        } else if (s.kind === 'cut') {
            const n = nodes[s.id];
            ids.add('n' + n.parent); addSub(s.id); focus = 'n' + n.kids[n.kids.length - 1];
        } else {
            const line = this.lineOf(s.id);
            ids.add('n0'); addSub(line[0]); focus = 'n' + s.id;
        }
        return { box: this.bbox(ids), focus };
    }

    isShown(id) { return this.items.get(id)?.g.classList.contains('shown'); }

    bbox(ids) {
        let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
        for (const id of ids) {
            const p = this.target.get(id);
            if (!p) continue;
            const wide = id[0] === 'b' ? 200 : id[0] === 'c' ? 120 : 0;
            x0 = Math.min(x0, p.x - 40 - (id[0] === 'n' ? 150 : 0)); x1 = Math.max(x1, p.x + 40 + wide);
            y0 = Math.min(y0, p.y - 40); y1 = Math.max(y1, p.y + 40);
        }
        if (!isFinite(x0)) return { x0: -100, y0: -100, x1: 100, y1: 100 };
        x0 = Math.max(x0, -RROOT - 70);
        return { x0, y0, x1, y1 };
    }

    aim(animate = true) {
        const { box, focus } = this.aimBox();
        const { w, h } = this.viewSize();
        const top = 54, bottom = 96, side = 24;
        const aw = w - 2 * side, ah = h - top - bottom;
        // "Big picture" moments may zoom out further so the whole tree fits.
        const minK = !focus ? 0.3 : w < 600 ? 0.5 : 0.62, maxK = w < 600 ? 1.0 : 1.25;
        let k = Math.min(aw / (box.x1 - box.x0), ah / (box.y1 - box.y0));
        const fits = k >= minK;
        k = Math.max(minK, Math.min(maxK, k));
        let cx = (box.x0 + box.x1) / 2, cy = (box.y0 + box.y1) / 2;
        if (!fits && focus && this.target.get(focus)) {
            const f = this.target.get(focus);
            // Keep the focus in view: clamp the centre so the focus sits inside the visible area.
            const halfW = aw / 2 / k - 120, halfH = ah / 2 / k - 60;
            cx = Math.min(Math.max(cx, f.x - halfW), f.x + halfW);
            cy = Math.min(Math.max(cy, f.y - halfH), f.y + halfH);
        }
        const target = { k, x: side + aw / 2 - cx * k, y: top + ah / 2 - cy * k };
        this.moveCamera(target, animate ? 1000 / Math.sqrt(this.speed) : 0);
    }

    /** Camera so a box fits (for user actions, not the tour). */
    frameBox(box, ms, anchor) {
        const { w, h } = this.viewSize();
        const aw = w - 48, ah = h - 54 - 96;
        const fit = Math.min(aw / (box.x1 - box.x0), ah / (box.y1 - box.y0));
        const k = Math.max(0.6, Math.min(1.1, fit));
        const cx = (box.x0 + box.x1) / 2;
        // Too tall to fit at a readable size: keep the opened position in the middle, scroll for the rest.
        const cy = fit < 0.6 && anchor ? anchor.y : (box.y0 + box.y1) / 2;
        this.moveCamera({ k, x: 24 + aw / 2 - cx * k, y: 54 + ah / 2 - cy * k }, ms);
    }

    moveCamera(target, ms) {
        cancelAnimationFrame(this.frame);
        if (!ms || reduceMotion()) { this.cam = target; this.applyCam(); return; }
        const from = { ...this.cam }, t0 = performance.now();
        const tick = now => {
            const t = Math.min(1, (now - t0) / ms), e = ease(t);
            // Zoom in log space so it feels even.
            this.cam = { k: Math.exp(lerp(Math.log(from.k), Math.log(target.k), e)), x: lerp(from.x, target.x, e), y: lerp(from.y, target.y, e) };
            this.applyCam();
            if (t < 1) this.frame = requestAnimationFrame(tick);
        };
        this.frame = requestAnimationFrame(tick);
    }

    applyCam() { this.camG.setAttribute('transform', `translate(${this.cam.x},${this.cam.y}) scale(${this.cam.k})`); }

    takeOver() {
        if (!this.manual) { this.manual = true; this.syncButtons(); }
        cancelAnimationFrame(this.frame);
    }

    bindPointer() {
        const svg = this.svg, pts = new Map();
        let start = null, moved = false, pinch = null;
        svg.addEventListener('pointerdown', e => {
            svg.setPointerCapture(e.pointerId);
            pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
            if (pts.size === 1) { start = { x: e.clientX, y: e.clientY, cam: { ...this.cam }, target: e.target }; moved = false; }
            if (pts.size === 2) {
                const [a, b] = [...pts.values()];
                pinch = { d: Math.hypot(a.x - b.x, a.y - b.y), cam: { ...this.cam }, mid: this.local((a.x + b.x) / 2, (a.y + b.y) / 2) };
                moved = true;
            }
        });
        svg.addEventListener('pointermove', e => {
            if (!pts.has(e.pointerId)) {
                // Hover preview on the board.
                const id = e.target.closest?.('[data-id]')?.dataset.id;
                if (id !== this.hoverId) { this.hoverId = id; this.hover(id); }
                return;
            }
            pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
            if (pinch && pts.size === 2) {
                const [a, b] = [...pts.values()];
                const k = Math.max(.25, Math.min(3, pinch.cam.k * Math.hypot(a.x - b.x, a.y - b.y) / pinch.d));
                const m = pinch.mid, wx = (m.x - pinch.cam.x) / pinch.cam.k, wy = (m.y - pinch.cam.y) / pinch.cam.k;
                this.takeOver();
                this.cam = { k, x: m.x - wx * k, y: m.y - wy * k };
                this.applyCam();
                return;
            }
            if (!start) return;
            const dx = e.clientX - start.x, dy = e.clientY - start.y;
            if (!moved && Math.hypot(dx, dy) < 6) return;
            moved = true;
            this.takeOver();
            svg.classList.add('dragging');
            this.cam = { ...start.cam, x: start.cam.x + dx, y: start.cam.y + dy };
            this.applyCam();
        });
        const up = e => {
            pts.delete(e.pointerId);
            if (pts.size < 2) pinch = null;
            if (pts.size > 0) return;
            svg.classList.remove('dragging');
            if (start && !moved) this.click(start.target.closest?.('[data-id]')?.dataset.id);
            start = null;
        };
        svg.addEventListener('pointerup', up);
        svg.addEventListener('pointercancel', up);
        svg.addEventListener('pointerleave', () => { if (this.hoverId) { this.hoverId = null; this.hover(null); } });
        svg.addEventListener('wheel', e => {
            e.preventDefault();
            this.takeOver();
            const m = this.local(e.clientX, e.clientY);
            const k = Math.max(.25, Math.min(3, this.cam.k * Math.exp(-e.deltaY * (e.deltaMode ? 0.05 : 0.0015))));
            const wx = (m.x - this.cam.x) / this.cam.k, wy = (m.y - this.cam.y) / this.cam.k;
            this.cam = { k, x: m.x - wx * k, y: m.y - wy * k };
            this.applyCam();
        }, { passive: false });
    }

    local(cx, cy) { const r = this.svg.getBoundingClientRect(); return { x: cx - r.left, y: cy - r.top }; }

    click(id) {
        if (!id) return;
        const item = this.items.get(id);
        if (!item || !this.isShown(id)) return;
        if (item.kind === 'b') {
            this.expanded.add(item.nid);
            this.relayout(true);
            this.render();
            // Look at what just opened up.
            this.takeOver();
            const n = this.nodes[item.nid], ids = new Set(['n' + n.id, ...n.kids.map(k => 'n' + k)]);
            this.frameBox(this.bbox(ids), 900, this.target.get('n' + n.id));
            return;
        }
        if (item.kind === 'c') { item.nid != null && this.select(this.nodes[item.nid].kids.at(-1)); return; }
        this.select(item.nid);
    }

    select(nid) {
        this.pause();
        this.takeOver();
        this.selected = nid;
        this.render();
        this.showLine(nid);
    }

    hover(id) {
        const item = id ? this.items.get(id) : null;
        if (item?.kind === 'n' && this.isShown(id)) this.showLine(item.nid, true);
        else this.showLine(this.manual ? this.selected ?? 0 : this.focusOf(this.steps[this.stepIndex]));
    }

    // ---------------------------------------------------------------- mini board

    showLine(nid, preview = false) {
        if (nid == null) nid = 0;
        const line = this.lineOf(nid);
        const b = [...this.rootBoard];
        let last = null;
        for (const id of line) { last = this.nodes[id].uci; applyUci(b, last); }
        this.setBoard(b, last, !preview || true);
        // Line text
        const n = this.nodes[nid];
        this.lineTitle.innerHTML = '';
        if (line.length === 0) {
            el('span', { text: preview ? 'The position now' : 'The position now' }, this.lineTitle);
        } else {
            el('span', { text: preview ? 'Pointing at' : 'The bot is imagining' }, this.lineTitle);
        }
        this.lineMoves.innerHTML = '';
        const sans = line.map(id => this.nodes[id].san);
        const parts = this.numbered(sans, 0).split(' ');
        parts.forEach((p, i) => el('span', { class: 'st-mv' + (i === parts.length - 1 ? ' last' : ''), text: p }, this.lineMoves));
        if (line.length === 0) el('span', { class: 'st-mv muted', text: `${this.sideName(this.rootWhite)} to move` }, this.lineMoves);
        const scored = nid === 0 ? this.stepIndex === this.steps.length - 1 : n.leave <= this.seq;
        if (scored && n.score != null) {
            const f = fillFor(n.score);
            const chip = el('span', { class: 'st-chip', text: scoreText(n) }, this.lineMoves);
            chip.style.background = f.fill; chip.style.color = f.ink;
            this.info.textContent = Math.abs(n.score) >= MATE ? (n.end === 'mate' ? 'Checkmate.' : `A forced checkmate: ${words(n.score)}.`) : `Score ${scoreText(n)}: ${words(n.score)}.`;
        } else this.info.textContent = nid === 0 ? '' : 'Not scored yet.';
    }

    setBoard(b, lastUci, animate) {
        const board = this.board;
        board.classList.toggle('animate', animate && !reduceMotion());
        // Last-move highlight
        board.querySelectorAll('.hl').forEach(h => h.remove());
        if (lastUci) for (const s of [lastUci.slice(0, 2), lastUci.slice(2, 4)]) {
            const h = el('div', { class: 'hl last-move' }, board);
            h.style.transform = this.sqTransform(sqIndex(s));
        }
        // Match pieces: same piece on the same square stays; otherwise the nearest of the same kind slides over.
        const old = this.boardPieces, keep = [], need = [];
        const used = new Set();
        for (let s = 0; s < 64; s++) {
            if (!b[s]) continue;
            const p = old.find(p => p.sq === s && p.code === b[s] && !used.has(p));
            if (p) { used.add(p); keep.push(p); } else need.push(s);
        }
        const free = old.filter(p => !used.has(p));
        for (const s of need) {
            let best = null, bd = 99;
            for (const p of free) {
                if (p.code !== b[s] || used.has(p)) continue;
                const d = Math.max(Math.abs((p.sq % 8) - (s % 8)), Math.abs((p.sq >> 3) - (s >> 3)));
                if (d < bd) { bd = d; best = p; }
            }
            if (best) { used.add(best); best.sq = s; keep.push(best); }
            else {
                const e = el('div', { class: 'piece ' + b[s] }, board);
                const p = { id: this.pieceId++, code: b[s], sq: s, el: e };
                e.style.transform = this.sqTransform(s);
                e.classList.add('enter');
                requestAnimationFrame(() => e.classList.remove('enter'));
                keep.push(p);
            }
        }
        for (const p of old) if (!used.has(p)) { p.el.classList.add('gone'); setTimeout(() => p.el.remove(), 250); }
        for (const p of keep) p.el.style.transform = this.sqTransform(p.sq);
        this.boardPieces = keep;
    }

    sqTransform(s) {
        const f = s % 8, r = s >> 3;
        const x = this.rootWhite ? f : 7 - f, y = this.rootWhite ? 7 - r : r;
        return `translate(${x * 100}%, ${y * 100}%)`;
    }
}
