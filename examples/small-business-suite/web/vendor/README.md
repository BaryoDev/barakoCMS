# Vendored libraries

Kept here so the client needs no build step and no network. Import them through `../shell/ui.mjs`, never directly, so there is one
copy of Preact in the page.

| File | From the npm registry | Licence |
| :--- | :--- | :--- |
| `preact.mjs` | preact 10.29.8, `dist/preact.mjs` | MIT, `LICENSE-preact.txt` |
| `preact-hooks.mjs` | preact 10.29.8, `hooks/dist/hooks.mjs` | MIT, `LICENSE-preact.txt` |
| `htm.mjs` | htm 3.1.1, `dist/htm.mjs` | Apache-2.0, `LICENSE-htm.txt` |

Two edits, both mechanical: `from"preact"` in the hooks file is `from"./preact.mjs"`, because a browser cannot resolve a bare name
without an import map, and the source map comments are removed, because the maps are not here.

Package integrity as published:

- preact 10.29.8: `ej2aVZ+vZ8WO7tvlQWRM9N63A0KzF9q4mWJfDUHgYaIofWY9hu74QdnQrjoPMmZi2/nZ5gN0bJCQF49xQqx09Q==` (sha512)
- htm 3.1.1: `983Vyg8NwUE7JkZ6NmOqpCZ+sh1bKv2iYTlUkzlWmA5JD2acKoxd4KVxbMmxX/85mtfdnDmTFoNKcg5DGAvxNQ==` (sha512)

Preact stays on the 10 line, the one this client is written and tested against. To update: `npm pack`
the new version, copy the same files, repeat the two edits, change this page, run `node tests/browser/shell.spec.mjs`.
