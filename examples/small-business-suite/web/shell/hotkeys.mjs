import { createContext, useContext, useLayoutEffect, useRef } from './ui.mjs';

// Every open dialog is a layer. A shortcut works only on the layer on top, so F9 behind a dialog cannot take a payment.
const layers = [0];
const bound = [];
let nextLayer = 1;

export const Layer = createContext(0);

export function pushLayer() {
  const id = nextLayer++;
  layers.push(id);
  return id;
}
export function dropLayer(id) {
  const at = layers.indexOf(id);
  if (at > 0) layers.splice(at, 1);
}
export const topLayer = () => layers[layers.length - 1];

export function keyName(event) {
  const key = event.key.length === 1 ? event.key.toUpperCase() : event.key;
  return `${event.ctrlKey || event.metaKey ? 'Ctrl+' : ''}${event.altKey ? 'Alt+' : ''}${event.shiftKey && event.key.length > 1 ? 'Shift+' : ''}${key}`;
}

const isTyping = (target) => target?.matches?.('input, textarea, select, [contenteditable="true"]') ?? false;

export function onKeyDown(event) {
  if (event.defaultPrevented || event.isComposing) return;
  const name = keyName(event);
  if (name.length === 1 && isTyping(event.target)) return;
  const hit = [...bound].reverse().find((b) => b.layer === topLayer() && b.name === name);
  if (!hit) return;
  event.preventDefault();
  // A key held down must not pay twice.
  if (!event.repeat) hit.run(event);
}

export function bindKey(name, layer, run) {
  const entry = { name, layer, run };
  bound.push(entry);
  return () => bound.splice(bound.indexOf(entry), 1);
}

export function useHotkeys(map) {
  const layer = useContext(Layer);
  const latest = useRef(map);
  latest.current = map;
  const names = Object.keys(map).filter((name) => map[name]).join(' ');
  // Bound together with the button on the screen: bound after it, a fast F9 would be lost.
  useLayoutEffect(() => {
    const drops = names.split(' ').filter(Boolean).map((name) => bindKey(name, layer, (event) => latest.current[name]?.(event)));
    return () => drops.forEach((drop) => drop());
  }, [names, layer]);
}

if (globalThis.document) document.addEventListener('keydown', onKeyDown);
