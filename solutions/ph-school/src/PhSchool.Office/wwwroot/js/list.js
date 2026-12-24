import { button, done, fill, h, linkButton, table } from './dom.js';
import { editor, panel } from './editor.js';
import { kept } from './records.js';

/*
 * The entries of one type with "Add" and "Change" next to them. It draws itself again after a save, and
 * the rest of the page, with whatever is typed there, stays as it is, unless other lists show the same
 * names: then `redrawAll` draws the whole screen.
 */
export async function recordList(office, {
  type, title, note, where = {}, prepare, keep = () => true, sort, columns, one, editing = {}, empty, redrawAll, more, most = Infinity, id = type,
}) {
  const box = h('section', { id: `list-${id}` });
  const mayAdd = office.me.creates(type);
  const mayChange = office.me.changes(type);

  async function draw(open, news) {
    const rows = (await kept(type, where)).filter(keep);
    await prepare?.(rows);
    if (sort) rows.sort(sort);
    const close = () => draw();
    const after = async () => {
      const text = open.id ? `The change to ${one} is saved.` : `${one.charAt(0).toUpperCase()}${one.slice(1)} is saved.`;
      if (redrawAll) { await redrawAll(text, box.id); return; }
      await draw(null, text);
      box.querySelector('.done').focus();
    };
    const edit = open && panel(open.id ? `Change ${one}` : `Add ${one}`, await editor({ type, id: open.id, office, ...editing, after, cancel: close }), editing.note);
    fill(box,
      h('div.top', null, h('div', null, h('h3', null, title), note && h('p', null, note)),
        mayAdd && !open && rows.length < most && button(`Add ${one}`, () => draw({}), { 'data-add': type })),
      news && h('div.space-below', null, done(news)),
      edit,
      table({ id: `table-${id}`, empty: empty ?? `No entries yet.` }, [
        ...columns,
        ...(mayChange ? [{ label: '', cell: row => linkButton('Change', () => draw({ id: row.id }), { 'aria-label': `Change ${one}` }) }] : []),
      ], rows),
      more?.(rows));
    if (edit) edit.querySelector('input,select,textarea')?.focus();
  }

  await draw();
  return box;
}

