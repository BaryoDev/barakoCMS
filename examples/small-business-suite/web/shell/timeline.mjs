import { html, useState, useRef, useMemo, useEffect, useId } from './ui.mjs';
import { addDays, daysBetween, isWeekend, showDate, today as realToday, weekdayName } from './dates.mjs';
import { Button, classes } from './layout.mjs';
import { Icon } from './icons.mjs';
import { toasts } from './notices.mjs';

const TONE_ICON = { good: 'check', wait: 'clock', info: 'info', bad: 'warn' };

/** Puts the bars of one row side by side in time and, where two overlap, one under the other. Positions are in days from the start. */
export function placeBars(bars, start, days, whole = false) {
  const half = whole ? 0 : 0.5;
  const placed = [];
  const laneEnds = [];
  const sorted = bars
    .map((bar) => {
      const from = daysBetween(start, bar.from);
      const to = daysBetween(start, bar.to) + (whole ? 1 : 0);
      return { bar, first: from, last: whole ? to - 1 : Math.max(from, to - 1), left: from + half, right: Math.max(to, from + 1) + half };
    })
    .filter((b) => b.right > 0 && b.left < days)
    .sort((a, b) => a.left - b.left || b.right - a.right);
  for (const b of sorted) {
    let lane = laneEnds.findIndex((end) => end <= b.left);
    if (lane < 0) lane = laneEnds.length;
    laneEnds[lane] = b.right;
    placed.push({ ...b, lane, cutLeft: b.left < 0, cutRight: b.right > days, left: Math.max(0, b.left), right: Math.min(days, b.right) });
  }
  return { placed, lanes: Math.max(1, laneEnds.length) };
}

export function DayNav({ start, days, onStart, today = realToday() }) {
  return html`<div class="day-nav">
    <${Button} icon="left" aria-label=${`Earlier: back ${days} days`} onClick=${() => onStart(addDays(start, -days))} />
    <${Button} onClick=${() => onStart(today)}>Today<//>
    <${Button} icon="right" aria-label=${`Later: on ${days} days`} onClick=${() => onStart(addDays(start, days))} />
    <strong>${showDate(start, 'plain')} to ${showDate(addDays(start, days - 1), 'plain')}</strong>
  </div>`;
}

