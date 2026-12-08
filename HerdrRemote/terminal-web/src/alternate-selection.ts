import type { IBufferCell, IBufferLine } from '@xterm/xterm';
import type { Anchors, Point } from './anchor';
import { markLocator } from './reading';

export type Run = { row: number; first: number; last: number };
type Glyph = { col: number; width: number; evidence: string; changed: boolean };
// key is the row's selected text as reading keys its list; col is where that text starts.
type Row = { first: number; last: number; glyphs: Glyph[]; wrapped: boolean; text: string; key: string; col: number };
type Handle = 'start' | 'end';

// Keep written spaces distinct from unused cells, and hard breaks distinct from wraps.
export function rowEvidence(line: IBufferLine, scratch: IBufferCell, first: number, last: number): string {
  let evidence = line.isWrapped ? 'W' : 'H';
  for (let col = first; col <= last; col++) {
    const cell = line.getCell(col, scratch)!;
    const chars = cell.getChars();
    const width = cell.getWidth();
    evidence += width === 1 && chars === '' ? '.' : width === 1 && chars === ' ' ? ' ' : `${width}:${chars.length}:${chars}`;
  }
  return evidence;
}

// For painting, an unused cell and a written space are the same blank.
function glyphEvidence(line: IBufferLine, scratch: IBufferCell, first: number, last: number): string {
  const evidence = rowEvidence(line, scratch, first, last).slice(1);
  return evidence === '.' ? ' ' : evidence;
}

export function captureCells(anchors: Anchors, first: Point, last: Point, withText: boolean): Map<number, Row> {
  const term = anchors.term;
  const buffer = term.buffer.active;
  const scratch = buffer.getNullCell();
  const rows = new Map<number, Row>();
  for (let row = first.row; row <= last.row; row++) {
    const line = buffer.getLine(row);
    if (line === undefined) { continue; }
    let lo = row === first.row ? first.col : 0;
    let hi = row === last.row ? last.col : term.cols - 1;
    if (lo > 0 && line.getCell(lo, scratch)?.getWidth() === 0) { lo--; }
    hi += Math.max(0, (line.getCell(hi, scratch)?.getWidth() ?? 1) - 1);
    const glyphs: Glyph[] = [];
    for (let col = lo; col <= hi;) {
      const width = line.getCell(col, scratch)?.getWidth() ?? 0;
      if (width === 0) { col++; continue; }
      glyphs.push({ col, width, evidence: glyphEvidence(line, scratch, col, col + width - 1), changed: false });
      col += width;
    }
    const text = withText ? line.translateToString(true, lo, hi + 1).replace(/\u00a0/g, ' ') : '';
    const keyCells = withText ? anchors.cells(row, row, lo, hi + 1) : [];
    rows.set(row, { first: lo, last: hi, glyphs, wrapped: line.isWrapped, text, key: keyCells.map(cell => cell.ch).join(''), col: keyCells[0]?.col ?? -1 });
  }
  return rows;
}

// The caller proves location; here each glyph proves its own complete footprint.
export function proveCells(anchors: Anchors, rows: Map<number, Row>, locate: (old: number) => number | undefined): Run[] {
  const buffer = anchors.term.buffer.active;
  const scratch = buffer.getNullCell();
  const runs: Run[] = [];
  for (const [old, saved] of rows) {
    const row = locate(old);
    if (row === undefined) { continue; }
    const line = buffer.getLine(row);
    if (line === undefined) { continue; }
    for (const glyph of saved.glyphs) {
      const { col, width, evidence } = glyph;
      const last = col + width - 1;
      if (last >= anchors.term.cols) { glyph.changed = true; continue; }
      glyph.changed = glyphEvidence(line, scratch, col, last) !== evidence;
      if (glyph.changed) { continue; }
      const previous = runs[runs.length - 1];
      if (previous?.row === row && previous.last + 1 === col) { previous.last = last; }
      else { runs.push({ row, first: col, last }); }
    }
  }
  return runs.sort((a, b) => a.row - b.row || a.first - b.first);
}

// The saved rows are the one record of the marked text: Copy reads the selected ones, and each changed frame finds all of them on
// the screen the way reading finds its list, so paint never depends on cells keeping anything but their text.
export class AlternateSelection {
  // The whole screen as marked, plus rows added by a handle drag, so neighbours prove where the selected rows are.
  private record: Map<number, Row>;
  // Screen row of each saved row, and the one shift the selected rows share when there is one.
  private rows: Map<number, number>;
  private offset: number | null = 0;
  private selected: Map<number, Row>;
  runs: Run[] = [];
  complete = false;

