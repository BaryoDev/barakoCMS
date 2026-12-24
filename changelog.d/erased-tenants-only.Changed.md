- **The tenant list no longer loads every tenant document.** A background pass that leaves erased
  tenants out now asks the database for their slugs only. Which tenants are visited does not change.
