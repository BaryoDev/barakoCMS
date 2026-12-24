/** The cells of a CSV file, row by row. Quoted cells may hold commas, quotes and new lines. */
export function readCsv(text) {
  const rows = [[]];
  let cell = '';
  let quoted = false;
  const source = text.replace(/^\uFEFF/, '').replace(/\r\n?/g, '\n');
  const end = () => { rows.at(-1).push(/^'[=+\-@]/.test(cell) ? cell.slice(1) : cell); cell = ''; };
  for (let i = 0; i < source.length; i++) {
    const c = source[i];
    if (quoted) {
      if (c === '"' && source[i + 1] === '"') { cell += '"'; i++; } else if (c === '"') quoted = false; else cell += c;
    } else if (c === '"') quoted = true;
    else if (c === ',') end();
    else if (c === '\n') { end(); rows.push([]); } else cell += c;
  }
  end();
  return rows;
}
