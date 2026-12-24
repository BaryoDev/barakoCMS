- **An idle pass no longer asks every tenant in turn.** With `Tenancy:DatabaseEnforcement` off, the
  workflow runner, its backlog count, the outbox sender and the build hook sweep now ask the database
  once which tenants have work due, and visit only those. The number of queries stays flat as idle
  tenants are added, though what they read still grows. The runner keeps the answer for up to 5
  seconds, so while it has other work, a tenant that becomes due waits for that and the pass in
  progress before it takes its turn. With enforcement on nothing changes.
