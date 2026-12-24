// Starts the .NET runtime and hands back the exported C# methods.
// A sandboxed frame has no origin of its own, so module scripts and fetch may be refused there.
// Plain scripts always load, so the same files also ship as base64 in pack/.
{
  const files = window.RUNTIME_FILES;
  const base = new URL('_framework/', document.baseURI).href;
  const chunks = {};
  window.PACK = (name, index, text) => { (chunks[name] ??= [])[index] = text; };

  const addScript = src => new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = src;
    script.onload = resolve;
    script.onerror = () => reject(new Error('Could not load ' + src));
    document.head.append(script);
  });

  const decode = text => {
    const raw = atob(text);
    const bytes = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  };

  const typeOf = name => name.endsWith('.js') ? 'text/javascript' : name.endsWith('.wasm') ? 'application/wasm' : 'application/octet-stream';

  async function start(moduleUrl, loader) {
    const { dotnet } = await import(moduleUrl);
    const { getAssemblyExports, getConfig } = await dotnet.withResourceLoader(loader).create();
    const exports = await getAssemblyExports(getConfig().mainAssemblyName);
    return exports.PhSchool.Demo.Interop;
  }

  async function fromPack(progress) {
    let done = 0;
    progress(0, files.packBytes);
    await Promise.all(files.pack.map(async part => {
      await addScript(part.src);
      progress(done += part.bytes, files.packBytes);
    }));
    const blobs = {};
    for (const name in chunks) blobs[name] = new Blob(chunks[name].map(decode), { type: typeOf(name) });
    // The runtime builds addresses from import.meta.url, and a blob: address cannot be a base.
    for (const name in blobs) if (name.endsWith('.js')) {
      const text = (await blobs[name].text()).replaceAll('import.meta.url', JSON.stringify(base + name));
      blobs[name] = new Blob([text], { type: typeOf(name) });
    }
    const url = name => URL.createObjectURL(blobs[name]);
    return start(url('dotnet.js'), (type, name) => name.endsWith('.js') ? url(name) : Promise.resolve(new Response(blobs[name])));
  }

  async function fromFiles(progress) {
    let done = 0;
    progress(0, files.directBytes);
    return start(base + 'dotnet.js', (type, name) => name.endsWith('.js') ? base + name : (async () => {
      const answer = await fetch(base + name);
      if (!answer.ok) throw new Error('Could not load ' + name);
      const blob = await answer.blob();
      progress(done += blob.size, files.directBytes);
      return new Response(blob, { headers: { 'Content-Type': typeOf(name) } });
    })());
  }

  window.startRules = async progress => {
    const order = self.origin === 'null' ? [fromPack, fromFiles] : [fromFiles, fromPack];
    try {
      return await order[0](progress);
    } catch (first) {
      console.warn('First way of loading failed, trying the other.', first);
      return order[1](progress);
    }
  };
}
