import { $, h } from './dom.js';
import { hasUnsaved } from './work.js';

const LONG = 12;
const MANY_COLUMNS = 9;
const plain = node => node?.textContent.trim().replace(/\.$/, '');

// Paper has no heading that stays in sight, so a long table says on each of its pages whose it is.
function whose(table) {
  const title = $('view').querySelector('h2');
  const chosen = [...$('view').querySelectorAll('.sub button[aria-current=true], .top select')].map(e => e.selectedOptions ? plain(e.selectedOptions[0]) : plain(e));
  return [plain(title), plain(title?.parentElement.querySelector('p')), ...chosen, plain(table.caption)].filter((said, i, all) => said && all.indexOf(said) === i).join(', ');
}

function toPaper() {
  toScreen();
  if (document.activeElement.type === 'date') document.activeElement.blur();
  const tables = [...$('view').querySelectorAll('table')].filter(t => t.tHead && !t.parentElement.closest('table'));
  for (const table of tables.filter(t => t.rows.length > LONG)) table.tHead.prepend(h('tr.again', null, h('td', { colspan: table.tHead.rows[0].cells.length }, whose(table))));
  document.documentElement.classList.toggle('broad', tables.some(t => t.tHead.rows[t.tHead.rows.length - 1].cells.length > MANY_COLUMNS));
  if (hasUnsaved()) $('view').prepend(h('p.message.space-below', { id: 'not-saved' }, 'Printed before everything typed here was saved.'));
}

function toScreen() {
  document.documentElement.classList.remove('broad');
  for (const node of document.querySelectorAll('tr.again, #not-saved')) node.remove();
}

window.addEventListener('beforeprint', toPaper);
window.addEventListener('afterprint', toScreen);
