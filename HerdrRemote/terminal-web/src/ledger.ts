// Row ledger for Read from here: tells the program's document from its fixed interface by how rows move, never by text,
// colour, symbol or cursor. Each non-blank row of a panel gets an identity that follows the row while the screen moves.
//
//   DOCK  : the row stood still twice since it last moved, in frames where rows above it were carried and non-blank text
//           was born between the carried block and it (it sits below the place where the document grows).
//   MOVED : a DOCK row later carried away from its place (a scroll took it up with the document, or the dock grew). It is
//           still interface, so reading skips its cells, but it no longer marks where the document ends.
//   FRESH : no proof yet.
//
// A row carried while a non-blank row below it stood still is document: its stand count restarts. Reading never goes at or
// below the first DOCK row (a wait, not a skip: a carry later proves the row moved). A dock rewrites its own rows in place,
// which gives them new identities; rows in the slots of the proven dock at or below the cursor row stay behind the barrier
// until text is carried through those slots.
//
// Surviving cells carry physical dock membership; standing bounds come from the active buffer and its current geometry.
// The page feeds it while the Pane is open, so a tap on a finished reply already knows the dock.
// Cost: one cell read and one whole-row alignment per fed frame, at most one feed every FEED_MS; nothing per byte and
// nothing while the terminal is quiet. The reader's questions are answered from the last feed without reading cells.
import type { Terminal } from '@xterm/xterm';
import { DOCK_CELL, screenRows, splitsOf } from './rows';

const FEED_MS = 100;
const RESIZE_TIMEOUT_MS = 2000;
// Inverse-video flag in xterm.js's foreground cell word (FgFlags.INVERSE).
const INVERSE = 0x4000000;
const FRESH = 0;
const DOCK = 1;
const MOVED = 2;
// A movement needs two distinct carried rows; a row needs two stands to become DOCK.
const MIN_CARRIED = 2;
const NEED = 2;
// Feed count stamped on an identity whose continuity was cut by a reset: it is never proven gone.
const UNKNOWN = Number.MAX_SAFE_INTEGER;

// One row identity. The reader keeps it as an opaque object to learn whether a spoken row still exists; `seen` is the
// number of the last feed that showed the row.
type Row = { status: number; stood: number; seen: number; owner: Ledger };

const blank = (s: string): boolean => s.trim() === '';

