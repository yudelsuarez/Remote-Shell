// Capture a closed list of terminal sentences and search the visible screen for their marks.
// Send readstart and readend to C# for speech; readstate identifies the sentence being spoken.
// Reading never moves the viewport.
import type { Terminal } from '@xterm/xterm';
import type { Anchors, Cell as StreamCell, Holder, Point, Span } from './anchor';
import type { RowLedger } from './ledger';
import { tableAt } from './regions';
import { bandAt, blockOf, bottomOf, indentOf, isBlank, regionAt, screenRows, type Area, type Block, type Cell, type Char } from './rows';

export type ReadState = 'waiting' | 'playing' | 'paused' | 'listening';

const MAX_UNSPOKEN = 400;
const CHUNK_ROWS = 160;
// Exclude box/block glyphs, geometric shapes, braille, arrows, technical symbols, dingbats, private-use characters
// (including planes 15-16 and image placeholders), and pictographs from speech.
const SYMBOLS = /[←-⇿⌀-⏿─-◿✀-➿⠀-⣿-\u{f0000}-\u{10ffff}]|\p{Extended_Pictographic}/gu;
const LETTER = /[\p{L}\p{N}]/u;
const GAP_LETTER = /\p{L}/u;
const ENDS = /[.!?…]["”')\]]*$/;

// A candidate sentence not yet captured in the list.
type Candidate = { text: string; first: Point; last: Point; left: number; right: number };
type ListItem = { text: string; key: string; left: number; right: number; cols: number };

export interface ReadingDeps {
  term: Terminal;
  anchors: Anchors;
  // The caller adds the current reading lease before posting to C#.
  post(message: Record<string, unknown>): void;
  // Exclude the cursor row from reading while the program displays its input cursor.
  cursorVisible(): boolean;
  // The row ledger, in screen rows: where the program's fixed interface begins.
  ledger: RowLedger;
  // Request an overlay frame after reading state changes.
  redraw(): void;
}

// Build one visible stream and locate a closed list by a unique anchor and its ordered neighbours.
export function markLocator(cells: StreamCell[], items: { key: string }[]): (current: number) => Map<number, StreamCell[]> | null {
  let stream = '';
  const cellAt: number[] = [];
  for (const [index, cell] of cells.entries()) {
    stream += cell.ch;
    // String searches use UTF-16 offsets; a wide or combined cell can cover several offsets.
    for (let offset = 0; offset < cell.ch.length; offset++) { cellAt.push(index); }
  }

  const adjacent = (edge: number, key: string, side: number, partial: boolean): { start: number; end: number } | null => {
    if (key === '') { return null; }
    const after = side === 1;
    const start = after ? stream.indexOf(key, edge) : edge >= key.length ? stream.lastIndexOf(key, edge - key.length) : -1;
    const end = start + key.length;
    if (start >= 0 && !GAP_LETTER.test(after ? stream.slice(edge, start) : stream.slice(end, edge))) { return { start, end }; }
    if (!partial) { return null; }

    for (let length = Math.min(key.length - 1, after ? stream.length - edge : edge); length > 0; length--) {
      const start = after ? stream.length - length : 0;
      const end = after ? stream.length : length;
      if (GAP_LETTER.test(after ? stream.slice(edge, start) : stream.slice(end, edge))) { break; }
      const visible = stream.slice(start, end);
      if (after ? key.startsWith(visible) : key.endsWith(visible)) { return { start, end }; }
    }
    return null;
  };

  return (current) => {
    const key = items[current]?.key ?? '';
    let survivors: { anchor: number; start: number; end: number }[] = [];
    for (let at = key === '' ? -1 : stream.indexOf(key); at >= 0; at = stream.indexOf(key, at + 1)) {
      const end = at + key.length;
      const firstIndex = cellAt[at];
      const first = cells[firstIndex];
      const prev = cells[firstIndex - 1];
      if (prev !== undefined && prev.row === first.row && prev.col + prev.width === first.col && LETTER.test(prev.ch)) { continue; }
      const lastIndex = cellAt[end - 1];
      const last = cells[lastIndex];
      const next = cells[lastIndex + 1];
      if (next !== undefined && last.row === next.row && last.col + last.width === next.col && LETTER.test(next.ch)) { continue; }
      survivors.push({ anchor: at, start: at, end });
    }
    const sides = [1, -1];
    const stopped = new Set<number>();
    for (let distance = 1; survivors.length > 1 && stopped.size < sides.length; distance++) {
      for (const side of sides) {
        if (survivors.length === 1) { break; }
        if (stopped.has(side)) { continue; }
        const neighbor = items[current + side * distance];
        const narrowed: typeof survivors = [];
        if (neighbor !== undefined) {
          for (const occurrence of survivors) {
            const match = adjacent(side === 1 ? occurrence.end : occurrence.start, neighbor.key, side, false);
            if (match === null) { continue; }
            narrowed.push({ anchor: occurrence.anchor, start: side === 1 ? occurrence.start : match.start, end: side === 1 ? match.end : occurrence.end });
          }
        }
        if (narrowed.length === 0) { stopped.add(side); } else { survivors = narrowed; }
      }
    }
    if (survivors.length !== 1) { return null; }

    const anchor = survivors[0].anchor;
    const end = anchor + key.length;
    const markedCells = (start: number, end: number): StreamCell[] => cells.slice(cellAt[start], cellAt[end - 1] + 1);
    const located = new Map([[current, markedCells(anchor, end)]]);
    for (const side of sides) {
      let edge = side === 1 ? end : anchor;
      for (let i = current + side; i >= 0 && i < items.length; i += side) {
        const neighbor = items[i];
        const match = adjacent(edge, neighbor.key, side, true);
        if (match === null) { break; }
        located.set(i, markedCells(match.start, match.end));
        edge = side === 1 ? match.end : match.start;
      }
    }
    return located;
  };
}

export class Reader {
  private items: ListItem[] = [];
  private marks = new Map<number, StreamCell[]>();
  private current = 0;
  private state: ReadState = 'waiting';
  // C# assigns the reading ID in response to readstart; queue messages while the ID is 0.
  id = 0;
  private outbox: Record<string, unknown>[] = [];
  private started = false;
  // Keep the list and marks without drawing while its pane is hidden or the app is backgrounded.
  private detached = false;
  // An explicit selection is read in full, including the terminal's interface.
  private ledgerOff = false;

  constructor(private readonly deps: ReadingDeps) {}

  get active(): boolean {
    return this.started;
  }

  locate(): void {
    if (!this.started || this.detached) { return; }
    const item = this.items[this.current];
    const { term, anchors } = this.deps;
    const buffer = term.buffer.active;
    const top = buffer.type === 'alternate' ? 0 : buffer.viewportY;
    const bottom = top + term.rows - 1;
    const visible = anchors.cells(top, bottom);
    const cells = item !== undefined && term.cols === item.cols && (item.left !== 0 || item.right !== term.cols) ? visible.filter((cell) => cell.col >= item.left && cell.col < item.right) : visible;
    const located = markLocator(cells, this.items)(this.current);
    if (located === null) {
      if (this.marks.size === 0) { return; }
      const chars: string[][] = [];
      for (const { ch, row, col } of visible) { (chars[row - top] ??= [])[col] = ch; }
      for (const [seq, mark] of this.marks) {
        if (mark.some(({ ch, row, col }) => row >= top && row <= bottom && chars[row - top]?.[col] !== ch)) { this.marks.delete(seq); }
      }
      return;
    }

    this.marks = located;
  }

  // ---- starting and ending ------------------------------------------------------------------------------------------------------

  // Capture the list once, from the selection head to the cursor row or screen end.
  readFrom(head: Span): boolean {
    this.clear();
    const holder: Holder = { band: null };
    this.deps.anchors.resolve([head], holder, head);
    if (head.status !== 'found' || head.loc === null) { return false; }
    const start = head.loc.first;
    const term = this.deps.term;
    const buffer = term.buffer.active;
    let endRow = buffer.viewportY + term.rows;
    const cursorRow = buffer.baseY + buffer.cursorY;
    if (buffer.type === 'normal' && cursorRow <= start.row) { return false; }
    if (cursorRow > start.row && cursorRow < endRow) { endRow = cursorRow; }
    const found = this.candidates({ row: start.row, col: start.col - 1 }, { row: endRow, col: 0 }, MAX_UNSPOKEN + 1, false);
    return this.beginClosed(found);
  }

  // Keep the fixed selection bounded; look ahead one piece to detect truncation.
  readSelection(head: Span, tail: Span): boolean {
    this.clear();
    const holder: Holder = { band: null };
    this.deps.anchors.resolve([head, tail], holder, head);
    if (head.status !== 'found' || head.loc === null || tail.status !== 'found' || tail.loc === null) { return false; }
    const start = head.loc.first;
    const end = tail.loc.last;
    const found = this.candidates({ row: start.row, col: start.col - 1 }, { row: end.row, col: end.col + tail.loc.lastWidth }, MAX_UNSPOKEN + 1, true);
    return this.beginClosed(found);
  }

  private beginClosed(list: Candidate[]): boolean {
    if (list.length === 0) { return false; }
    const truncated = list.length > MAX_UNSPOKEN;
    if (truncated) { list.pop(); }
    this.beginWith(list);
    this.send(truncated ? { type: 'readend', truncated: true } : { type: 'readend' });
    return true;
  }

  private beginWith(list: Candidate[]): void {
    this.started = true;
    this.detached = false;
    this.current = 0;
    this.state = 'waiting';
    const cols = this.deps.term.cols;
    for (const { text, first, last, left, right } of list) {
      const cells = this.deps.anchors.cells(first.row, last.row, left, right);
      const key = cells.filter((cell) => (cell.row > first.row || cell.col >= first.col) && (cell.row < last.row || cell.col <= last.col)).map((cell) => cell.ch).join('');
      this.items.push({ text, key, left, right, cols });
    }
    this.locate();
    this.deps.post({ type: 'readstart', texts: this.items.map((item) => item.text) });
    this.outbox = [];
    this.deps.redraw();
  }

  // Attach C#'s reading ID; native-only reads may have no page-owned list.
  attach(id: number): void {
    this.id = id;
    if (!this.started) { return; }
    const reattaching = this.detached;
    this.detached = false;
    if (reattaching) { this.locate(); }
    const held = this.outbox;
    this.outbox = [];
    for (const message of held) { this.deps.post({ ...message, id }); }
    this.deps.redraw();
  }

  // Detach when the pane is hidden or the app is backgrounded, preserving the list and marks.
  detach(): void {
    if (!this.started) { return; }
    this.detached = true;
    this.id = 0;
    this.deps.redraw();
  }

  // Release the list and marks when reading stops, ends or is replaced.
  clear(): void {
    this.items = [];
    this.marks.clear();
    this.started = this.detached = this.ledgerOff = false;
    this.id = 0;
    this.current = 0;
    this.state = 'waiting';
    this.outbox = [];
    this.deps.redraw();
  }

  private send(message: Record<string, unknown>): void {
    if (this.id === 0) { this.outbox.push(message); } else { this.deps.post({ ...message, id: this.id }); }
  }

  setState(seq: number, state: ReadState): void {
    if (!this.started) { return; }
    const changed = seq !== this.current;
    this.current = seq;
    this.state = state;
    if (changed) { this.locate(); }
    this.deps.redraw();
  }

  // ---- the mark ---------------------------------------------------------------------------------------------------------------

  // Draw the current sentence only where its stored cells are visible.
  mark(): { areas: Area[]; state: ReadState } | null {
    if (!this.started || this.detached || this.state === 'listening' || this.deps.ledger.resizeWait > 0) { return null; }
    const cells = this.marks.get(this.current);
    if (cells === undefined) { return null; }
    const areas: Area[] = [];
    this.addAreas(cells, areas);
    return areas.length === 0 ? null : { areas, state: this.state };
  }

  // Lightly highlight the visible rows of every stored sentence, including spoken ones.
  pending(): Area[] {
    if (!this.started || this.detached || this.state === 'listening' || this.deps.ledger.resizeWait > 0) { return []; }
    const areas: Area[] = [];
    for (const cells of this.marks.values()) { this.addAreas(cells, areas); }
    return areas;
  }

  private addAreas(cells: StreamCell[], areas: Area[]): void {
    const { term } = this.deps;
    const buffer = term.buffer.active;
    const top = buffer.type === 'alternate' ? 0 : buffer.viewportY;
    let area: Area | undefined;
    for (const cell of cells) {
      const row = cell.row - top;
      if (row < 0) { continue; }
      if (row >= term.rows) { break; }
      const right = cell.col + cell.width;
      if (area?.top === row) {
        area.right = right;
      } else {
        area = { top: row, bottom: row, left: cell.col, right };
        areas.push(area);
      }
    }
  }

  // ---- the sentences of the terminal ----------------------------------------------------------------------------------------------

  // Read at most limit sentences between exclusive cell bounds, in stream order within the starting panel.
  // In Read from here, a floating element stops scanning the snapshot.
  private candidates(after: Point, until: Point, limit: number, includeInterface: boolean): Candidate[] {
    const term = this.deps.term;
    const buffer = term.buffer.active;
    const alt = buffer.type === 'alternate';
    const list: Candidate[] = [];
    let barrier = false;
    const lastRow = Math.min(until.row, buffer.length - 1);
    const cursor = !includeInterface && this.deps.cursorVisible() ? buffer.baseY + buffer.cursorY : -1;
    // Stop at the program's standing interface and skip carried interface rows even in scrollback.
    const ledger = this.deps.ledger;
    const col = Math.max(0, after.col);
    this.ledgerOff = includeInterface;
    let floor = Number.MAX_SAFE_INTEGER;
    if (!this.ledgerOff) {
      const bar = ledger.barrier(Math.max(0, after.row - buffer.baseY), col);
      if (bar >= 0) { floor = buffer.baseY + bar; }
    }
    const region = alt ? regionAt(screenRows(0, term.rows), after.row, col) : { top: 0, bottom: Infinity, left: 0, right: term.cols };
    const { left: panelLeft, right: panelRight, top: panelTop } = region;
    const panelBottom = region.bottom - 1;
    let from = alt ? 0 : Math.max(0, after.row);
    while (from <= lastRow && list.length < limit && !barrier) {
      let to = alt ? term.rows - 1 : Math.min(lastRow, from + CHUNK_ROWS - 1);
      to = Math.min(to, lastRow);
      const rows = screenRows(from, to - from + 1, !this.ledgerOff);
      const contextFrom = Math.max(0, from - 3);
      const context = screenRows(contextFrom, Math.min(buffer.length - 1, to + 3) - contextFrom + 1);
      // A box needs a left edge as well as a right edge. A right-aligned fragment alone at a dock cutoff
      // is floating over the next boxed row, not continuing the preceding table text.
      let floated = -1;
      const edge = floor - contextFrom - 1;
      if (edge > 0 && edge < context.length && floor - 1 <= panelBottom) {
        const boxed = context[edge - 1].slice(panelLeft, panelRight).join('').trimEnd();
        const trailer = context[edge].slice(panelLeft, panelRight).join('').trimEnd();
        if (/^\s*[│┃├┠┝].*[│┃┤┨┥]$/u.test(boxed) && !isBlank(trailer) && !/^[│┃├┠┝]/u.test(trailer.trimStart()) && trailer.length === boxed.length) {
          const inside = boxed.slice(indentOf(boxed) + 1, -1);
          const textEnd = isBlank(inside) ? indentOf(boxed) + 1 : boxed.slice(0, -1).trimEnd().length;
          if (indentOf(trailer) >= textEnd) { floated = floor - 1; }
        }
      }
      // Blank cells outside the requested bounds, at the visible input cursor's row, at and below the ledger's barrier, or on
      // interface rows the ledger saw carried away.
      const shape = rows.map((row) => row.slice());
      for (let i = 0; i < rows.length; i++) {
        const row = from + i;
        const cells = rows[i];
        const blank = row === cursor || row >= floor || row === floated || (!this.ledgerOff && row >= buffer.baseY && ledger.moved(row - buffer.baseY, col));
        const outside = row < after.row || row > until.row;
        for (let x = 0; x < cells.length; x++) {
          if (blank) { shape[i][x] = ' '; }
          if (blank || outside || (row === after.row && x <= after.col) || (row === until.row && x >= until.col)) { cells[x] = ' '; }
        }
      }
      if (!includeInterface) {
        // Stop at floating elements; exclude background bands such as user messages and input boxes from speech.
        for (let i = 0; i < rows.length && !barrier; i++) {
          const kind = rows[i].some((c) => c.trim() !== '') ? bandAt(from + i, panelLeft, panelRight) : 'none';
          if (kind === 'float') {
            barrier = true;
            for (let k = i; k < rows.length; k++) {
              rows[k] = rows[k].map(() => ' ');
              shape[k] = rows[k];
            }
          } else if (kind === 'row') {
            rows[i] = rows[i].map(() => ' ');
            shape[i] = rows[i];
          }
        }
      }
      const rect = { top: Math.max(0, panelTop - from), bottom: Math.min(rows.length, region.bottom - from), left: panelLeft, right: panelRight };
      const panel = rows.map((r, y) => (from + y < panelTop || from + y > panelBottom ? '' : r.slice(panelLeft, panelRight).join('')));
      for (let row = 0; row < panel.length && list.length < limit; row++) {
        if (isBlank(panel[row])) { continue; }
        let top = row;
        while (top > rect.top && !isBlank(shape[top - 1].slice(panelLeft, panelRight).join(''))) { top--; }
        const table = tableAt(shape, term.cols, rect, top);
        if (table !== null) {
          for (const record of table.records) {
            if (list.length >= limit) { break; }
            const block = blockOf(rows, top, table.bottom - 1, panelLeft, panelRight, record);
            let firstCell: Cell | null = null;
            let lastCell: Cell | null = null;
            // The mark spans terminal order, even when a field continues on the next row.
            for (const { cell } of block.chars) {
              if (cell === null) { continue; }
              if (firstCell === null || cell.row < firstCell.row || (cell.row === firstCell.row && cell.col < firstCell.col)) { firstCell = cell; }
              if (lastCell === null || cell.row > lastCell.row || (cell.row === lastCell.row && cell.col > lastCell.col)) { lastCell = cell; }
            }
            if (firstCell === null || lastCell === null) { continue; }
            const text = speakable(block.text);
            if (!LETTER.test(text)) { continue; }
            const firstPoint = { row: from + firstCell.row, col: firstCell.col };
            const lastPoint = { row: from + lastCell.row, col: lastCell.col };
            list.push({ text, first: firstPoint, last: lastPoint, left: panelLeft, right: panelRight });
          }
          row = table.bottom - 1;
          continue;
        }
        const bottom = bottomOf(panel, row);
        const block = blockOf(rows, row, bottom, panelLeft, panelRight);
        for (const sentence of this.sentencesOf(block, from, panelLeft, panelRight, list.length === 0)) { list.push(sentence); }
        row = bottom;
      }
      if (alt) { break; }
      // Start the next chunk after a nearby trailing blank row when possible, avoiding a paragraph split.
      let next = to + 1;
      for (let i = panel.length - 1; i > panel.length - 30 && i > 0; i--) {
        if (isBlank(panel[i]) && next < lastRow) { next = from + i + 1; break; }
      }
      from = Math.max(next, from + 1);
    }
    return list.slice(0, limit);
  }

  // Speech pieces keep their original character-to-cell map; only the first piece of the reading gets the latency cut.
  private sentencesOf(block: Block, top: number, left: number, right: number, first: boolean): Candidate[] {
    const chars = block.chars;
    const pieces = speechPieces(block.text, first);
    const out: Candidate[] = [];
    for (const { start: a, end: b } of pieces) {
      const slice: Char[] = chars.slice(a, b);
      const cells = slice.filter((c) => c.cell !== null);
      if (cells.length === 0) { continue; }
      const text = speakable(slice.map((c) => c.ch).join(''));
      if (!LETTER.test(text)) { continue; }
      const first = cells[0].cell!;
      const last = cells[cells.length - 1].cell!;
      const firstPoint = { row: top + first.row, col: first.col };
      const lastPoint = { row: top + last.row, col: last.col };
      out.push({ text, first: firstPoint, last: lastPoint, left, right });
    }
    return out;
  }

}

const SENTENCE_START = /\s+(?=[\p{Lu}\d¿¡"“'(])/gu;
const ABBREVIATION = /\b(?:mr|mrs|ms|dr|dra|prof|sr|sra|jr|st|vs|etc|e\.g|i\.e|p\.ej)\.["”')\]]*$/iu;

type SpeechPiece = { start: number; end: number };

// Return offsets, not copied text, so the caller maps speech pieces back to their original terminal cells.
function speechPieces(text: string, first: boolean): SpeechPiece[] {
  const sentences: [number, number][] = [];
  let start = 0;
  for (const gap of text.matchAll(SENTENCE_START)) {
    const before = text.slice(start, gap.index);
    if (ENDS.test(before) && !ABBREVIATION.test(before)) {
      sentences.push([start, gap.index]);
      start = gap.index + gap[0].length;
    }
  }
  sentences.push([start, text.length]);
  const joined: [number, number][] = [];
  let pending: [number, number] | null = null;
  for (const piece of sentences) {
    if (piece[0] === piece[1]) { continue; }
    pending = pending === null ? piece : [pending[0], piece[1]];
    if (pending[1] - pending[0] >= 20) { joined.push(pending); pending = null; }
  }
  if (pending !== null) {
    if (joined.length > 0) { joined[joined.length - 1][1] = pending[1]; } else { joined.push(pending); }
  }
  const out: SpeechPiece[] = [];
  for (let group = 0; group < joined.length; group++) {
    const [a, b] = joined[group];
    const cuts: number[] = [];
    if (first && group === 0) {
      const words = [...text.slice(a, b).matchAll(/\S+/gu)];
      if (words.length > 10) {
        const tenth = words[9];
        const after = a + tenth.index + tenth[0].replace(/[,;:—–-]+$/u, '').length;
        for (let i = after; i < b; i++) { if (pieceMark(text, i)) { cuts.push(i + 1); break; } }
      }
    }
    cuts.push(b);
    let from = a;
    for (const end of cuts) {
      while (end - from > 250) {
        let cut = -1;
        for (let i = from; i < from + 250; i++) { if (pieceMark(text, i)) { cut = i + 1; } }
        if (cut < 0) { for (let i = from + 249; i > from; i--) { if (/\s/u.test(text[i])) { cut = i; break; } } }
        if (cut <= from) { break; }
        out.push({ start: from, end: cut });
        from = cut;
        while (from < end && /\s/u.test(text[from])) { from++; }
      }
      if (end > from) {
        out.push({ start: from, end });
      }
      from = end;
      while (from < b && /\s/u.test(text[from])) { from++; }
    }
  }
  return out;
}

function pieceMark(text: string, at: number): boolean {
  return /[,;:—–]/u.test(text[at]) || (text[at] === '-' && /\s/u.test(text[at - 1] ?? '') && /\s/u.test(text[at + 1] ?? ''));
}

// Strip symbols and collapse whitespace for speech.
export function speakable(text: string): string {
  return text.replace(SYMBOLS, ' ').replace(/\s+/g, ' ').trim();
}
