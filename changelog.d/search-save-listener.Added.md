- **Saving an entry now writes its search signature.** This happens only after you run `search-signatures` and restart
  the API, in the same transaction as the entry. An install that never ran the command does nothing new. Search is not
  faster yet, because it does not read the signatures until a later change
  ([docs/migrations.md](docs/migrations.md#fast-search-tables)).