// Line diff of the screen with itself: rows non-blank and unique in both frames are anchors, the longest order-preserving
// chain of anchors is kept, and equal neighbours extend an anchor. from[y] is the previous row of current row y, or -1.
function align(prev: string[], cur: string[], widthChanged: boolean): number[] {
  if (widthChanged) {
    // Repainted padding and horizontal frame rules stretch with width, unlike the rows they anchor.
    const layout = (row: string): string => row.replace(/ {2,}/g, ' ').replace(/([─━═])\1{2,}/gu, '$1');
    prev = prev.map(layout);
    cur = cur.map(layout);
  }
  const n = cur.length;
  const from = new Array<number>(n).fill(-1);
  const cp = new Map<string, number[]>();
  const cc = new Map<string, number[]>();
  prev.forEach((s, y) => { if (!blank(s)) { const e = cp.get(s); if (e) { e.push(y); } else { cp.set(s, [y]); } } });
  cur.forEach((s, y) => { if (!blank(s)) { const e = cc.get(s); if (e) { e.push(y); } else { cc.set(s, [y]); } } });
  const pairs: [number, number][] = [];
  for (const [s, ys] of cc) { const ps = cp.get(s); if (ys.length === 1 && ps !== undefined && ps.length === 1) { pairs.push([ys[0], ps[0]]); } }
  pairs.sort((a, b) => a[0] - b[0]);
  // Longest increasing subsequence on the previous index.
  const tails: number[] = [];
  const back = new Array<number>(pairs.length).fill(-1);
  pairs.forEach((p, i) => {
    let lo = 0;
    let hi = tails.length;
    while (lo < hi) { const m = (lo + hi) >> 1; if (pairs[tails[m]][1] < p[1]) { lo = m + 1; } else { hi = m; } }
    back[i] = lo > 0 ? tails[lo - 1] : -1;
    tails[lo] = i;
  });
  const chain: [number, number][] = [];
  for (let at = tails.length > 0 ? tails[tails.length - 1] : -1; at >= 0; at = back[at]) { chain.push(pairs[at]); }
  chain.reverse();
  for (const [y, p] of chain) { from[y] = p; }
  // Extend anchors through equal neighbours (blank and repeated rows too), never crossing another anchor's order.
  const usedPrev = new Set(chain.map((c) => c[1]));
  for (const [y0, p0] of chain) {
    for (let d = 1; y0 + d < n && p0 + d < prev.length && from[y0 + d] === -1 && !usedPrev.has(p0 + d) && cur[y0 + d] === prev[p0 + d]; d++) {
      from[y0 + d] = p0 + d;
      usedPrev.add(p0 + d);
    }
    for (let d = 1; y0 - d >= 0 && p0 - d >= 0 && from[y0 - d] === -1 && !usedPrev.has(p0 - d) && cur[y0 - d] === prev[p0 - d]; d++) {
      from[y0 - d] = p0 - d;
      usedPrev.add(p0 - d);
    }
  }
  // Rows still unmatched but identical in place, when order allows (no crossing).
  for (let y = 0; y < n; y++) {
    if (from[y] !== -1 || y >= prev.length || usedPrev.has(y) || cur[y] !== prev[y]) { continue; }
    let ok = true;
    for (let z = 0; z < n && ok; z++) { if (from[z] !== -1 && ((z < y && from[z] > y) || (z > y && from[z] < y))) { ok = false; } }
    if (ok) { from[y] = y; usedPrev.add(y); }
  }
  return from;
}

// The ledger of one panel.
class Ledger {
  private rows: string[] = [];
  private objs: (Row | null)[] = [];
  // Number of bottom rows that the proven dock occupies (its slots).
  private territory = 0;
  private cursor = -1;
  private fed = -Infinity;
  private previousFeed = -Infinity;
  private ends: number[] = [];

  // The rows lose their continuity: identities taken from them can no longer be proven gone.
  reset(): void {
    for (const o of this.objs) { if (o !== null) { o.seen = UNKNOWN; } }
    this.rows = [];
    this.objs = [];
    this.territory = 0;
  }

