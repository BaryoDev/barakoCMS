/** The same store as if no balance had ever been kept, so that everything is counted again, however much it is. */
export const plainly = (store) => new Proxy(store, {
  get(target, name) {
    if (name === 'definition') return (type) => (type === 'keptBalance' ? undefined : target.definition(type));
    if (name === 'list') return (type, query = {}) => target.list(type, query.limit === undefined ? { ...query, upTo: Infinity } : query);
    const value = Reflect.get(target, name, target);
    return typeof value === 'function' ? value.bind(target) : value;
  },
});
