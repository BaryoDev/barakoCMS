import { h } from './dom.js';

// Gives a file the server made to the person. `name` holds no child's name, since it stays in the list of downloads.
export async function saveFile(response, name) {
  const url = URL.createObjectURL(await response.blob());
  const link = h('a', { href: url, download: name });
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export const PRIVATE_FILE = 'It holds private records, so keep it only where your school keeps such files.';