  feed(cur: string[], cursorRow: number, fed: number, past: number, geometry: boolean, widthChanged: boolean, ends: number[]): void {
    const prev = this.rows;
    const prevObjs = this.objs;
    const n = cur.length;
    const oldHeld = this.cursor < 0 ? prev.length : Math.max(prev.length - this.territory, this.cursor);
    this.cursor = cursorRow;
    // Two full-width reverse-video status lines separate distinct documents, not one large dock.
    this.ends = ends.length < 2 ? [] : ends;
    this.previousFeed = this.fed;
    this.fed = fed;
    const objs = new Array<Row | null>(n).fill(null);
    this.rows = cur;
    this.objs = objs;
    if (prev.length === 0) {
      for (let y = 0; y < n; y++) { if (!blank(cur[y])) { objs[y] = { status: FRESH, stood: 0, seen: fed, owner: this }; } }
      return;
    }
    // A viewport move can leave the old dock entirely in history. Its old slots do not belong to new screen rows.
    if (past > 0 && prevObjs.some((row, y) => y < past && row?.status === DOCK)) { this.territory = 0; }
    const from = align(prev, cur, widthChanged);
    const joined = geometry && from.reduce((count, src, y) => count + Number(src >= 0 && !blank(cur[y])), 0) >= MIN_CARRIED;
    if (geometry && !(joined && from.some((src, y) => src >= oldHeld && src - prev.length === y - n && !blank(cur[y])))) {
      // Carry a standing suffix only when a row inside it kept its bottom-relative slot in the ordered repaint.
      this.territory = 0;
    }
    const carried = new Set<string>();
    let maxMoved = -1;
    for (let y = 0; y < n; y++) {
      const p = from[y];
      if (p !== -1 && p !== y && !blank(cur[y])) {
        carried.add(cur[y]);
        maxMoved = Math.max(maxMoved, y);
      }
    }
    const moved = carried.size >= MIN_CARRIED;
    const end = this.ends.find((y) => y > maxMoved) ?? n;
    let lastStill = -1;
    // bornBefore[y]: non-blank text was born between the carried block and row y.
    const bornBefore = new Array<boolean>(n).fill(false);
    if (moved) {
      for (let y = n - 1; y >= 0; y--) { if (from[y] === y && !blank(cur[y])) { lastStill = y; break; } }
      let born = false;
      for (let y = Math.max(0, maxMoved + 1); y < n; y++) {
        bornBefore[y] = born;
        if (from[y] === -1 && !blank(cur[y])) { born = true; }
      }
    }
    for (let y = 0; y < n; y++) {
      if (blank(cur[y])) { continue; }
      const p = from[y];
      const o = p !== -1 ? prevObjs[p] : null;
      if (o === null) { objs[y] = { status: FRESH, stood: 0, seen: fed, owner: this }; continue; }
      objs[y] = o;
      o.seen = fed;
      if (geometry) {
        // Resize/repaint alone is not a content scroll. Keep a dock only when the ordered comparison also found its surroundings.
        if (!joined) { o.status = FRESH; }
        o.stood = 0;
        continue;
      }
      if (!moved) { continue; }
      if (p !== y) {
        // A proven dock row that moves stays interface but stops standing for the dock; its slots keep their claim, the
        // program redraws its dock there. Any other row is document only when a lower row stood (a whole-screen shift
        // proves nothing about it), and passing through the dock's slots ends their claim.
        if (o.status !== FRESH) { o.status = MOVED; o.stood = 0; continue; }
        if (lastStill <= y) { continue; }
        o.stood = 0;
        const low = Math.max(y, p);
        if (low >= n - this.territory) { this.territory = n - 1 - low; }
      } else if (y > maxMoved && y <= end && bornBefore[y]) {
        o.stood++;
        if (o.stood >= NEED) { o.status = DOCK; }
      }
    }
    for (let y = 0; y < n; y++) {
      if (objs[y]?.status === DOCK) { this.territory = Math.max(this.territory, n - y); break; }
    }
  }

  get hasBarrier(): boolean {
    return this.territory > 0 || this.ends.length > 0;
  }

  // First screen row at or below fromRow that reading must not reach, or -1.
  barrier(fromRow: number): number {
    if (!this.hasBarrier) { return -1; }
    const n = this.objs.length;
    const held = this.ends.length === 0 && this.cursor >= 0 ? Math.max(n - this.territory, this.cursor) : n;
    for (let y = Math.max(0, fromRow); y < n; y++) {
      if (this.objs[y]?.status === DOCK || y >= held || this.ends.includes(y)) { return y; }
    }
    return -1;
  }

  // Row y is a proven dock row carried away from its place.
  moved(y: number): boolean {
    return this.objs[y]?.status === MOVED;
  }

  gone(row: Row): boolean {
    // Feeds on another buffer or panel do not count as this row going missing.
    return row.seen < this.previousFeed;
  }

  identity(y: number): Row | null {
    return this.objs[y] ?? null;
  }
}

type Panel = { left: number; right: number; ledger: Ledger };
type Grid = { type: 'normal' | 'alternate'; cols: number; rows: number; base: number; cuts: string; panels: Panel[] };

// Fed from the page after parsed writes while the Pane is open; queried by the reader in screen rows (buffer row - baseY).
export class RowLedger {
  // A panel is the column interval between full-height separators: a bar glyph on at least half of the rows in one run.
  private grids = new WeakMap<object, Grid>();
  private grid: Grid | undefined;
  private repaint: Grid | undefined;

  private get panels(): Panel[] { return this.grid?.panels ?? []; }
  private fedAt = -Infinity;
  private timer = 0;
  private resizeDeadline = 0;
  private repaintQuietAt = 0;
  // A write was parsed after the last feed: the screen may differ from what the ledger holds.
  private stale = false;
  private feeds = 0;

