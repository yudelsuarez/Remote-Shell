// Screen rectangles, wall bands and reading runs use half-open cell ranges.
export type Rect = { top: number; bottom: number; left: number; right: number };
export type Run = { row: number; left: number; right: number };
export type Table = { bottom: number; fields: [number, number][]; records: Run[][] };

function ink(cell: string): boolean {
  return /[\p{L}\p{N}]/u.test(cell);
}

function blank(cell: string): boolean {
  // Python includes the four information separators in isspace(), but not the empty continuation cell.
  return cell !== '' && !/[^\p{White_Space}\u001C-\u001F]/u.test(cell);
}

function cellAt(row: string[], x: number): string {
  return row[x] ?? ' ';
}

function hasInk(row: string[], left: number, right: number): boolean {
  const end = Math.min(right, row.length);
  for (let x = left; x < end; x++) {
    if (ink(row[x])) { return true; }
  }
  return false;
}

function compareRects(a: Rect, b: Rect): number {
  return a.top - b.top || a.bottom - b.bottom || a.left - b.left || a.right - b.right;
}

function separatorBands(rows: string[][], top: number, bottom: number, left: number, right: number): Rect[] {
  const found: Rect[] = [];
  // The still-screen rule requires a blank band at least two cells wide and inside both edges.
  for (let x = left + 1; x < right - 2; x++) {
    let start = top;
    while (start < bottom) {
      const row = rows[start];
      if (!blank(cellAt(row, x)) || !blank(cellAt(row, x + 1))) {
        start++;
        continue;
      }
      let stop = start + 1;
      while (stop < bottom) {
        const row = rows[stop];
        if (!blank(cellAt(row, x)) || !blank(cellAt(row, x + 1))) { break; }
        stop++;
      }
      found.push({ top: start, bottom: stop, left: x, right: x + 2 });
      start = stop + 1;
    }
  }
  const merged: Rect[] = [];
  for (const band of found.sort(compareRects)) {
    const last = merged[merged.length - 1];
    if (last && last.top === band.top && last.bottom === band.bottom && band.left <= last.right) {
      last.right = band.right;
    } else {
      merged.push(band);
    }
  }
  for (let x = left + 1; x < right - 1; x++) {
    let start = top;
    while (start < bottom) {
      const symbol = cellAt(rows[start], x);
      let stop = start + 1;
      while (stop < bottom && cellAt(rows[stop], x) === symbol) { stop++; }
      if (symbol && !blank(symbol) && !ink(symbol)) {
        let y = start;
        while (y < stop && cellAt(rows[y], x + 1) !== '') { y++; }
        if (y === stop) { merged.push({ top: start, bottom: stop, left: x, right: x + 1 }); }
      }
      start = stop;
    }
  }
  return merged.sort(compareRects);
}

type InkBounds = { first: number; last: number };

export function regionsOf(rows: string[][], cols: number): { rects: Rect[]; walls: Rect[] } {
  const rects: Rect[] = [];
  const walls: Rect[] = [];
  const height = rows.length;
  if (height === 0 || cols === 0) { return { rects, walls }; }

  function coldPartition(left: number, right: number, top: number, bottom: number): void {
    const inkBounds: InkBounds[] = [];
    for (let y = top; y < bottom; y++) {
      // An empty row has neither ink to the left nor ink to the right of any band.
      let first = right;
      let last = left - 1;
      const row = rows[y];
      const end = Math.min(right, row.length);
      for (let x = left; x < end; x++) {
        if (!ink(row[x])) { continue; }
        if (first === right) { first = x; }
        last = x;
      }
      inkBounds.push({ first, last });
    }
    const rowInk = inkBounds.map(({ first }) => first < right);
    let best: Rect | undefined;
    for (const wall of separatorBands(rows, top, bottom, left, right)) {
      if (wall.top !== 0 && wall.bottom !== height) { continue; }
      let leftOnly = false;
      let rightOnly = false;
      let both = false;
      for (let y = wall.top; y < wall.bottom; y++) {
        const { first, last } = inkBounds[y - top];
        const leftInk = first < wall.left;
        const rightInk = last >= wall.right;
        leftOnly ||= leftInk && !rightInk;
        rightOnly ||= !leftInk && rightInk;
        both ||= leftInk && rightInk;
      }
      if (!leftOnly || !rightOnly || !both) { continue; }
      if (blank(cellAt(rows[wall.top], wall.left))) {
        // A blank band must cross a break between occupied rows in this rectangle's columns.
        const occupied = rowInk.slice(wall.top - top, wall.bottom - top);
        const first = occupied.indexOf(true);
        const last = occupied.lastIndexOf(true);
        const gap = occupied.indexOf(false, first);
        if (first < 0 || gap < 0 || gap >= last) { continue; }
      }
      if (best === undefined) {
        best = wall;
        continue;
      }
      const wallHeight = wall.bottom - wall.top;
      const wallWidth = wall.right - wall.left;
      const bestHeight = best.bottom - best.top;
      const bestWidth = best.right - best.left;
      // Strict comparison keeps the first maximal wall when the full ranking ties.
      const rank = wallHeight * wallWidth - bestHeight * bestWidth || wallHeight - bestHeight || wallWidth - bestWidth || best.top - wall.top || best.left - wall.left;
      if (rank > 0) { best = wall; }
    }
    if (best === undefined) {
      rects.push({ top, bottom, left, right });
      return;
    }
    walls.push(best);
    const children = [
      { left, right, top, bottom: best.top },
      { left, right: best.left, top: best.top, bottom: best.bottom },
      { left: best.right, right, top: best.top, bottom: best.bottom },
      { left, right, top: best.bottom, bottom },
    ];
    for (const child of children) {
      if (child.left < child.right && child.top < child.bottom) { coldPartition(child.left, child.right, child.top, child.bottom); }
    }
  }

  coldPartition(0, cols, 0, height);
  return { rects: rects.sort(compareRects), walls: walls.sort(compareRects) };
}

