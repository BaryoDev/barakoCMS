- **Some background passes no longer load every tenant document.** The shared tenant partition list,
  the collection sync and the rollup sweep now ask the database for slugs only. Which tenants are
  left out does not change.