  constructor(private readonly anchors: Anchors, private start: Point, private end: Point, public revision: number, private text: string) {
    this.selected = captureCells(anchors, start, end, true);
    this.record = captureCells(anchors, { row: 0, col: 0 }, { row: anchors.term.rows - 1, col: anchors.term.cols - 1 }, true);
    this.rows = new Map([...this.record.keys()].map(id => [id, id]));
    this.paint();
  }

  // Return how many rows the marked text moved, or null when it has no single proven position.
  advance(revision: number): number | null {
    this.revision = revision;
    const before = this.offset;
    this.rows = this.locate();
    const shifts = new Set([...this.selected.keys()].filter(id => this.rows.has(id)).map(id => id - this.rows.get(id)!));
    this.offset = shifts.size === 1 ? [...shifts][0] : null;
    this.paint();
    return before === null || this.offset === null ? null : before - this.offset;
  }

  // A row found by its own text with at least one ordered neighbour keeps that place. Any other row takes the place its found
  // neighbours give it, as reading marks a neighbour stuck to a found sentence: a row without letters is stuck when only rows
  // without letters lie between; a changed row is placed only when stuck to found rows on both sides. Otherwise a row stays only
  // while all its saved text is under it; a row without letters has no text to hold it and never stays alone.
  private locate(): Map<number, number> {
    const term = this.anchors.term;
    const ids = [...this.record.keys()];
    const items = ids.filter(id => this.record.get(id)!.key !== '');
    const find = markLocator(this.anchors.cells(0, term.rows - 1), items.map(id => this.record.get(id)!));
    const found = new Map<number, number>();
    for (let i = 0; i < items.length; i++) {
      if (found.has(items[i])) { continue; }
      const group = [...find(i) ?? []].filter(([index, cells]) => cells[0].row === cells[cells.length - 1].row && cells[0].col === this.record.get(items[index])!.col);
      if (group.length < 2) { continue; }
      for (const [index, cells] of group) { found.set(items[index], cells[0].row); }
    }
    const [before, after] = [ids, [...ids].reverse()].map(order => {
      const near = new Map<number, { shift: number; reach: boolean; stuck: boolean }>();
      let shift: number | undefined;
      let stuck = false;
      for (const id of order) {
        const row = found.get(id);
        const saved = this.record.get(id)!;
        if (row !== undefined) { shift = id - row; stuck = true; continue; }
        if (shift === undefined) { continue; }
        const reach = stuck;
        stuck &&= saved.key === '' && this.anchors.cells(id - shift, id - shift, saved.first, saved.last + 1).length === 0;
        near.set(id, { shift, reach, stuck });
      }
      return near;
    });
    const rows = new Map<number, number>(found);
    for (const id of ids) {
      if (found.has(id)) { continue; }
      const b = before.get(id);
      const a = after.get(id);
      const old = this.rows.get(id);
      const prior = old === undefined ? undefined : id - old;
      const shift = b?.shift ?? a?.shift ?? prior;
      if (shift === undefined || (b !== undefined && a !== undefined && b.shift !== a.shift)) { continue; }
      const saved = new Map([[id, this.record.get(id)!]]);
      const runs = proveCells(this.anchors, saved, () => id - shift);
      const proven = b?.stuck === true || a?.stuck === true || (b?.reach === true && a?.reach === true);
      const row = saved.get(id)!;
      if (runs.length > 0 && (proven || (row.key !== '' && row.glyphs.every(glyph => !glyph.changed)))) { rows.set(id, id - shift); }
    }
    return rows;
  }

  private paint(): void {
    this.runs = proveCells(this.anchors, this.selected, id => this.rows.get(id));
    const offset = this.offset;
    const buffer = this.anchors.term.buffer.active;
    this.complete = offset !== null && this.selected.get(this.start.row)?.first === this.start.col && this.selected.get(this.end.row)?.last === this.end.col && this.runs.length === this.selected.size && this.runs.every((run) => {
      const row = this.selected.get(run.row + offset);
      return row !== undefined && row.first === run.first && row.last === run.last && buffer.getLine(run.row)?.isWrapped === row.wrapped;
    });
  }

