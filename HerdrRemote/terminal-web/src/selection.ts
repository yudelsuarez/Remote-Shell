// Long press selects a word, as in Termux, Termius and ConnectBot; dragging before release extends the selection.
// Use xterm.js selection rendering and page-owned handles on both platforms. The native edit menu uses UIEditMenuInteraction
// on iOS and floating ActionMode on Android; deps.menu sends its position and capabilities, and act receives the chosen action.
// xterm.js has no touch selection: its mouse-based selection cannot run because page handlers suppress synthesized mouse events.
//
// follow runs during the shared repaint to keep selection attached through output, scrolling, trimming, reflow and redraws.
// xterm.js clears selection when row counts change and retains stale columns after reflow, so both endpoints must be restored.
// A tap elsewhere, a Copy, or a buffer replacement ends selection.
//
// On release, anchor.ts tracks a chain of spans: the nearest text row above, the first 64 characters, the last 64, and the nearest
// text row below. Cell tags retain identity through zoom, rotation, keyboard changes and redraws. Hide rewritten endpoints until
// proven again; never jump to another copy of the text. Copy remains available from the exact text marked by the user.
import type { Terminal } from '@xterm/xterm';
import { Anchors, type CellTags, type Holder, type Point, type Span } from './anchor';
import { AlternateSelection, captureCells, proveCells, rowEvidence, type Run } from './alternate-selection';
import { Magnifier } from './magnifier';

export type { Point } from './anchor';

// The native menu's capabilities and rectangle in page CSS pixels.
export type MenuState = { id: number; text: boolean; readable: boolean; image: 'none' | 'open' | 'reload'; links: string[]; x: number; y: number; width: number; height: number } | null;

export type MenuAction = 'read' | 'readfrom' | 'copy' | 'paste' | 'all' | 'image' | 'reloadimage' | 'clear' | `openlink:${number}` | `sharelink:${number}`;

export type SelectionDeps = {
  term: Terminal;
  anchors: Anchors;
  revision: () => number;
  // Map page coordinates to a cell with viewport-relative rows; return null outside the grid.
  cellAt: (clientX: number, clientY: number) => { row: number; col: number } | null;
  visibleRows: () => { first: number; last: number; count: number };
  // Return the visible paragraph's first and last buffer cells, using the reader's block rules; otherwise null.
  paragraphAt: (point: Point) => [Point, Point] | null;
  copy: (text: string) => void;
  paste: () => void;
  // Read only between the selection's first and last spans.
  read: (head: Span, tail: Span) => void;
  // Read onward from the selection's first cell.
  readFrom: (head: Span) => void;
  context: (point: Point) => { readable: boolean; image: 'none' | 'open' | 'reload'; id?: number };
  action: (action: 'image' | 'reloadimage', point: Point, image?: number) => void;
  // Notify C# when a hold starts selection or opens the menu, for haptic feedback.
  started: () => void;
  // Open or share a web link the selection touches, read again from the screen when chosen.
  openLink: (url: string, share: boolean) => void;
  // Send menu state only when it changes.
  menu: (state: MenuState) => void;
};

