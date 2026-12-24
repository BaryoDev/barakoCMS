- **Collection syncs and rollup sweeps skip tenants with nothing to do.** With
  `Tenancy:DatabaseEnforcement` off, a sync pass visits only tenants with an enabled sync, and a
  rollup tick only tenants with a rollup field or an unfinished sweep. Each pass asks for them in one
  query. A tenant with rollups is still checked on every tick, even when its sweep is done for the day.
  A rollup added to a tenant that had none can now be swept the same day. A tenant with no rollups no
  longer gets the unknown time zone warning from the sweep, unless it is the only partition. With
  enforcement on nothing changes.