  project(handle: Handle | null, point: Point | null): [Point | null, Point | null] {
    const offset = this.offset;
    if (offset === null) { return [null, null]; }
    const changed = point === null ? null : { row: point.row + offset, col: point.col };
    let first = handle === 'start' && changed !== null ? changed : this.start;
    let last = handle === 'end' && changed !== null ? changed : this.end;
    if (first.row > last.row || (first.row === last.row && first.col > last.col)) { [first, last] = [last, first]; }
    const term = this.anchors.term;
    const a = first.row - offset;
    const z = last.row - offset;
    if (a >= term.rows || z < 0) { return [null, null]; }
    return [{ row: Math.max(a, 0), col: a < 0 ? 0 : first.col }, { row: Math.min(z, term.rows - 1), col: z >= term.rows ? term.cols - 1 : last.col }];
  }

  allows(handle: Handle, point: Point): boolean {
    const offset = this.offset;
    if (offset === null) { return false; }
    const term = this.anchors.term;
    const edge = this[handle];
    const old = edge.row - offset;
    // A row found where the marked text did not move with it, such as a fixed footer, is not contiguous with it.
    const [low, high] = old < point.row ? [old, point.row] : [point.row, old];
    if ([...this.rows].some(([id, row]) => row >= low && row <= high && id - row !== offset)) { return false; }
    if (this.complete) { return true; }
    if (!this.runs.some(run => run.row === old && run.first <= edge.col && run.last >= edge.col)) { return false; }
    const saved = this.selected.get(edge.row);
    if (saved === undefined || this.anchors.term.buffer.active.getLine(old)?.isWrapped !== saved.wrapped) { return false; }
    const opposite = handle === 'start' ? this.end : this.start;
    // Keep at most as many rows as native local history.
    return Math.abs(point.row + offset - opposite.row) + 1 <= Math.max(term.rows, term.options.scrollback ?? term.rows);
  }

  extend(handle: Handle, point: Point, first: Point, last: Point, liveText: string | null): void {
    const offset = this.offset;
    if (offset === null) { return; }
    const changed = { row: point.row + offset, col: point.col };
    let start = handle === 'start' ? changed : this.start;
    let end = handle === 'end' ? changed : this.end;
    if (start.row > end.row || (start.row === end.row && start.col > end.col)) { [start, end] = [end, start]; }
    const term = this.anchors.term;
    const visibleStart = first.row + offset;
    const visibleEnd = last.row + offset;
    const live = captureCells(this.anchors, first, last, true);
    const selected = new Map<number, Row>();
    // Rows taken from the screen in this call: they are where they were read. Every other row keeps the place it was proven at.
    const fresh = new Set<number>();
    let text = '';
    for (let id = start.row; id <= end.row; id++) {
      const lo = id === start.row ? start.col : 0;
      const hi = id === end.row ? end.col : term.cols - 1;
      const saved = this.selected.get(id);
      const unchanged = saved !== undefined && lo === (id === this.start.row ? this.start.col : 0) && hi === (id === this.end.row ? this.end.col : term.cols - 1);
      const candidate = live.get(id - offset);
      if (!unchanged && (id < visibleStart || id > visibleEnd || candidate === undefined || (saved !== undefined && (candidate.wrapped !== saved.wrapped || saved.glyphs.some(glyph => glyph.changed && glyph.col + glyph.width - 1 >= lo && glyph.col <= hi))))) { return; }
      const row = unchanged ? saved : candidate;
      if (row === undefined) { return; }
      if (!unchanged) { fresh.add(id); }
      selected.set(id, row);
      if (id !== start.row && !row.wrapped) { text += '\n'; }
      text += row.text;
    }
    this.selected = selected;
    this.start = start;
    this.end = end;
    this.text = liveText !== null && visibleStart === start.row && visibleEnd === end.row ? liveText : text;
    for (const [row, value] of live) {
      if (!this.record.has(row + offset)) {
        this.record.set(row + offset, value);
        fresh.add(row + offset);
      }
    }
    this.record = new Map([...this.record].sort((a, b) => a[0] - b[0]));
    const rows = new Map<number, number>();
    for (const id of this.record.keys()) {
      const row = fresh.has(id) ? id - offset : this.rows.get(id);
      if (row !== undefined) { rows.set(id, row); }
    }
    this.rows = rows;
    this.paint();
  }

  copy(): string {
    return this.text;
  }
}
