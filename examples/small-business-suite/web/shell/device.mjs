// What the place this page runs in allows. A sandboxed frame ignores print and downloads without an error, so it cannot be tried and caught.
export function framed(win = globalThis.window) {
  try { return win.self !== win.top || win.origin === 'null'; } catch { return true; }
}

export async function copyText(text, area = null) {
  // A frame is refused the clipboard with a warning in the console, so there only the marked text is copied.
  if (!framed()) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch { /* the marked text is next */ }
  }
  if (!area) return false;
  area.focus();
  area.select();
  try { return document.execCommand('copy'); } catch { return false; }
}

/** False when this place does not let a page save a file. */
export function downloadText(name, text, type = 'text/csv;charset=utf-8') {
  if (framed()) return false;
  const url = URL.createObjectURL(new Blob(['\uFEFF', text], { type }));
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
  return true;
}

const PAPER = { A4: '@page { size: A4; margin: 14mm; }', '80mm': '@page { size: 80mm auto; margin: 3mm; }' };

/** False when this place does not let a page print. */
export function printNode(node, size) {
  if (framed() || typeof window.print !== 'function') return false;
  const root = document.createElement('div');
  root.id = 'print-root';
  root.append(node.cloneNode(true));
  const style = document.createElement('style');
  style.textContent = PAPER[size] ?? PAPER.A4;
  document.head.append(style);
  document.body.append(root);
  const clean = () => { root.remove(); style.remove(); window.removeEventListener('afterprint', clean); };
  window.addEventListener('afterprint', clean);
  try { window.print(); return true; } catch { clean(); return false; }
}
