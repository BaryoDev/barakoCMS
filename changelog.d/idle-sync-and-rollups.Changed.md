- **Collection syncs and rollup sweeps skip tenants with nothing to do.** With
  `Tenancy:DatabaseEnforcement` off, a sync pass visits only tenants with an enabled sync, and a
  rollup tick only tenants with a rollup field or an unfinished sweep. Each pass asks for them in one
  query. With enforcement on nothing changes.