// Handle hit radius; the knob's visual size is set separately below.
const HANDLE_HIT_PX = 28;
// Keep at most 64 characters at each selection endpoint.
const SPAN_CHARS = 64;
const KNOB_PX = 18;
// At most three links in one menu: more would push Read and Copy out of the phone's edit menu.
const LINK_LIMIT = 3;
// The longest link read past the screen's edges: 2,048 characters (browsers and servers commonly stop near 2,000), each up to two
// cells wide.
const LINK_CELLS = 2048 * 2;
const NO_LINKS: string[] = [];
type Edge = { row: number; col: number; evidence: string | null };
// A web link runs while its characters can be part of an address (RFC 3986 characters, plus letters, their combining marks and
// digits of any script); a space, an ellipsis, a box border or other punctuation ends it.
const LINK_PATTERN = /https?:\/\/[A-Za-z0-9\-._~:/?#[\]@!$&'()*+,;=%\p{L}\p{M}\p{N}]+/gu;

export class Selection {
  private start: Point | null = null;
  private end: Point | null = null;
  // A hold on a blank cell opens a Paste-only menu at this page coordinate.
  private at: { x: number; y: number } | null = null;
  private dragging: 'start' | 'end' | null = null;
  private handleDrag = false;
  private edgeTimer = 0;
  private edgeTouch: { x: number; y: number } | null = null;
  // Track the above/head/tail/below span chain for reading. Hide rewritten endpoints until they are proven again.
  private head: Span | null = null;
  private tail: Span | null = null;
  private chain: Span[] = [];
  private holder: Holder = { band: null };
  private coverage: CellTags | null = null;
  private coveredRevision = -1;
  private coverageProven = false;
  private edges: { cols: number; start: Edge; end: Edge } | null = null;
  private exact: string | null = null;
  private kept: AlternateSelection | null = null;
  private preview: { point: Point; first: Point; last: Point; evidence: string | null } | null = null;
  private normal: { rows: ReturnType<typeof captureCells>; first: Point; last: Point; cols: number } | null = null;
  private runs: Run[] | null = null;
  private runLayer: HTMLElement | null = null;
  private drawnRuns: Run[] | null = null;
  private runGrid = '';
  private runEnds: [Point | null, Point | null] = [null, null];
  private restoreRenderer: (() => void) | null = null;
  private savedText = '';
  private markedRevision = -1;
  private lost = false;
  private readonly handles: Record<'start' | 'end', HTMLElement>;
  private readonly magnifier: Magnifier;
  // Hide the menu during scrolling or pinching; retain the last reported state to avoid duplicate messages.
  private moving = false;
  private menuSent = 'null';
  private menuId = 0;
  private menuStart: Point | null = null;
  private menuEnd: Point | null = null;
  private menuAt: { x: number; y: number } | null = null;
  private menuText = false;
  private menuReadable = false;
  private menuImage = 'none';
  private menuLinks: string[] = NO_LINKS;
  // The web links the selection touches, found when the selection is made or changed by hand (never per output frame, as the
  // selection then follows its text); an Open checks its link is still on the screen.
  private links: string[] = NO_LINKS;
  private capability: { readable: boolean; image: 'none' | 'open' | 'reload'; id?: number } = { readable: false, image: 'none' };

  constructor(private readonly deps: SelectionDeps) {
    this.handles = { start: newHandle(), end: newHandle() };
    this.magnifier = new Magnifier(deps.term);
  }

  setTheme(accent: string): void {
    this.magnifier.setTheme(accent);
    for (const handle of Object.values(this.handles)) {
      for (const part of Array.from(handle.children)) {
        (part as HTMLElement).style.background = accent;
      }
    }
  }

  // Hide the menu during movement; restore it at the selection when movement ends.
  setMoving(moving: boolean): void {
    this.moving = moving;
    this.place();
  }

  get active(): boolean {
    return this.start !== null || this.at !== null || this.kept !== null || this.savedText !== '';
  }

  blankAt(clientX: number, clientY: number): boolean | null {
    const point = this.pointAt(clientX, clientY);
    return point === null ? null : this.blank(point.row, point.col);
  }

  // Select the word under a hold, or show only the menu on a blank cell. Dragging extends the endpoint until release.
  begin(clientX: number, clientY: number): void {
    const point = this.pointAt(clientX, clientY);
    const link = point === null ? null : this.linkAt(point);
    const word: [Point, Point] | null = link !== null ? [link.first, link.last] : point === null ? null : this.wordAt(point);
    this.deps.started();
    if (word === null) {
      this.start = null;
      this.end = null;
      this.at = { x: clientX, y: clientY };
    } else {
      [this.start, this.end] = word;
      this.at = null;
    }
    this.dragging = 'end';
    this.show(true);
    if (word !== null) { this.magnifier.aim(clientX, clientY, this.handles.end); }
  }

  // Double tap uses the same editable range and menu as a hold.
  beginParagraph(clientX: number, clientY: number): void {
    const point = this.pointAt(clientX, clientY);
    this.pick(point === null ? null : this.deps.paragraphAt(point), clientX, clientY);
  }

  // A tap on a web link selects the whole link and shows its menu (Open link, Copy, Share); false when no link is there.
  beginLink(clientX: number, clientY: number): boolean {
    const point = this.pointAt(clientX, clientY);
    const found = point === null ? null : this.linkAt(point);
    if (found === null) { return false; }
    this.pick([found.first, found.last], clientX, clientY);
    return true;
  }

  // Select a whole range at once (paragraph or link) with the same handles and menu as a hold; no range opens only the menu.
  private pick(range: [Point, Point] | null, clientX: number, clientY: number): void {
    if (range !== null && this.deps.anchors.held()) { return; }
    this.kept = null;
    this.savedText = '';
    this.preview = null;
    this.deps.started();
    [this.start, this.end] = range ?? [null, null];
    this.at = range === null ? { x: clientX, y: clientY } : null;
    this.dragging = 'end';
    this.lost = false;
    this.show(true);
    this.release();
  }

  // Touching a handle starts a drag. Elsewhere, clear selection only if the touch ends as a tap; scrolling or pinching preserves it.
  touchStart(clientX: number, clientY: number): 'handle' | 'outside' {
    for (const which of ['end', 'start'] as const) {
      const handle = this.handles[which];
      const box = handle.getBoundingClientRect();
      if (handle.style.display !== 'none'
        && Math.hypot(clientX - (box.left + box.width / 2), clientY - (box.bottom - KNOB_PX / 2)) <= HANDLE_HIT_PX) {
        this.dragging = which;
        this.handleDrag = true;
        this.place();
        // The lens opens on the end being taken, at the middle of its row.
        this.magnifier.aim(box.left + box.width / 2, box.top + (box.height - KNOB_PX) / 2, handle);
        return 'handle';
      }
    }
    return 'outside';
  }

  // Move the active endpoint while dragging a handle or the initial long press. Return whether selection consumes the move.
  move(clientX: number, clientY: number, scroll = false): boolean {
    if (this.dragging === null) {
      return false;
    }
    if (this.kept === null && (this.start === null || this.end === null)) {
      return true;
    }
    if (this.kept !== null && (this.deps.anchors.held() || this.deps.revision() !== this.kept.revision)) { this.follow(); }
    if (this.dragging === null || this.lost || (this.kept === null && this.runs !== null)) { this.stopEdgeScroll(); return true; }
    // Aim half a cell above the finger, which sits below the row under the handle knob.
    const term = this.deps.term;
    const box = this.screen().getBoundingClientRect();
    const cellHeight = box.height / term.rows;
    const visible = this.deps.visibleRows();
    if (visible.count === 0) { this.stopEdgeScroll(); return true; }
    const first = box.top + (visible.first + 0.5) * cellHeight;
    const last = box.top + (visible.last + 0.5) * cellHeight;
    const y = Math.max(first, Math.min(last, clientY - cellHeight / 2));
    const buffer = term.buffer.active;
    const direction = clientY <= first + cellHeight / 2 ? -1 : clientY >= last ? 1 : 0;
    const limit = direction < 0 ? 0 : buffer.baseY;
    const canScroll = this.handleDrag && buffer.type === 'normal' && direction !== 0 && buffer.viewportY !== limit;
    if (scroll && !canScroll) { this.stopEdgeScroll(); return true; }
    if (scroll) { term.scrollLines(direction); }
    const point = this.pointAt(clientX, y, true);
    this.magnifier.aim(clientX, y, this.handles[this.dragging]);
    if (point !== null) {
      if (this.kept === null) {
        // History trimmed since the last drawing moved the terminal's own selection; the kept end follows it before the new point is set.
        this.shift();
        this[this.dragging] = point;
        this.show(true);
      } else if (this.kept.allows(this.dragging, point)) {
        const [first, last] = this.kept.project(this.dragging, point);
        if (first !== null && last !== null) {
          this.preview = { point, first, last, evidence: this.handleDrag ? this.rangeEvidence(first, last) : null };
          [this.start, this.end] = [first, last];
          this.show(!this.handleDrag);
          if (!this.handleDrag) { this.preview = null; }
        }
      } else if (this.preview !== null) {
        this.preview = null;
        [this.start, this.end] = this.kept.project(null, null);
        this.show();
      }
    }
    if (!canScroll || buffer.viewportY === limit) {
      this.stopEdgeScroll();
    } else {
      this.edgeTouch = { x: clientX, y: clientY };
      if (this.edgeTimer === 0) {
        this.edgeTimer = window.setTimeout(() => {
          this.edgeTimer = 0;
          const touch = this.edgeTouch;
          if (touch !== null) { this.move(touch.x, touch.y, true); }
        }, 2000 / visible.count); // Traverse one visible page in two seconds, one line at a time.
      }
    }
    return true;
  }

  stopEdgeScroll(): void {
    if (this.edgeTimer === 0 && this.edgeTouch === null) { return; }
    window.clearTimeout(this.edgeTimer);
    this.edgeTimer = 0;
    this.edgeTouch = null;
  }

  // Release the drag and show the menu. Return whether selection consumes the release.
  release(commit = true): boolean {
    if (this.dragging === null) {
      return false;
    }
    this.stopEdgeScroll();
    this.magnifier.hide();
    this.handleDrag = false;
    if (!commit && this.at !== null) { this.clear(); return true; }
    if (this.kept !== null) {
      if (this.deps.anchors.held() || this.deps.revision() !== this.kept.revision) { this.follow(); }
      if (commit && !this.lost && this.dragging !== null && this.preview?.evidence != null) { this.show(true); }
      this.preview = null;
      this.dragging = null;
      [this.start, this.end] = this.kept.project(null, null);
      if (!this.lost && this.kept.complete && this.start !== null && this.end !== null) {
        this.capability = this.deps.context(this.start);
        this.links = this.linksIn(this.start, this.end);
      }
      this.show();
      return true;
    }
    this.dragging = null;
    if (this.savedText !== '' && (this.lost || this.runs !== null)) { this.follow(); return true; }
    if (this.savedText !== '' && !this.settle()) { this.hide(); return true; }
    this.remember();
    const [first] = this.ordered();
    const point = first ?? (this.at === null ? null : this.pointAt(this.at.x, this.at.y));
    this.capability = point === null ? { readable: false, image: 'none' } : this.deps.context(point);
    const [, last] = this.ordered();
    this.links = first === null || last === null ? NO_LINKS : this.linksIn(first, last);
    this.place();
    return true;
  }

  // Actions re-read the live range; an obsolete or hidden native context cannot act.
  act(action: MenuAction, id?: number): void {
    const copy = action === 'copy' && id === this.menuId && this.menuText ? this.kept?.copy() ?? this.savedText : '';
    this.follow();
    if (copy !== '' && (this.kept?.copy() ?? this.savedText) === copy) {
      this.deps.copy(copy);
      this.clear();
      return;
    }
    if (id === undefined || id !== this.menuId || this.menuSent === 'null') {
      return;
    }
    const term = this.deps.term;
    if (action === 'all') {
      if (this.deps.anchors.held()) { return; }
      this.kept = null;
      const top = term.buffer.active.viewportY;
      [this.start, this.end] = [{ col: 0, row: top }, { col: term.cols - 1, row: top + term.rows - 1 }];
      this.at = null;
      this.lost = false;
      this.capability = this.deps.context(this.start);
      this.links = this.linksIn(this.start, this.end);
      this.show(true);
      if (this.kept === null) { this.remember(); }
      this.place();
      return;
    }
    if (action === 'clear') { this.clear(); return; }
    if (this.lost || (this.kept === null && this.runs !== null)) { return; }
    if (this.kept !== null) {
      if (action !== 'paste' && !this.kept.complete) { return; }
      if (action === 'read' || action === 'readfrom') {
        this.kept = null;
        this.remember();
      }
    }
    const text = term.getSelection();
    const [first, last] = this.ordered();
    if ((action.startsWith('openlink:') || action.startsWith('sharelink:')) && first !== null && last !== null) {
      // The menu's link opens only while the screen still shows it, so a link the program has since rewritten is never opened.
      const url = this.menuLinks[Number(action.slice(action.indexOf(':') + 1))];
      if (url !== undefined && this.linksIn(first, last).includes(url)) { this.deps.openLink(url, action.startsWith('sharelink:')); }
    } else if (action === 'read' && text.trim() !== '' && this.head !== null && this.tail !== null) {
      this.uncover();
      this.deps.read(this.head, this.tail);
    } else if (action === 'paste') {
      this.deps.paste();
    } else if (action === 'readfrom' || action === 'image' || action === 'reloadimage') {
      const point = first ?? (this.at === null ? null : this.pointAt(this.at.x, this.at.y));
      if (point !== null) {
        const current = this.deps.context(point);
        if (action === 'readfrom') {
          if (current.readable && text.trim() !== '' && this.head !== null) { this.uncover(); this.deps.readFrom(this.head); }
        } else if (current.id === this.capability.id && current.image === this.capability.image && current.image !== 'none') {
          this.deps.action(action, point, current.id);
        }
      }
    }
    this.clear();
  }

  clear(): void {
    this.stopEdgeScroll();
    this.magnifier.hide();
    this.handleDrag = false;
    this.start = null;
    this.end = null;
    this.at = null;
    this.dragging = null;
    this.kept = null;
    this.preview = null;
    this.savedText = '';
    this.markedRevision = -1;
    this.forget();
    this.show();
  }

  // Restore selection, handles and menu from the head and tail cell tags after each screen change. Tags survive reflow, scrolling,
  // trimming and row moves. If overwritten, resolve spans against a neighbor proven in this pass or measured screen movement.
  // Hide unproven endpoints, never jump to duplicate text, and clear selection when its endpoints leave normal-buffer scrollback.
  follow(): void {
    if (this.kept !== null) {
      if (!this.deps.anchors.alternate) { this.clear(); return; }
      if (this.deps.anchors.held()) { this.hide(); return; }
      const revision = this.deps.revision();
      if (revision !== this.kept.revision) {
        const proof = this.kept.advance(revision);
        if (proof === null) { this.preview = null; }
        this.lost = false;
        if (typeof proof === 'number' && this.dragging !== null && this.preview !== null) {
          const { point, first, last, evidence } = this.preview;
          const moved = { row: point.row + proof, col: point.col };
          const [near, far] = this.kept.project(this.dragging, moved);
          const same = near !== null && far !== null && near.row === first.row + proof && far.row === last.row + proof && near.col === first.col && far.col === last.col;
          this.preview = same && evidence !== null && this.kept.allows(this.dragging, moved) && this.rangeEvidence(near, far) === evidence ? { point: moved, first: near, last: far, evidence } : null;
        }
        [this.start, this.end] = this.kept.project(this.dragging, this.preview?.point ?? null);
        this.show();
        return;
      }
      if (this.lost) { this.lost = false; this.show(); return; }
      this.place();
      return;
    }
    // While the finger is down the terminal's own selection holds the place; nothing is proven or hidden until the release.
    if (this.dragging !== null) { this.place(); return; }
    if (this.savedText !== '' && this.head === null && (this.deps.anchors.held() || this.deps.revision() !== this.markedRevision)) { this.hide(); return; }
    if (this.head !== null && this.tail !== null && this.dragging === null && this.start !== null && this.end !== null) {
      const anchors = this.deps.anchors;
      const revision = this.deps.revision();
      if (anchors.held()) { this.hide(); return; }
      if (this.runs !== null && revision === this.coveredRevision) { this.lost = false; this.place(); return; }
      let first = this.head.status === 'found' ? anchors.quick(this.head) : null;
      let last = this.tail.status === 'found' ? anchors.quick(this.tail) : null;
      if (first === null || last === null) {
        // Resolve overwritten tags in this drawing frame, not later.
        anchors.resolve(this.chain, this.holder, this.head);
        first = this.head.status === 'found' ? this.head.loc : null;
        last = this.tail.status === 'found' ? this.tail.loc : null;
      }
      const term = this.deps.term;
      if (first === null || last === null) {
        this.followCells(revision, first?.first, last?.last);
        return;
      }
      const near = first.first;
      const far = { col: last.last.col + last.lastWidth - 1, row: last.last.row };
      const edges = this.edges;
      const start = edges === null ? near : { col: near.col + edges.start.col, row: near.row + edges.start.row };
      const end = edges === null ? far : { col: far.col + edges.end.col, row: far.row + edges.end.row };
      const moved = this.start.row !== start.row || this.start.col !== start.col || this.end.row !== end.row || this.end.col !== end.col;
      if (this.coverage !== null && (moved || revision !== this.coveredRevision)) {
        if (anchors.held()) { this.hide(); return; }
        const changed = revision !== this.coveredRevision;
        this.coveredRevision = revision;
        const cells = anchors.cellsOfLoc({ first: near, last: last.last, lastWidth: last.lastWidth }, 0, term.cols, true);
        const edgesProven = edges === null || (edges.cols === term.cols && start.col >= 0 && start.col < term.cols && end.col >= 0 && end.col < term.cols && (!after(near, start) || (edges.start.evidence !== null && this.rangeEvidence(start, near) === edges.start.evidence)) && (!after(end, far) || (edges.end.evidence !== null && this.rangeEvidence(far, end) === edges.end.evidence)));
        this.coverageProven = edgesProven && anchors.covered(this.coverage, cells);
        if (!this.coverageProven && edgesProven && changed && this.exact !== null && this.rangeEvidence(start, end) === this.exact) {
          const replacement = anchors.cover(cells, this.coverage);
          if (replacement.valid) {
            this.coverage = replacement;
            this.normal = { rows: captureCells(anchors, start, end, false), first: near, last: last.last, cols: term.cols };
            this.coverageProven = true;
          }
        }
      }
      if (this.coverage !== null && !this.coverageProven) { this.followCells(revision, near, last.last); return; }
      const wasLost = this.lost || this.runs !== null;
      this.lost = false;
      this.runs = null;
      this.markedRevision = revision;
      [this.start, this.end] = [start, end];
      const drawn = term.getSelectionPosition();
      if (wasLost || moved || drawn === undefined || drawn.start.x !== start.col || drawn.start.y !== start.row || drawn.end.x !== end.col + 1 || drawn.end.y !== end.row) {
        this.show();
        return;
      }
    }
    this.place();
  }

  private followCells(revision: number, first?: Point, last?: Point): void {
    const { anchors, term } = this.deps;
    const normal = this.normal;
    this.coveredRevision = revision;
    this.coverageProven = false;
    this.lost = false;
    this.runs = [];
    if (normal !== null && this.coverage !== null && normal.cols === term.cols) {
      const points = [[first, normal.first], [last, normal.last]] as const;
      const shifts = new Set(points.flatMap(([point, old]) => point?.col === old.col ? [point.row - old.row] : []));
      const shift = shifts.size === 1 ? [...shifts][0] : undefined;
      const tagged = anchors.selectionRows(this.coverage);
      this.runs = proveCells(anchors, normal.rows, row => tagged.has(row) ? tagged.get(row) : shift === undefined ? undefined : row + shift);
    }
    if (term.hasSelection()) { term.clearSelection(); }
    this.place();
  }

  // Marking ends at the release: take the place from the terminal's own selection, which moved with trimmed history, and the
  // text it shows at that instant. False when the terminal no longer holds the selection.
  private settle(): boolean {
    if (!this.shift()) { return false; }
    this.savedText = this.deps.term.getSelection();
    this.markedRevision = this.deps.revision();
    return true;
  }

  // Move both ends by the rows the terminal's own selection moved with trimmed history. False when the terminal no longer holds it.
  private shift(): boolean {
    const drawn = this.deps.term.getSelectionPosition();
    const [first] = this.ordered();
    if (drawn === undefined || first === null || this.start === null || this.end === null) { return false; }
    const moved = drawn.start.y - first.row;
    this.start = { col: this.start.col, row: this.start.row + moved };
    this.end = { col: this.end.col, row: this.end.row + moved };
    return true;
  }

  // Capture endpoint spans on release, each holding at most 64 characters. Track intervening cells by tags, not copied text.
  private remember(): void {
    this.forget();
    const [first, last] = this.ordered();
    if (first === null || last === null) { return; }
    const anchors = this.deps.anchors;
    const term = this.deps.term;
    const cells = anchors.cells(first.row, last.row)
      .filter((c) => (c.row > first.row || c.col >= first.col) && (c.row < last.row || c.col <= last.col));
    if (cells.length === 0) { return; }
    let headEnd = 0;
    let chars = 0;
    while (headEnd < cells.length - 1 && chars + cells[headEnd].ch.length < SPAN_CHARS) { chars += cells[headEnd].ch.length; headEnd++; }
    let tailStart = cells.length - 1;
    chars = cells[tailStart].ch.length;
    while (tailStart > headEnd + 1 && chars + cells[tailStart - 1].ch.length <= SPAN_CHARS) { tailStart--; chars += cells[tailStart].ch.length; }
    const point = (i: number): Point => ({ row: cells[i].row, col: cells[i].col });
    const near = point(0);
    const far = point(cells.length - 1);
    far.col += cells[cells.length - 1].width - 1;
    const end = after(far, last) ? far : last;
    this.exact = this.rangeEvidence(first, end);
    this.normal = { rows: captureCells(anchors, first, end, false), first: near, last: point(cells.length - 1), cols: term.cols };
    if (after(near, first) || after(end, far)) {
      this.edges = { cols: term.cols, start: { row: first.row - near.row, col: first.col - near.col, evidence: after(near, first) ? this.rangeEvidence(first, near) : null }, end: { row: end.row - far.row, col: end.col - far.col, evidence: after(end, far) ? this.rangeEvidence(far, end) : null } };
    }
    const above = this.witness(first.row, -1);
    this.head = anchors.make(point(0), point(headEnd), 0, term.cols, above);
    this.tail = tailStart > headEnd ? anchors.make(point(tailStart), point(cells.length - 1), 0, term.cols, this.head) : this.head;
    const below = this.witness(last.row, 1, this.tail);
    this.chain = [above, this.head, this.tail === this.head ? null : this.tail, below].filter((span): span is Span => span !== null);
    this.holder = { band: null };
    this.lost = false;
    if (this.head !== null) { anchors.resolve(this.chain, this.holder, this.head); }
    this.coverage = this.head?.loc !== null && this.head?.loc !== undefined && this.tail?.loc !== null && this.tail?.loc !== undefined
      ? anchors.cover(anchors.cellsOfLoc({ first: this.head.loc.first, last: this.tail.loc.last, lastWidth: this.tail.loc.lastWidth }, 0, term.cols, true)) : null;
    this.coveredRevision = -1;
    this.follow();
  }

  private rangeEvidence(first: Point, last: Point): string | null {
    const term = this.deps.term;
    const buffer = term.buffer.active;
    const scratch = buffer.getNullCell();
    let evidence = '';
    for (let row = first.row; row <= last.row; row++) {
      const line = buffer.getLine(row);
      if (line === undefined) { return null; }
      evidence += rowEvidence(line, scratch, row === first.row ? first.col : 0, row === last.row ? last.col : term.cols - 1);
    }
    return evidence;
  }

  // Use the nearest text row above (-1) or below (1) as a witness for resolving adjacent endpoint spans.
  private witness(row: number, direction: -1 | 1, previous: Span | null = null): Span | null {
    const anchors = this.deps.anchors;
    const length = this.deps.term.buffer.active.length;
    for (let y = row + direction, steps = 0; y >= 0 && y < length && steps < 200; y += direction, steps++) {
      const cells = anchors.cells(y, y);
      if (cells.length > 0) {
        return anchors.make({ row: y, col: cells[0].col }, { row: y, col: cells[cells.length - 1].col }, 0, this.deps.term.cols, previous);
      }
    }
    return null;
  }

  private uncover(): void {
    if (this.coverage !== null) { this.deps.anchors.uncover(this.coverage); this.coverage = null; }
  }

  private forget(): void {
    const spans = [...new Set(this.chain)];
    this.deps.anchors.dropAll(spans, this.coverage);
    this.coverage = null;
    this.head = null;
    this.tail = null;
    this.chain = [];
    this.holder = { band: null };
    this.edges = null;
    this.exact = null;
    this.normal = null;
    this.runs = null;
    this.lost = false;
  }

  // Hide unproved live actions and paint without discarding the marked text.
  private hide(): void {
    this.lost = true;
    if (this.deps.term.hasSelection()) { this.deps.term.clearSelection(); }
    this.place();
  }

  // Position live actions at their proved cells and keep Copy available without live geometry.
  place(): void {
    this.magnifier.refresh();
    const screen = this.screen().getBoundingClientRect();
    const term = this.deps.term;
    const cellWidth = screen.width / term.cols;
    const cellHeight = screen.height / term.rows;
    const top = term.buffer.active.viewportY;
    if (this.runs !== null || this.drawnRuns !== null) { this.paintRuns(this.lost ? null : this.runs, top); }
    const [first, last] = this.lost ? [null, null] : this.runs === null ? this.ordered() : this.runEnds;
    const put = (handle: HTMLElement, point: Point | null, after: boolean): void => {
      const row = point === null ? -1 : point.row - top;
      if (point === null || row < 0 || row >= term.rows) {
        handle.style.display = 'none';
        return;
      }
      handle.style.display = 'block';
      handle.style.left = `${screen.left + (point.col + (after ? 1 : 0)) * cellWidth - KNOB_PX / 2}px`;
      handle.style.top = `${screen.top + row * cellHeight}px`;
      handle.style.height = `${cellHeight + KNOB_PX}px`;
    };
    const live = this.kept === null ? this.runs === null : this.kept.complete;
    const text = this.kept !== null || this.savedText !== '';
    put(this.handles.start, first, false);
    put(this.handles.end, last, true);
    const visible = this.dragging === null && !this.moving && text ? this.deps.visibleRows() : null;
    const away = first !== null && last !== null && visible !== null && (last.row < top + visible.first || first.row > top + visible.last);
    let state: MenuState = null;
    if (this.dragging === null && !this.moving && !away && this.at !== null) {
      state = { id: 0, text: false, readable: false, image: this.capability.image, links: NO_LINKS, x: this.at.x - 1, y: this.at.y - 1, width: 2, height: 2 };
    } else if (this.dragging === null && !this.moving && !away && first !== null && last !== null) {
      // For one row, use the selected columns; across multiple rows, use the full screen width.
      const from = Math.max(first.row, top) - top;
      const to = Math.min(last.row, top + term.rows - 1) - top;
      const one = first.row === last.row;
      state = {
        id: 0,
        text,
        readable: live && text && this.capability.readable && first.row >= top && first.row < top + term.rows,
        image: live ? this.capability.image : 'none',
        // Every web link the selection touches is offered whole (Open link, Share), so a paragraph or a rough selection is enough.
        links: live && text ? this.links : NO_LINKS,
        x: screen.left + (one ? first.col : 0) * cellWidth,
        y: screen.top + from * cellHeight,
        width: (one ? last.col + 1 - first.col : term.cols) * cellWidth,
        height: (to - from + 1) * cellHeight,
      };
    } else if (visible !== null && visible.count > 0) {
      state = { id: 0, text: true, readable: false, image: 'none', links: NO_LINKS, x: screen.left, y: screen.top + visible.first * cellHeight, width: cellWidth, height: cellHeight };
    }
    if ((state === null) !== (this.menuSent === 'null') || first?.row !== this.menuStart?.row || first?.col !== this.menuStart?.col || last?.row !== this.menuEnd?.row || last?.col !== this.menuEnd?.col || this.at?.x !== this.menuAt?.x || this.at?.y !== this.menuAt?.y || (state?.text ?? false) !== this.menuText || (state?.readable ?? false) !== this.menuReadable || (state?.image ?? 'none') !== this.menuImage || (state?.links ?? NO_LINKS) !== this.menuLinks) {
      this.menuId++;
      this.menuStart = first;
      this.menuEnd = last;
      this.menuAt = this.at;
      this.menuText = state?.text ?? false;
      this.menuReadable = state?.readable ?? false;
      this.menuImage = state?.image ?? 'none';
      this.menuLinks = state?.links ?? NO_LINKS;
    }
    if (state !== null) { state.id = this.menuId; }
    const shown = JSON.stringify(state === null ? null : { ...state, x: Math.round(state.x), y: Math.round(state.y),
      width: Math.round(state.width), height: Math.round(state.height) });
    if (shown !== this.menuSent) {
      this.menuSent = shown;
      this.deps.menu(JSON.parse(shown) as MenuState);
    }
  }

  private show(mark = false): void {
    const [first, last] = this.ordered();
    const term = this.deps.term;
    if (!this.lost && first !== null && last !== null && (this.kept === null || this.kept.complete)) {
      if (this.drawnRuns !== null) { this.paintRuns(null, term.buffer.active.viewportY); }
      term.select(first.col, first.row, (last.row - first.row) * term.cols + last.col - first.col + 1);
    }
    if (mark && !this.lost && first !== null && last !== null) {
      if (this.kept !== null) {
        if (this.dragging !== null && this.preview !== null) { this.kept.extend(this.dragging, this.preview.point, first, last, this.kept.complete ? term.getSelection() : null); }
      } else {
        const text = term.getSelection();
        this.forget();
        this.kept = this.deps.anchors.alternate && text !== '' ? new AlternateSelection(this.deps.anchors, first, last, this.deps.revision(), text) : null;
        this.savedText = this.kept === null ? text : '';
        this.markedRevision = this.deps.revision();
      }
    }
    if (this.kept !== null) { this.runs = this.kept.complete ? null : this.kept.runs; }
    if ((this.lost || first === null || last === null || this.runs !== null) && term.hasSelection()) { term.clearSelection(); }
    this.place();
  }

  // Paint the proven runs. The whole terminal is never refreshed for them: a moved viewport only moves the overlay, and
  // changed runs re-render just the rows they changed.
  private paintRuns(runs: Run[] | null, top: number): void {
    const term = this.deps.term;
    const grid = runs === null ? '' : `${top}:${term.cols}:${term.rows}`;
    const drawn = this.drawnRuns;
    const same = runs === drawn || (runs !== null && drawn !== null && runs.length === drawn.length && runs.every((run, i) => run.row === drawn[i].row && run.first === drawn[i].first && run.last === drawn[i].last));
    this.drawnRuns = runs;
    if (same && grid === this.runGrid) { return; }
    this.runGrid = grid;
    this.runEnds = [null, null];
    const layer = this.runLayer;
    if (runs === null || runs.length === 0) {
      layer?.remove();
      if (this.restoreRenderer !== null) {
        this.restoreRenderer();
        this.restoreRenderer = null;
        this.refreshRuns(drawn, null, top);
      }
      return;
    }
    const screen = this.screen();
    const overlay = layer ?? document.createElement('div');
    this.runLayer = overlay;
    overlay.className = 'xterm-selection';
    overlay.setAttribute('aria-hidden', 'true');
    overlay.style.inset = '0';
    const fragment = document.createDocumentFragment();
    for (const run of runs) {
      const row = run.row - top;
      if (row < 0 || row >= term.rows) { continue; }
      this.runEnds[0] ??= { row: run.row, col: run.first };
      this.runEnds[1] = { row: run.row, col: run.last };
      const cell = document.createElement('div');
      cell.style.cssText = `left:${run.first * 100 / term.cols}%;width:${(run.last - run.first + 1) * 100 / term.cols}%;top:${row * 100 / term.rows}%;height:${100 / term.rows}%`;
      fragment.appendChild(cell);
    }
    overlay.replaceChildren(fragment);
    if (!overlay.isConnected) { screen.appendChild(overlay); }
    // The renderer already holds these runs by buffer row; the terminal re-renders the rows a moved viewport shows.
    if (same && this.restoreRenderer !== null) { return; }
    const byRow = new Map<number, Run[]>();
    for (const run of runs) {
      const list = byRow.get(run.row);
      if (list === undefined) { byRow.set(run.row, [run]); }
      else { list.push(run); }
    }
    this.restoreRenderer?.();
    // Apply the pinned DOM renderer's selection contrast to exactly the same runs as the background.
    type RowFactory = { _isCellInSelection(x: number, y: number): boolean };
    const factory = (term as unknown as { _core?: { _renderService?: { _renderer?: { value?: { _rowFactory?: RowFactory } } } } })._core?._renderService?._renderer?.value?._rowFactory;
    if (factory !== undefined && typeof factory._isCellInSelection === 'function') {
      const original = factory._isCellInSelection;
      factory._isCellInSelection = (col, row) => byRow.get(row)?.some(run => col >= run.first && col <= run.last) === true;
      this.restoreRenderer = () => { factory._isCellInSelection = original; };
      this.refreshRuns(drawn, runs, top);
    }
  }

  // Re-render the visible rows whose runs differ, so the renderer applies or removes the selection contrast on them only.
  private refreshRuns(before: Run[] | null, after: Run[] | null, top: number): void {
    const term = this.deps.term;
    const keys = (runs: Run[] | null): Map<number, string> => {
      const map = new Map<number, string>();
      for (const run of runs ?? []) { map.set(run.row, `${map.get(run.row) ?? ''}${run.first}-${run.last},`); }
      return map;
    };
    const old = keys(before);
    const now = keys(after);
    let low = term.rows;
    let high = -1;
    for (const row of new Set([...old.keys(), ...now.keys()])) {
      const at = row - top;
      if (at < 0 || at >= term.rows || old.get(row) === now.get(row)) { continue; }
      low = Math.min(low, at);
      high = Math.max(high, at);
    }
    if (high >= low) { term.refresh(low, high); }
  }

  private ordered(): [Point | null, Point | null] {
    const a = this.start;
    const b = this.end;
    if (a === null || b === null) {
      return [null, null];
    }
    return a.row < b.row || (a.row === b.row && a.col <= b.col) ? [a, b] : [b, a];
  }

  // Map page coordinates to a buffer cell. Clamp drags past the grid edge when requested; otherwise return null outside the grid.
  private pointAt(clientX: number, clientY: number, clamp = false): Point | null {
    const term = this.deps.term;
    let cell = this.deps.cellAt(clientX, clientY);
    if (cell === null && clamp) {
      const box = this.screen().getBoundingClientRect();
      const row = Math.floor((clientY - box.top) / (box.height / term.rows));
      const col = Math.floor((clientX - box.left) / (box.width / term.cols));
      cell = { row: Math.min(term.rows - 1, Math.max(0, row)), col: Math.min(term.cols - 1, Math.max(0, col)) };
    }
    if (cell === null) { return null; }
    const row = cell.row + term.buffer.active.viewportY;
    const col = cell.col > 0 && term.buffer.active.getLine(row)?.getCell(cell.col)?.getWidth() === 0 ? cell.col - 1 : cell.col;
    return { col, row };
  }

  // A word is a run of non-blank cells, including the second half of wide characters. Blank cells have no word.
  private wordAt(point: Point): [Point, Point] | null {
    if (this.blank(point.row, point.col)) {
      return null;
    }
    let left = point.col;
    let right = point.col;
    while (left > 0 && !this.blank(point.row, left - 1)) {
      left--;
    }
    while (right < this.deps.term.cols - 1 && !this.blank(point.row, right + 1)) {
      right++;
    }
    return [{ col: left, row: point.row }, { col: right, row: point.row }];
  }

  // The whole web links (at most LINK_LIMIT, each once) that touch the range, in reading order.
  private linksIn(first: Point, last: Point): string[] {
    const links: string[] = [];
    for (const link of this.visibleLinks()) {
      if (!after(link.first, last) && !after(first, link.last) && !links.includes(link.url)) { links.push(link.url); }
    }
    return links.length === 0 ? NO_LINKS : links.slice(0, LINK_LIMIT);
  }

  private linkAt(point: Point): { first: Point; last: Point; url: string } | null {
    return this.visibleLinks().find((link) => !after(link.first, point) && !after(point, link.last)) ?? null;
  }

  // Every web link on the visible rows, with its first and last cells. A row that ends in a character at its last column runs
  // on into a next row that starts with one: the machine redraws rows one by one, so soft wraps carry no wrap flag here. A link
  // that runs on past the screen's first or last row is read whole from the rows beyond it.
  // Trailing sentence punctuation, quotes, emphasis stars and an unmatched closing bracket are not part of a link.
  private visibleLinks(): { first: Point; last: Point; url: string }[] {
    const buffer = this.deps.term.buffer.active, cols = this.deps.term.cols;
    const runs = (row: number): boolean => !this.blank(row - 1, cols - 1) && !this.blank(row, 0);
    // At most the rows the longest link takes, past each edge.
    const reach = Math.ceil(LINK_CELLS / cols);
    let top = buffer.viewportY;
    let bottom = top + this.deps.term.rows - 1;
    const first = Math.max(0, top - reach);
    const final = Math.min(buffer.length - 1, bottom + reach);
    while (top > first && runs(top)) { top--; }
    while (bottom < final && runs(bottom + 1)) { bottom++; }
    // The text, with the cell each UTF-16 unit starts in (the second half of a wide character adds none).
    let text = '';
    const cells: Point[] = [];
    for (let row = top; row <= bottom; row++) {
      if (row > top && (this.blank(row - 1, cols - 1) || this.blank(row, 0))) {
        text += '\n';
        cells.push({ row, col: 0 });
      }
      const line = buffer.getLine(row);
      for (let col = 0; col < cols; col++) {
        const cell = line?.getCell(col);
        if (cell === undefined || cell.getWidth() === 0) { continue; }
        const chars = cell.getChars() || ' ';
        text += chars;
        for (let k = 0; k < chars.length; k++) { cells.push({ row, col }); }
      }
    }
    const links: { first: Point; last: Point; url: string }[] = [];
    const pattern = new RegExp(LINK_PATTERN);
    for (let match = pattern.exec(text); match !== null; match = pattern.exec(text)) {
      let url = match[0];
      // A markdown link "[address](address)" holds two addresses: the first ends at "](" and the search goes on from there.
      const pair = url.indexOf('](');
      if (pair >= 0) {
        url = url.slice(0, pair);
        pattern.lastIndex = match.index + pair;
      }
      for (;;) {
        const end = url[url.length - 1];
        const open = ({ ')': '(', ']': '[' } as Record<string, string | undefined>)[end];
        if (".,;:!?'*".includes(end) || (open !== undefined && url.split(open).length <= url.split(end).length - 1)) { url = url.slice(0, -1); }
        else { break; }
      }
      if (!/^https?:\/\/[^/]/.test(url)) { continue; }
      const last = cells[match.index + url.length - 1];
      // Only links that show on the screen: the rows read beyond it serve to complete them.
      if (last.row < buffer.viewportY || cells[match.index].row >= buffer.viewportY + this.deps.term.rows) { continue; }
      // A wide last character takes its second cell too, as a word selection does.
      const wide = buffer.getLine(last.row)?.getCell(last.col + 1)?.getWidth() === 0;
      links.push({ first: cells[match.index], last: wide ? { row: last.row, col: last.col + 1 } : last, url });
    }
    return links;
  }

  private blank(row: number, col: number): boolean {
    const cell = this.deps.term.buffer.active.getLine(row)?.getCell(col);
    return cell === undefined || (cell.getWidth() !== 0 && cell.getChars().trim() === '');
  }

  private screen(): HTMLElement {
    return this.deps.term.element?.querySelector('.xterm-screen') as HTMLElement;
  }
}

// Whether cell a comes after cell b in reading order.
function after(a: Point, b: Point): boolean {
  return a.row > b.row || (a.row === b.row && a.col > b.col);
}

// Each handle has a row-height stem and a round knob below it.
function newHandle(): HTMLElement {
  const handle = document.createElement('div');
  handle.style.cssText = `position:fixed;display:none;z-index:20;width:${KNOB_PX}px;pointer-events:none`;
  const stem = document.createElement('div');
  stem.style.cssText = `position:absolute;left:${KNOB_PX / 2 - 1}px;top:0;bottom:${KNOB_PX - 2}px;width:2px`;
  const knob = document.createElement('div');
  knob.style.cssText = `position:absolute;left:0;bottom:0;width:${KNOB_PX}px;height:${KNOB_PX}px;border-radius:50%`;
  handle.append(stem, knob);
  document.body.appendChild(handle);
  return handle;
}
