import { h, render, Fragment, createContext, createRef, cloneElement, Component } from '../vendor/preact.mjs';
import htm from '../vendor/htm.mjs';

export const html = htm.bind(h);
export { h, render, Fragment, createContext, createRef, cloneElement, Component };
export {
  useState, useEffect, useLayoutEffect, useMemo, useRef, useCallback, useContext, useReducer, useId, useErrorBoundary,
} from '../vendor/preact-hooks.mjs';
