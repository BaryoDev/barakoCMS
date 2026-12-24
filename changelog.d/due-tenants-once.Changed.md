- **An idle pass no longer asks every tenant in turn.** With `Tenancy:DatabaseEnforcement` off, the
  workflow runner, its backlog count, the outbox sender and the build hook sweep now ask the database
  once which tenants have work due, and visit only those. With enforcement on
  they still visit every tenant. Listing the tenants no longer loads their whole documents.
