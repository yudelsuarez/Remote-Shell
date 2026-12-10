// A round lens above the finger while a hold or a handle drag marks text, because the fingertip covers the letters being marked.
// It shows the rows around the aimed point enlarged, with the selection as the terminal draws it and the dragged end as a line.
// The rows and the selection layers are copies of the terminal's own elements: the lens shows what is on the screen, nothing else.
import type { Terminal } from '@xterm/xterm';

// About 20 mm at 160 CSS pixels to the inch: wider than a fingertip.
const LENS_PX = 128;
// Space between the lens and the aimed row, so the edge of the finger does not touch it.
const GAP_PX = 24;
// Space kept from the page's edges.
const EDGE_PX = 4;
// Letters are enlarged to the size of the platforms' body text, never by less than half nor by more than two and a half times.
const BODY_PX = 16;
const MIN_SCALE = 1.5;
const MAX_SCALE = 2.5;
// The lens grows from the finger in the time of a short system animation.
const POP_MS = 120;

export class Magnifier {
  private readonly lens = document.createElement('div');
  private readonly stage = document.createElement('div');
  private readonly line = document.createElement('div');
  private target: { x: number; y: number; end: HTMLElement } | null = null;
  private frame = 0;

  constructor(private readonly term: Terminal) {
    this.lens.setAttribute('aria-hidden', 'true');
    // The ring takes the theme's accent; the shades are light and shadow on the glass, the same on every theme.
    this.lens.style.cssText = `position:fixed;z-index:30;width:${LENS_PX}px;height:${LENS_PX}px;border-radius:50%;overflow:hidden;pointer-events:none;box-sizing:border-box;border:3px solid;box-shadow:0 12px 28px rgba(0,0,0,.5),0 0 0 1px rgba(0,0,0,.4);opacity:0;transform:scale(.6);transform-origin:50% 100%;transition:opacity ${POP_MS}ms ease-out,transform ${POP_MS}ms ease-out`;
    this.stage.style.cssText = 'position:absolute;left:0;top:0;transform-origin:0 0';
    this.line.style.cssText = 'position:absolute;z-index:10';
    const glass = document.createElement('div');
    glass.style.cssText = 'position:absolute;inset:0;border-radius:50%;background:radial-gradient(circle at 30% 22%,rgba(255,255,255,.3),rgba(255,255,255,0) 46%);box-shadow:inset 0 0 0 1px rgba(255,255,255,.35),inset 0 6px 14px rgba(0,0,0,.2),inset 0 -12px 22px rgba(0,0,0,.3)';
    this.lens.append(this.stage, glass);
    document.body.appendChild(this.lens);
  }

  setTheme(accent: string): void {
    this.lens.style.borderColor = accent;
    this.line.style.background = accent;
  }

  // Show the lens over the page point being aimed at; `end` is the handle of the selection end being moved.
  aim(x: number, y: number, end: HTMLElement): void {
    this.target = { x, y, end };
    this.refresh();
  }

  // Draw again in the next frame, after the terminal has drawn its rows and the selection; several calls make one drawing.
  refresh(): void {
    if (this.target === null || this.frame !== 0) { return; }
    this.frame = window.requestAnimationFrame(() => {
      this.frame = 0;
      this.draw();
    });
  }

  hide(): void {
    if (this.target === null) { return; }
    this.target = null;
    window.cancelAnimationFrame(this.frame);
    this.frame = 0;
    this.lens.style.opacity = '0';
    this.lens.style.transform = 'scale(.6)';
  }

  private draw(): void {
    const target = this.target;
    const root = this.term.element;
    const screen = root?.querySelector('.xterm-screen');
    if (target === null || root == null || screen == null) { return; }
    const box = screen.getBoundingClientRect();
    const cellHeight = box.height / this.term.rows;
    const scale = Math.min(MAX_SCALE, Math.max(MIN_SCALE, BODY_PX / (this.term.options.fontSize as number)));
    // The rows the lens can show above and below the aimed one.
    const reach = Math.ceil(LENS_PX / 2 / scale / cellHeight);
    const row = Math.floor((target.y - box.top) / cellHeight);
    const from = Math.max(0, row - reach);
    const to = Math.min(this.term.rows - 1, row + reach);
    const copy = screen.cloneNode(false) as HTMLElement;
    for (const layer of Array.from(screen.children)) {
      if (layer.classList.contains('xterm-selection')) {
        copy.appendChild(layer.cloneNode(true));
      } else if (layer.classList.contains('xterm-rows')) {
        const rows = layer.cloneNode(false) as HTMLElement;
        const above = document.createElement('div');
        above.style.height = `${from * cellHeight}px`;
        rows.appendChild(above);
        for (let i = from; i <= to && i < layer.children.length; i++) { rows.appendChild(layer.children[i].cloneNode(true)); }
        copy.appendChild(rows);
      }
    }
    // The terminal's styles are written for its own element's classes.
    this.stage.className = root.className;
    this.stage.style.width = `${box.width}px`;
    this.stage.style.height = `${box.height}px`;
    this.stage.style.transform = `translate(${LENS_PX / 2 - scale * (target.x - box.left)}px,${LENS_PX / 2 - scale * (target.y - box.top)}px) scale(${scale})`;
    const end = target.end.style.display === 'none' ? null : target.end.getBoundingClientRect();
    if (end !== null) {
      this.line.style.left = `${end.left + end.width / 2 - 1 / scale - box.left}px`;
      this.line.style.top = `${end.top - box.top}px`;
      this.line.style.width = `${2 / scale}px`;
      this.line.style.height = `${cellHeight}px`;
      copy.appendChild(this.line);
    }
    this.stage.replaceChildren(copy);
    // Above the aimed row; beside the finger when the page has no room above.
    const above = target.y - cellHeight / 2 - GAP_PX - LENS_PX;
    const side = target.x - GAP_PX - LENS_PX >= EDGE_PX ? target.x - GAP_PX - LENS_PX : target.x + GAP_PX;
    const left = above >= EDGE_PX ? target.x - LENS_PX / 2 : side;
    const top = above >= EDGE_PX ? above : target.y - LENS_PX / 2;
    this.lens.style.left = `${Math.max(EDGE_PX, Math.min(window.innerWidth - LENS_PX - EDGE_PX, left))}px`;
    this.lens.style.top = `${Math.max(EDGE_PX, Math.min(window.innerHeight - LENS_PX - EDGE_PX, top))}px`;
    this.lens.style.background = this.term.options.theme?.background ?? '';
    this.lens.style.opacity = '1';
    this.lens.style.transform = 'scale(1)';
  }
}