export function TimelineGrid({ rows, bars, start, days = 14, today = realToday(), whole = false, onOpen, onPick, onTaken, label = 'Calendar', rowTitle = 'Room', freeLabel = 'free' }) {
  const [at, setAt] = useState({ row: 0, day: Math.min(days - 1, Math.max(0, daysBetween(start, today))) });
  const [anchor, setAnchor] = useState(null);
  const [drag, setDrag] = useState(null);
  const grid = useRef(null);
  const base = useId();
  const dates = useMemo(() => Array.from({ length: days }, (_, i) => addDays(start, i)), [start, days]);
  const placed = useMemo(() => rows.map((row) => placeBars(bars.filter((b) => b.rowId === row.id), start, days, whole)), [rows, bars, start, days, whole]);
  const row = Math.min(at.row, Math.max(0, rows.length - 1));
  const day = Math.min(at.day, days - 1);
  const barAt = (r, d) => placed[r]?.placed.find((b) => d >= b.first && d <= b.last)?.bar ?? null;
  const chosen = drag ?? (anchor === null ? null : { row, from: Math.min(anchor, day), to: Math.max(anchor, day) });

  useEffect(() => {
    // Open on today rather than on the first day of the window.
    const box = grid.current;
    const cell = box?.querySelector('.is-today');
    if (cell) box.scrollLeft = Math.max(0, cell.offsetLeft - box.querySelector('.time-corner').offsetWidth - cell.offsetWidth);
  }, [start, days]);

  const focusCell = (r, d) => grid.current?.querySelector(`[data-cell="${r}-${d}"]`)?.focus();
  const sayTaken = ({ rowId, date, bar }) => toasts.info({
    title: `${rowTitle} ${rows.find((item) => item.id === rowId).label} is taken on ${showDate(date)}`,
    detail: `${bar.label}, ${showDate(bar.from, 'short')} to ${showDate(bar.to, 'short')}. Pick days that are free.`,
  });
  const pick = (r, from, to) => {
    setAnchor(null);
    if (!onPick) return;
    const asked = { rowId: rows[r].id, from: dates[from], to: whole ? dates[to] : addDays(dates[to], 1) };
    for (let d = from; d <= to; d++) {
      const bar = barAt(r, d);
      if (bar) { (onTaken ?? sayTaken)({ ...asked, date: dates[d], bar }); return; }
    }
    onPick(asked);
  };
  const open = (r, d) => { const bar = barAt(r, d); if (bar && onOpen) onOpen(bar); else pick(r, d, d); };

  const key = (event) => {
    const moves = {
      ArrowRight: [row, day + 1], ArrowLeft: [row, day - 1], ArrowDown: [row + 1, day], ArrowUp: [row - 1, day],
      Home: [event.ctrlKey ? 0 : row, 0], End: [event.ctrlKey ? rows.length - 1 : row, days - 1], PageDown: [row + 5, day], PageUp: [row - 5, day],
    };
    if (moves[event.key]) {
      event.preventDefault();
      const [r, d] = [Math.min(rows.length - 1, Math.max(0, moves[event.key][0])), Math.min(days - 1, Math.max(0, moves[event.key][1]))];
      setAnchor(event.shiftKey && r === row ? anchor ?? day : null);
      setAt({ row: r, day: d });
      focusCell(r, d);
    } else if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      if (chosen && chosen.to > chosen.from) pick(row, chosen.from, chosen.to);
      else { setAnchor(null); open(row, day); }
    } else if (event.key === 'Escape' && anchor !== null) {
      event.preventDefault();
      setAnchor(null);
    }
  };

  const press = (r, d, onBar = false) => (event) => {
    if (event.button !== 0 || event.pointerType !== 'mouse') return;
    setDrag({ row: r, start: d, from: d, to: d, onBar });
  };
  // Bars step aside while days are dragged over, so a drag that ends on a bar counts that day. A plain click on a bar still opens it.
  const dragging = drag && (!drag.onBar || drag.to > drag.from);
  const over = (r, d) => () => { if (drag && r === drag.row) setDrag({ ...drag, from: Math.min(drag.start, d), to: Math.max(drag.start, d) }); };
  useEffect(() => {
    if (!drag) return undefined;
    const done = () => { const { row: r, from, to } = drag; setDrag(null); if (to > from) pick(r, from, to); };
    window.addEventListener('pointerup', done);
    return () => window.removeEventListener('pointerup', done);
  }, [drag]);
  const click = (r, d) => () => { setAt({ row: r, day: d }); setAnchor(null); open(r, d); };

  const columns = { '--days': days };
  return html`<div class=${classes('time', dragging && 'is-dragging')} ref=${grid} role="grid" aria-label=${label} aria-rowcount=${rows.length + 1} aria-colcount=${days + 1} aria-describedby=${`${base}-help`} style=${columns}>
    <p id=${`${base}-help`} class="unseen">Arrow keys move. Shift with an arrow picks more days. Enter opens a booking or picks the free days.</p>
    <div class="time-row time-head" role="row">
      <div class="time-corner" role="columnheader">${rowTitle}</div>
      ${dates.map((date) => html`<div key=${date} role="columnheader" aria-label=${`${showDate(date)}${date === today ? ', today' : ''}`}
        class=${classes('time-day', isWeekend(date) && 'is-weekend', date === today && 'is-today')}><small>${weekdayName(date)}</small><b>${Number(date.slice(8))}</b><small>${date === today ? 'Today' : showDate(date, 'short').split(' ')[1]}</small></div>`)}
    </div>
    ${rows.map((item, r) => html`<div key=${item.id} class="time-row" role="row" style=${{ '--lanes': placed[r].lanes }}>
      <div class=${classes('time-label', item.tone && `tone-${item.tone}`)} role="rowheader"><b>${item.label}</b>${item.sub && html`<small>${item.sub}</small>`}${item.note && html`<small class="time-note">${item.note}</small>`}</div>
      ${dates.map((date, d) => {
        const bar = barAt(r, d);
        const picked = chosen && chosen.row === r && d >= chosen.from && d <= chosen.to;
        const state = bar ? `${bar.label}${bar.sub ? `, ${bar.sub}` : ''}, until ${showDate(bar.to)}` : picked ? 'picked' : freeLabel;
        return html`<div key=${date} role="gridcell" data-cell=${`${r}-${d}`} tabindex=${r === row && d === day ? 0 : -1} aria-selected=${picked ? 'true' : undefined}
          aria-label=${`${rowTitle} ${item.label}, ${showDate(date)}, ${state}`} onKeyDown=${key} onFocus=${() => setAt({ row: r, day: d })} onClick=${click(r, d)} onPointerDown=${press(r, d)} onPointerEnter=${over(r, d)}
          class=${classes('time-cell', isWeekend(date) && 'is-weekend', date === today && 'is-today', picked && 'is-picked')}></div>`;
      })}
      <div class="time-bars" aria-hidden="true">${placed[r].placed.map((b) => html`<div key=${b.bar.id} title=${`${b.bar.label}, ${showDate(b.bar.from, 'short')} to ${showDate(b.bar.to, 'short')}`}
        class=${classes('time-bar', `tone-${b.bar.tone ?? 'neutral'}`, b.cutLeft && 'cut-left', b.cutRight && 'cut-right')}
        style=${{ '--from': b.left, '--span': b.right - b.left, '--lane-at': b.lane }} onPointerDown=${press(r, Math.max(0, b.first), true)} onPointerEnter=${over(r, Math.max(0, b.first))} onClick=${() => { setAt({ row: r, day: Math.max(0, b.first) }); onOpen?.(b.bar); }}>
        ${TONE_ICON[b.bar.tone] && html`<${Icon} name=${TONE_ICON[b.bar.tone]} size=${14} />`}<span>${b.bar.label}</span></div>`)}</div>
    </div>`)}
  </div>`;
}