function ruling(row: string[], left: number, right: number): Table['fields'] | null {
  if (hasInk(row, left, right)) { return null; }
  const bands = new Map<string, Table['fields']>();
  let offset = left;
  while (offset < right) {
    const token = cellAt(row, offset);
    let stop = offset + 1;
    while (stop < right && cellAt(row, stop) === token) { stop++; }
    // Only repeated tokens can be strokes of a transverse rule.
    if (token && !blank(token) && stop - offset > 1) {
      const group = bands.get(token);
      if (group === undefined) { bands.set(token, [[offset, stop]]); } else { group.push([offset, stop]); }
    }
    offset = stop;
  }
  let fields: Table['fields'] | null = null;
  for (const group of bands.values()) {
    if (group.length <= 1) { continue; }
    if (fields !== null) { return null; }
    fields = group;
  }
  return fields;
}

function sameFields(signature: Table['fields'] | null, fields: Table['fields']): boolean {
  return signature !== null && signature.length === fields.length && signature.every(([a, z], i) => {
    const [left, right] = fields[i];
    return a === left && z === right;
  });
}

export function tableAt(rows: string[][], cols: number, rect: Rect, top: number): Table | null {
  const left = rect.left;
  const right = Math.min(rect.right, cols);
  let bottom = top + 1;
  while (bottom < rect.bottom && hasInk(rows[bottom], left, right)) { bottom++; }

  let fields: Table['fields'] | null = null;
  const ruleRows: number[] = [];
  for (const y of [top - 1, bottom]) {
    if (y < rect.top || y >= rect.bottom) { continue; }
    const signature = ruling(rows[y], left, right);
    if (signature === null) { continue; }
    if (fields !== null && !sameFields(signature, fields)) { return null; }
    fields = signature;
    ruleRows.push(y);
  }
  if (fields === null) { return null; }

  const occupied = new Set<number>();
  for (const [a, z] of fields) {
    for (let x = a; x < z; x++) { occupied.add(x); }
  }
  // Outside fields, only blank columns or a fixed rail across all rule junctions are allowed.
  for (let x = left; x < right; x++) {
    if (occupied.has(x)) { continue; }
    const token = cellAt(rows[top], x);
    let allBlank = blank(token);
    let fixed = true;
    for (let y = top + 1; y < bottom; y++) {
      const cell = cellAt(rows[y], x);
      allBlank &&= blank(cell);
      fixed &&= cell === token;
    }
    if (!allBlank && !(fixed && token && !ink(token) && ruleRows.every((y) => { const junction = cellAt(rows[y], x); return junction !== '' && !blank(junction); }))) { return null; }
  }
  let hasMultipleFields = false;
  for (let y = top; y < bottom; y++) {
    if (fields.filter(([a, z]) => hasInk(rows[y], a, z)).length >= 2) {
      hasMultipleFields = true;
      break;
    }
  }
  if (!hasMultipleFields) { return null; }

  // Three blocks joined by matching rules separate records regardless of vertical alignment.
  let chained = 1;
  let chainTop = top;
  while (chainTop - 1 >= rect.top && (chainTop === top ? ruleRows.includes(top - 1) : sameFields(ruling(rows[chainTop - 1], left, right), fields))) {
    let start = chainTop - 1;
    while (start - 1 >= rect.top && hasInk(rows[start - 1], left, right)) { start--; }
    if (start === chainTop - 1) { break; }
    chained++;
    chainTop = start;
  }
  let chainBottom = bottom;
  while (chainBottom < rect.bottom && (chainBottom === bottom ? ruleRows.includes(bottom) : sameFields(ruling(rows[chainBottom], left, right), fields))) {
    let stop = chainBottom + 1;
    while (stop < rect.bottom && hasInk(rows[stop], left, right)) { stop++; }
    if (stop === chainBottom + 1) { break; }
    chained++;
    chainBottom = stop;
  }
  const ruledRows = chained >= 3;

  const records: { filled: Set<number>; columns: Run[][] }[] = [];
  for (let y = top; y < bottom; y++) {
    const row = rows[y];
    const pieces = fields.map(([left, right]): Run | null => {
      while (left < right) {
        const cell = cellAt(row, left);
        if (cell && !blank(cell)) { break; }
        left++;
      }
      // Keep a wide cell's trailing continuation in its run.
      while (left < right && blank(cellAt(row, right - 1))) { right--; }
      return left < right ? { row: y, left, right } : null;
    });
    const filled = new Set<number>();
    for (let i = 0; i < pieces.length; i++) {
      if (pieces[i] !== null) { filled.add(i); }
    }
    let record = records[records.length - 1];
    // Without enough ruling rows, a full row or a newly occupied field starts the next record.
    if (record === undefined || (!ruledRows && (filled.size === fields.length || [...filled].some((i) => !record.filled.has(i))))) {
      record = { filled, columns: fields.map(() => []) };
      records.push(record);
    }
    for (let i = 0; i < pieces.length; i++) {
      const piece = pieces[i];
      if (piece !== null) { record.columns[i].push(piece); }
    }
  }
  return { bottom, fields, records: records.map(({ columns }) => columns.flat()) };
}
