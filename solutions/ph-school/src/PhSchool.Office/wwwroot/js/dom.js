// Text always goes in as a text node, so nothing the server or a person typed is read as markup.
// There is no `style` here: the security policy refuses inline styles, so looks belong in app.css.
export const $ = id => document.getElementById(id);

export function h(spec, props, ...kids) {
  const [tag, ...classes] = spec.split('.');
  const node = document.createElement(tag);
  if (classes.length) node.className = classes.join(' ');
  let value;
  for (const [key, v] of Object.entries(props ?? {})) {
    if (v == null || v === false) continue;
    if (key.startsWith('on')) node.addEventListener(key.slice(2), v);
    else if (key === 'value') value = v;
    else if (key === 'checked') node.checked = v;
    else node.setAttribute(key, v === true ? '' : v);
  }
  put(node, kids);
  if (value !== undefined) node.value = value;
  return node;
}

const put = (node, kids) => node.append(...kids.flat(9).filter(k => k != null && k !== false && k !== ''));

export function fill(node, ...kids) {
  node.replaceChildren();
  put(node, kids);
  return node;
}

export const button = (text, onclick, props) => h('button', { type: 'button', onclick, ...props }, text);
export const mainButton = (text, onclick, props) => h('button.main', { type: 'button', onclick, ...props }, text);
export const linkButton = (text, onclick, props) => h('button.link', { type: 'button', onclick, ...props }, text);

export const select = (options, value, props) => h('select', { value: value ?? '', ...props },
  options.map(([v, text]) => h('option', { value: v }, text)));

export const labelled = (id, label, control) => h('div', null, h('label', { for: id }, label), control);

export const top = (title, text, side) => h('div.top', null, h('div', null, h('h2', null, title), text && h('p', null, text)), side);

export const facts = rows => h('dl.facts', null, rows.filter(Boolean).map(([name, value]) => [h('dt', null, name), h('dd', null, value ?? 'Not recorded')]));

export const figure = (label, value, props) => h('div', null, h('dt', null, label), h('dd', props, value));

export const section = (title, ...kids) => h('section', null, h('h3', null, title), kids);

// On a phone each row becomes a card, and `data-l` puts the column name in front of the value.
export function table(props, columns, rows) {
  const { caption, empty, ...more } = props;
  if (!rows.length) return h('p.hint', { id: more.id }, empty ?? 'Nothing here yet.');
  return h('table.stack', more, caption && h('caption', null, caption),
    h('thead', null, h('tr', null, columns.map(c => h('th', { scope: 'col', class: c.num ? 'num' : null }, c.label)))),
    h('tbody', null, rows.map(row => h('tr', { class: row.off ? 'off' : null }, columns.map((c, i) => {
      const value = c.cell(row) || null;
      return i === 0
        ? h('th.name', { scope: 'row' }, value)
        : h('td.name', { class: c.num ? 'num' : null, 'data-l': value ? c.label : null }, Array.isArray(value) ? h('div', null, value) : value);
    })))));
}

export const message = (title, lines, ...more) => h('div.message', { role: 'alert', tabindex: '-1' },
  h('p', null, h('b', null, title)), lines?.length > 0 && h('ul', null, lines.map(l => h('li', null, l))), more);

export const done = (...lines) => h('div.done', { role: 'status', tabindex: '-1' }, lines.filter(Boolean).map(l => typeof l === 'string' ? h('p', null, l) : l));

export const flagNotes = flags => flags?.length > 0 && h('div.note.space-above', null, h('p', null, h('b', null, 'Please check')), h('ul.plain', null, flags.map(f => h('li', null, f.message))));
