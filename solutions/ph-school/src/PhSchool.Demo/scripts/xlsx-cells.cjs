// Compares two .xlsx files without the C# code that made one of them. Every part must be the same, byte for
// byte, except the cells of a sheet. Returns those cells, and says whether anything around them changed.
const zlib = require('node:zlib');

function parts(file) {
  const end = file.lastIndexOf(Buffer.from('PK\x05\x06', 'latin1'));
  const found = new Map();
  for (let i = 0, at = file.readUInt32LE(end + 16); i < file.readUInt16LE(end + 10); i++) {
    const [name, extra, comment] = [28, 30, 32].map(o => file.readUInt16LE(at + o));
    const start = file.readUInt32LE(at + 42);
    const body = start + 30 + file.readUInt16LE(start + 26) + file.readUInt16LE(start + 28);
    const data = file.subarray(body, body + file.readUInt32LE(at + 20));
    found.set(file.toString('utf8', at + 46, at + 46 + name), file.readUInt16LE(at + 10) === 0 ? data : zlib.inflateRawSync(data));
    at += 46 + name + extra + comment;
  }
  return found;
}

const CELL = /<c\b([^>]*?)(?:\/>|>(.*?)<\/c>)/gs;
const cells = xml => new Map([...xml.matchAll(CELL)].map(([, attributes, inner]) => [/\br="([A-Z]+\d+)"/.exec(attributes)[1], { style: /\bs="(\d+)"/.exec(attributes)?.[1], inner: inner ?? '' }]));
// The XML is written out again, so the space inside a closed tag and the first line may differ.
const around = xml => xml.replace(CELL, '').replace(/^\uFEFF?<\?xml.*?\?>\s*/s, '').replace(/\s+\/>/g, '/>');
const plain = xml => xml.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&');

exports.compare = (blank, copy) => {
  const [before, after] = [parts(blank), parts(copy)];
  const changed = {};
  const other = [...before.keys(), ...after.keys()].filter(name => !before.has(name) || !after.has(name));
  let compared = 0;
  for (const [name, data] of before) {
    if (!after.has(name) || data.equals(after.get(name))) continue;
    if (!/^xl\/worksheets\/sheet\d+\.xml$/.test(name)) { other.push(name); continue; }
    const [old, now] = [data.toString(), after.get(name).toString()];
    if (around(old) !== around(now)) other.push(name + ' around its cells');
    const [was, is] = [cells(old), cells(now)];
    for (const at of new Set([...was.keys(), ...is.keys()])) {
      compared++;
      if (was.get(at)?.inner === is.get(at)?.inner && was.get(at)?.style === is.get(at)?.style) continue;
      if (was.has(at) && (was.get(at).inner || was.get(at).style !== is.get(at)?.style)) other.push(`${name} ${at} was not an empty cell, or changed its style`);
      changed[at] = plain(is.get(at)?.inner ?? '');
    }
  }
  return { compared, changed, other };
};