  constructor(private readonly term: Terminal, private readonly syncLeft: () => number) {}

  // Number of feeds so far: the reader takes identities once per feed.
  get fed(): number {
    return this.feeds;
  }

  // The screen still holds the rows of the last feed.
  get fresh(): boolean {
    return !this.stale;
  }

  // Call after every parsed write. Feeds now when the last feed is FEED_MS old, else once when it is.
  written(): void {
    this.stale = true;
    if (this.resizeDeadline !== 0) {
      // The first repaint must replace the resize timeout; otherwise intake can see a repainted screen with the old grid.
      this.repaintQuietAt = performance.now() + FEED_MS;
      window.clearTimeout(this.timer);
      this.timer = 0;
    }
    if (this.timer !== 0) { return; }
    const wait = this.feedWait();
    if (wait <= 0) { this.feed(); } else { this.timer = window.setTimeout(this.due, wait); }
  }

  // Keep the last grid until the CLI's repaint has settled, or bound the wait when no repaint arrives.
  resized(): void {
    if (this.grid === undefined) { return; }
    this.repaintQuietAt = this.resizeDeadline = performance.now() + RESIZE_TIMEOUT_MS;
    this.reset();
  }

  // A proven floor must be reconciled before acquisition and marks resume. Without one, keep following the content.
  get resizeWait(): number {
    return this.resizeDeadline === 0 || !this.panels.some((p) => p.ledger.hasBarrier) ? 0 : Math.max(1, this.feedWait());
  }

  private feedWait(): number {
    const now = performance.now();
    const repaint = this.resizeDeadline === 0 ? 0 : Math.min(this.resizeDeadline, this.repaintQuietAt) - now;
    return Math.max(this.fedAt + FEED_MS - now, this.syncLeft(), repaint);
  }

  // Reconcile a buffer activation at the next settled feed; the normal buffer can outlive the alternate one.
  reset(): void {
    this.stale = true;
    if (this.timer === 0) {
      this.timer = window.setTimeout(this.due, Math.max(1, this.feedWait()));
    }
  }

  // A reconnect to the same stream can repaint the last frame; a different stream cannot inherit its proof.
  replaced(sameStream: boolean): void {
    this.repaint = sameStream ? this.grid : undefined;
    this.grids = new WeakMap();
    this.grid = undefined;
    if (this.resizeDeadline !== 0) {
      this.resizeDeadline = 0;
      window.clearTimeout(this.timer);
      this.timer = 0;
    }
    this.reset();
  }

  private readonly due = (): void => {
    this.timer = 0;
    if (!this.stale) { return; }
    const left = this.feedWait();
    if (left > 0) { this.timer = window.setTimeout(this.due, left); return; }
    this.feed();
  };

