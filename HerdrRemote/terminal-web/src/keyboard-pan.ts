import type { Terminal } from '@xterm/xterm';

// Native bounds clip a full-sized grid. Only a bottom obstruction authorizes translation, and only to keep the cursor's row in view.
export class KeyboardPan {
  private height?: number;
  private fullHeight?: number;
  private top = 0;
  private offset = 0;
  private frame = 0;
  private held?: { request: number; drag: boolean };

  constructor(private readonly container: HTMLElement, private readonly term: Terminal, private readonly changed: () => void, private readonly selectedHit?: () => { first: number; last: number } | undefined) {
    const later = () => {
      if (this.frame === 0 && this.keyboardClipped) {
        this.frame = window.requestAnimationFrame(() => { this.frame = 0; this.project(); });
      }
    };
    term.onResize(later);
    term.onCursorMove(() => { if (!this.held) { later(); } });
  }

  private get full(): number { return this.fullHeight ?? this.container.clientHeight; }
  get keyboardClipped(): boolean { return this.visibleHeight < this.full - 0.5; }
  get atTop(): boolean { return this.keyboardClipped && this.offset === this.bounds().lo; }
  get visibleTop(): number { return Math.min(this.top, this.visibleHeight); }
  get visibleHeight(): number { return Math.min(this.height ?? this.full, this.full); }
  containsY(y: number): boolean { return y >= this.visibleTop && y < this.visibleHeight; }

  visible(first: number, last = first): boolean {
    const screen = this.container.querySelector('.xterm-screen');
    if (!screen || this.visibleHeight <= this.visibleTop) { return false; }
    const box = screen.getBoundingClientRect(), cell = box.height / this.term.rows;
    return cell > 0 && box.top + first * cell >= this.visibleTop && box.top + (last + 1) * cell <= this.visibleHeight;
  }

  // Pages use complete rows; a closed alternate-screen synthetic pointer may also target a partly visible row.
  get visibleRows(): { first: number; last: number; count: number; center: number; pointer: number | null } {
    const box = this.container.querySelector('.xterm-screen')?.getBoundingClientRect();
    const rows = this.term.rows, cell = (box?.height ?? 0) / rows;
    if (!box || !(cell > 0) || this.visibleHeight <= this.visibleTop) {
      return { first: 0, last: -1, count: 0, center: 0, pointer: null };
    }
    const a = (this.visibleTop - box.top) / cell, b = (this.visibleHeight - box.top) / cell;
    const first = Math.max(0, Math.ceil(a - 1e-7)), last = Math.min(rows - 1, Math.floor(b + 1e-7) - 1);
    const head = Math.max(0, Math.floor(a + 1e-7)), tail = Math.min(rows - 1, Math.ceil(b - 1e-7) - 1);
    return { first, last, count: Math.max(0, last - first + 1), center: Math.floor((first + last + 1) / 2),
      pointer: head <= tail ? Math.max(head, Math.min(tail, Math.floor(rows / 2))) : null };
  }

  viewport(height: number, follow: boolean, top = 0, fullHeight = this.container.clientHeight): boolean {
    if (!(fullHeight > 0) || !Number.isFinite(fullHeight) || !Number.isFinite(height) || height < 0 || !Number.isFinite(top) || top < 0) { return false; }
    const open = this.keyboardClipped, nextOpen = height < fullHeight - 0.5;
    const refocus = open && nextOpen && follow;
    const hit = open && nextOpen && !follow && !this.held?.drag && (height < this.visibleHeight || top > this.visibleTop) ? this.selectedHit?.() : undefined;
    const keep = hit && this.visible(hit.first, hit.last);
    const topOnly = open && nextOpen && height === this.height && fullHeight === this.fullHeight;
    this.height = height;
    this.fullHeight = fullHeight;
    this.top = top;
    if (!open || !nextOpen || refocus) { this.held = undefined; }
    // A top inset (Find) only defines what is visible; it never moves the terminal.
    if (!topOnly || refocus) { this.project(); }
    if (hit && keep) { this.reveal(hit.first, hit.last); }
    return refocus;
  }

  reset(): void {
    window.cancelAnimationFrame(this.frame);
    this.frame = 0;
    this.height = this.fullHeight = undefined;
    this.top = 0;
    this.bottom();
  }

  bottom(): void {
    this.held = undefined;
    this.project();
  }

  drag(pixels: number): number {
    if (!this.keyboardClipped || this.visibleHeight <= this.visibleTop) { return pixels; }
    const before = this.offset;
    this.held = { request: before - pixels, drag: true };
    this.project();
    this.held.request = this.offset; // Only user movement, not passive layout, commits a new request.
    return pixels + this.offset - before;
  }

  reveal(first: number, last = first): void {
    if (!this.keyboardClipped || this.visibleHeight <= this.visibleTop) { return; }
    const screen = this.container.querySelector('.xterm-screen');
    if (!screen) { return; }
    const box = screen.getBoundingClientRect(), cell = box.height / this.term.rows;
    const a = box.top + first * cell, b = box.top + (last + 1) * cell, t = this.visibleTop, h = this.visibleHeight;
    if ((a >= t && b <= h) || (a <= t && b >= h)) { return; }
    this.held = { request: this.offset + (b - a > h - t ? a - t : (a + b - t - h) / 2), drag: false };
    this.project();
    this.held.request = this.offset;
  }

  private bounds(): { lo: number; hi: number; origin: number; height: number } {
    const screen = this.container.querySelector<HTMLElement>('.xterm-screen');
    const origin = screen?.offsetTop ?? 0, height = screen?.clientHeight ?? this.full, hi = origin + height - this.visibleHeight;
    return { lo: Math.min(hi, origin - this.visibleTop), hi, origin, height };
  }

  private project(): void {
    let next = 0;
    if (this.keyboardClipped) {
      const { lo, hi, origin, height } = this.bounds();
      const buffer = this.term.buffer.active, rows = this.term.rows, cursor = buffer.baseY + buffer.cursorY - buffer.viewportY, cell = height / rows;
      next = this.held?.request ?? this.offset;
      // Unheld, the view moves only when the cursor's row would be hidden: then it shows the rows the program draws below
      // the cursor (an agent's box and status) as far as the cursor stays visible.
      if (!this.held && cell > 0 && cursor >= 0 && cursor < rows) {
        const top = origin + cursor * cell;
        if (top + cell - next > this.visibleHeight) {
          let last = rows - 1;
          while (last > cursor && !buffer.getLine(buffer.viewportY + last)?.translateToString(true)) { last--; }
          next = Math.min(origin + (last + 1) * cell - this.visibleHeight, top - this.visibleTop);
        } else if (top - next < this.visibleTop) {
          next = Math.max(0, top - this.visibleTop);
        }
      }
      next = Math.max(lo, Math.min(hi, next));
    }
    if (next === this.offset) { return; }
    this.offset = next;
    this.container.style.transform = next === 0 ? '' : `translateY(${-next}px)`;
    this.changed();
  }
}
