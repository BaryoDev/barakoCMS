// Where a store keeps its records: key and value pairs, written all together or not at all.
//
//   await load()                       -> [[key, value]]
//   await commit({ put: [[key, value]], remove: [key] })
//   await clear()

/** Keeps nothing past the page. A copy goes in and out, as with a real database. */
export class MemoryPersistence {
  #records = new Map();

  async load() {
    return structuredClone([...this.#records]);
  }

  async commit({ put = [], remove = [] }) {
    const copies = structuredClone(put);
    for (const key of remove) this.#records.delete(key);
    for (const [key, value] of copies) this.#records.set(key, value);
  }

  async clear() {
    this.#records.clear();
  }
}

const RECORDS = 'records';

const settled = (request) => new Promise((resolve, reject) => {
  request.onsuccess = () => resolve(request.result);
  request.onerror = () => reject(request.error);
});

/** One tab at a time: two tabs would each number and check against a copy the other does not see. */
export class IndexedDbPersistence {
  #name;
  #factory;
  #locks;
  #alone = null;
  #database = null;

  constructor(name, { factory = globalThis.indexedDB, locks = globalThis.navigator?.locks } = {}) {
    this.#name = name;
    this.#factory = factory;
    this.#locks = locks;
  }

  async load() {
    if (this.#locks) await (this.#alone ??= this.#holdAlone());
    const store = (await this.#open()).transaction(RECORDS).objectStore(RECORDS);
    const [keys, values] = await Promise.all([settled(store.getAllKeys()), settled(store.getAll())]);
    return keys.map((key, index) => [key, values[index]]);
  }

  async commit({ put = [], remove = [] }) {
    await this.#write((store) => {
      for (const key of remove) store.delete(key);
      for (const [key, value] of put) store.put(value, key);
    });
  }

  async clear() {
    await this.#write((store) => store.clear());
  }

  async #write(work) {
    const transaction = (await this.#open()).transaction(RECORDS, 'readwrite', { durability: 'strict' });
    const done = new Promise((resolve, reject) => {
      transaction.oncomplete = () => resolve();
      transaction.onerror = () => reject(transaction.error);
      transaction.onabort = () => reject(transaction.error);
    });
    work(transaction.objectStore(RECORDS));
    await done;
  }

  #holdAlone() {
    return new Promise((resolve, reject) => {
      this.#locks.request(`store:${this.#name}`, { ifAvailable: true }, (lock) => {
        if (!lock) throw new Error('This program is already open in another tab of this browser. Use that tab, or close it and reload this one.');
        resolve();
        return new Promise(() => {});
      }).catch(reject);
    });
  }

  async #open() {
    if (this.#database) return this.#database;
    const request = this.#factory.open(this.#name, 1);
    request.onupgradeneeded = () => request.result.createObjectStore(RECORDS);
    this.#database = await settled(request);
    this.#database.onversionchange = () => {
      this.#database.close();
      this.#database = null;
    };
    return this.#database;
  }
}