  private feed(): void {
    const resized = this.resizeDeadline !== 0;
    this.resizeDeadline = 0;
    this.fedAt = performance.now();
    this.stale = false;
    this.feeds++;
    const term = this.term;
    const buffer = term.buffer.active;
    const rows = term.rows;
    const cols = term.cols;
    const cells = screenRows(buffer.baseY, rows);
    const need = Math.max(4, Math.ceil(rows / 2));
    const xs = [...new Set(splitsOf(cells).filter((s) => s.bottom - s.top + 1 >= need).map((s) => s.x))];
    const cuts = xs.join(',');
    const core = (term as any)._core.buffer;
    // Only the initial settled paint can restore a replaced stream's last geometry, and only in the same buffer kind.
    const repaint = this.repaint?.type === buffer.type ? this.repaint : undefined;
    this.repaint = undefined;
    const prev = this.grids.get(core.lines) ?? repaint;
    const geometry = resized || repaint !== undefined || (prev !== undefined && (prev.cols !== cols || prev.rows !== rows));
    const oldRight = prev?.cols ?? 0;
    let panels = prev?.panels;
    if (panels === undefined || cuts !== prev?.cuts || oldRight !== cols) {
      const old = panels ?? [];
      const edges = [-1, ...xs, cols];
      panels = [];
      for (let i = 0; i + 1 < edges.length; i++) {
        const left = edges[i] + 1;
        const right = edges[i + 1];
        if (right <= left) { continue; }
        const same = old.find((p) => p.left === left && (p.right === right || (p.right === oldRight && right === cols)));
        panels.push({ left, right, ledger: same?.ledger ?? new Ledger() });
      }
      for (const p of old) { if (!panels.some((n) => n.ledger === p.ledger)) { p.ledger.reset(); } }
    }
    this.grid = { type: buffer.type, cols, rows, base: buffer.baseY, cuts, panels };
    this.grids.set(core.lines, this.grid);
    const cursorRow = buffer.cursorY;
    const cursorCol = buffer.cursorX;
    for (const p of this.panels) {
      const text = cells.map((c) => c.slice(p.left, p.right).join('').trimEnd());
      const ends: number[] = [];
      // A row painted in inverse video across the whole panel is a status band that divides two documents (vim windows);
      // a dock is never proven past it.
      if (buffer.type === 'alternate') {
        for (let y = 0; y < rows; y++) {
          if (blank(text[y])) { continue; }
          const data = core.lines.get(buffer.baseY + y)?._data as Uint32Array | undefined;
          const left = p.left * 3 + 1;
          const right = p.right * 3 - 2;
          if (!data || !(data[left] & INVERSE) || !(data[right] & INVERSE)) { continue; }
          let x = left + 3;
          while (x < right && (data[x] & INVERSE) !== 0) { x += 3; }
          if (x === right) { ends.push(y); }
        }
      }
      p.ledger.feed(text, cursorCol >= p.left && cursorCol < p.right ? cursorRow : -1, this.feeds, prev === undefined || geometry ? 0 : buffer.baseY - prev.base, geometry, prev !== undefined && oldRight !== cols, ends);
      for (let y = 0; y < rows; y++) {
        const row = p.ledger.identity(y);
        if (row === null || row.status === FRESH) { continue; }
        // Mark cells, not y coordinates: xterm copies this spare bit with the cell on scroll and reflow,
        // and removes it on a rewrite. Keep only the text extent, not neighbouring panes or empty slots.
        const line = core.lines.get(buffer.baseY + y) as { _data: Uint32Array } | undefined;
        if (line === undefined) { continue; }
        const rowCells = cells[y];
        let end = Math.min(rowCells.length, p.right);
        while (end > p.left && rowCells[end - 1] === ' ') { end--; }
        let start = p.left;
        while (start < end && rowCells[start] === ' ') { start++; }
        for (let x = start * 3 + 2; x < end * 3; x += 3) { line._data[x] |= DOCK_CELL; }
      }
    }
  }

  private panel(col: number): Panel | undefined {
    const current = this.grids.get((this.term as any)._core.buffer.lines);
    return current?.cols === this.term.cols && current.rows === this.term.rows && current.base === this.term.buffer.active.baseY ? current.panels.find((p) => col >= p.left && col < p.right) : undefined;
  }

  // First screen row at or below `row` in the panel of `col` that reading must not reach, or -1.
  barrier(row: number, col: number): number {
    return this.panel(col)?.ledger.barrier(row) ?? -1;
  }

  // A dock row observed moving on the current screen is never a standing barrier.
  moved(row: number, col: number): boolean {
    return this.panel(col)?.ledger.moved(row) ?? false;
  }

  // The identity of the screen row in the panel of `col` at the last feed, or null; ask only while `fresh`.
  identity(row: number, col: number): object | null {
    return this.panel(col)?.ledger.identity(row) ?? null;
  }

  // Membership of the exact cached row, not a claim on its former screen slot.
  isInterface(o: object): boolean {
    return (o as Row).status !== FRESH;
  }

  // True once the row that held this identity was missing from two feeds in a row: one fed frame can catch a repaint in
  // progress, a row that the program replaced stays missing.
  gone(o: object): boolean {
    const row = o as Row;
    return row.owner.gone(row);
  }
}
