import { useMemo } from '../../shell/kit.mjs';

const NOT_YET = () => new Promise(() => {});

/**
 * For the `find` of a SearchPicker that has its list as `options`: while the list is still being read, what is typed waits for it, and so does Enter.
 * Without this, Enter pressed early finds nobody and offers to add somebody who is in the list. Once it is read there is no `find`.
 */
export const useWhileReading = ({ loading, error }) => useMemo(() => {
  if (loading) return NOT_YET;
  return error ? () => Promise.reject(error) : undefined;
}, [loading, error]);
