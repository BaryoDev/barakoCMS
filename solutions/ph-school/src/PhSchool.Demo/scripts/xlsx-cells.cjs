// Compares two .xlsx files without the C# code that made one of them. Every part must be the same, byte for
// byte, except the cells of a sheet and what earlier editors left in the blank. Returns the cells that were
// filled, the cells that were emptied, the parts that only lost a name, and anything else that changed.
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
// XML reads a line end of two characters as one.
const tidy = xml => around(xml).replaceAll('\r\n', '\n').replace(/<([\w:]+)([^<>]*)><\/\1>/g, '<$1$2/>');
const empty = (xml, ...tags) => tags.reduce((text, tag) => text.replace(new RegExp(`<${tag}>[^<]*</${tag}>`, 'g'), `<${tag}/>`), xml);
const texts = xml => [...xml.matchAll(/<si>.*?<\/si>|<si\s*\/>/gs)].map(([text]) => plain(text).replaceAll('\r\n', '\n'));

function onlyLostNames(name, old, now) {
  if (name === 'xl/sharedStrings.xml') {
    const [was, is] = [texts(old), texts(now)];
    return was.length === is.length && was.filter((text, i) => text !== is[i]).length === 1 && was.every((text, i) => text === is[i] || is[i] === '');
  }
  let expected = old;
  if (name === 'docProps/core.xml') expected = empty(old, 'dc:creator', 'cp:lastModifiedBy');
  if (name === 'docProps/app.xml') expected = empty(old, 'Company', 'Manager', 'HyperlinkBase');
  if (name === 'xl/workbook.xml') expected = old.replace(/<mc:AlternateContent\b(?:(?!<\/mc:AlternateContent>).)*absPath.*?<\/mc:AlternateContent>/s, '');
  if (/^xl\/comments\d+\.xml$/.test(name)) {
    const authors = [...old.matchAll(/<author>([^<]+)<\/author>/g)].map(([, author]) => author);
    expected = authors.reduce((xml, author) => xml.replaceAll(author, ''), old);
  }
  return expected !== old && tidy(expected) === tidy(now);
}

const plain = xml => xml.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&');

exports.compare = (blank, copy) => {
  const [before, after] = [parts(blank), parts(copy)];
  const changed = {};
  const emptied = [];
  const lostNames = [];
  const other = [...before.keys(), ...after.keys()].filter(name => !before.has(name) || !after.has(name));
  let compared = 0;
  for (const [name, data] of before) {
    if (!after.has(name) || data.equals(after.get(name))) continue;
    if (!/^xl\/worksheets\/sheet\d+\.xml$/.test(name)) { (onlyLostNames(name, data.toString(), after.get(name).toString()) ? lostNames : other).push(name); continue; }
    const [old, now] = [data.toString(), after.get(name).toString()];
    if (around(old) !== around(now)) other.push(name + ' around its cells');
    const [was, is] = [cells(old), cells(now)];
    for (const at of new Set([...was.keys(), ...is.keys()])) {
      compared++;
      if (was.get(at)?.inner === is.get(at)?.inner && was.get(at)?.style === is.get(at)?.style) continue;
      if (was.get(at)?.inner && is.has(at) && !is.get(at).inner && was.get(at).style === is.get(at).style) { emptied.push(`${name} ${at}`); continue; }
      if (was.has(at) && (was.get(at).inner || was.get(at).style !== is.get(at)?.style)) other.push(`${name} ${at} was not an empty cell, or changed its style`);
      changed[at] = plain(is.get(at)?.inner ?? '');
    }
  }
  return { compared, changed, emptied, lostNames: lostNames.sort(), other };
};
