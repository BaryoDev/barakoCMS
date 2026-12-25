- **A filtered public list is now matched on the list columns too.** Where the database has them, a
  public list with a filter, sort, `near` or `changedSince` also asks for the type, status and
  audience on those columns, so Postgres can use `mt_doc_contents_idx_list` to narrow it by tenant
  and type. Answers do not change for entries saved through the API. A filter that matches little in
  a large type is still slow, because every published entry of the type is still read and compared.
  Nothing more to run on upgrade.
