- **A `search-signatures` command prepares the tables of fast public search.** It installs and fills them: one signature
  per entry beside the content table, kept in step by triggers. Nothing changes until you run it, on a new database too, and search does not read the
  signatures yet. `--status` shows where it stands, `--repair` catches up after writes that skipped the triggers, and
  `migrations/6.0.0/rollback-content-search.sql` removes it
  ([docs/migrations.md](docs/migrations.md#fast-search-tables)).
