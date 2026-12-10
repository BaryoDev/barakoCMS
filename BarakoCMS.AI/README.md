<div align="center">
  <img src="https://raw.githubusercontent.com/BaryoDev/barakoCMS/master/assets/icon.png" width="96" height="96" alt="BarakoCMS.AI logo" />
  <h1>BarakoCMS.AI</h1>
  <p><em>Semantic (vector) search over published content, and a completion client for other modules. Self-hosted unless you set a hosted key.</em></p>
</div>

---

Adds meaning-based search to barakoCMS. A query for "coffee brewing" finds a post titled "how to
pull a good espresso" even though they share no words, because both are compared as embeddings
rather than as text.

Embeddings are produced by a **self-hosted model, Ollama by default**, so content is never sent to
a third-party service and semantic search needs no API key. That stays true until you set a hosted
completion key (see "Completion client" below).

The API lists this module as `AI` (the module's `Name`). The NuGet package is `BarakoCMS.AI`. They are
the same module.

## Enable it

```sh
dotnet add package BarakoCMS.AI
```

```csharp
builder.Services.AddBarakoCMS(builder.Configuration);

var app = builder.Build();
app.UseBarakoCMS();
```

The package reference plus a restart is the install. `AddBarakoCMS` finds every module in the
application's dependency context, and `BarakoCMS:Modules:Enabled` decides which of them run
(`BarakoCMS__Modules__Enabled=AI`). Unset, every referenced module runs and the API logs
one warning saying so. To name it by hand instead, put
`modules.Add(new BarakoCMS.AI.AiModule())`
in the `AddBarakoCMS` callback; discovery skips a type the host already added. See `MODULES.md` in
the repository.


## What it will and will not index

The boundaries are deliberate, because a search index is an easy place to leak something:

- Indexes **only fields explicitly marked Public** in the content type's schema.
- Searches **only Published content whose document sensitivity is Public**.
- A Sensitive or Hidden document is never embedded, so it cannot surface through a similarity
  search even by accident.

## Endpoints

| Method & path | Purpose | Access |
|---|---|---|
| `GET  /api/public/{type}/semantic?q=` | Semantic search within a content type | Anonymous |
| `POST /api/ai/index/{type}` | Index the first 500 entries of a type, in id order, and say whether there are more | `Admin` / `SuperAdmin` |
| `POST /api/ai/reindex` | Index the entries of a type, or of every type, in the background | `Admin` / `SuperAdmin` |
| `GET  /api/ai/reindex/{id}` | How far a reindex got | `Admin` / `SuperAdmin` |
| `GET  /api/ai/index/{type}` | What is indexed for a type, under which model, and how old it is | `Admin` / `SuperAdmin` |

## Configuration

```json
{
  "Ai": {
    "Enabled": true,
    "EmbeddingBaseUrl": "http://localhost:11434",
    "EmbeddingModel": "nomic-embed-text",
    "SemanticSearchScanLimit": 1000
  }
}
```

`SemanticSearchScanLimit` caps how many stored embeddings one search reads for a type when the
application ranks them, which it does on a host without pgvector 0.8.0 or later and until the vectors
table is ready. The default, 1000, is twice what one index run writes. A type with more embeddings than
the limit is searched over that many only, and the response says so with `"truncated": true`. It does not
cap the ranking in the database (see below), and it still caps how many entries a `filter[...]` may match.

## Ranking in the database

With pgvector 0.8.0 or later in the database, search ranks in Postgres in one statement and the scan
limit does not apply to the ranking. The ranking is exact: every visible entry of the tenant and type
is a candidate, the nearest come back first, and entries at the same distance come back in id order.
The cost of a search grows with the number of embeddings the tenant has for that type. No approximate
index is built in this release. The module prepares this in the background after start, creates nothing without the extension, and never
runs `CREATE EXTENSION`. A host without pgvector keeps ranking in the application, and nothing about
the routes or the response changes. `docs/deploy-in-production.md` in the barakoCMS repository lists
the steps.

`EmbeddingDimensions` (`Modules:AI:EmbeddingDimensions`, default 768, 1 to 2000) is the length of the
vectors your model makes. nomic-embed-text makes 768. It names the table, so a model with another
length gets a table of its own and the old one is left as it is. A model that makes another length
keeps working as before, ranking the stored documents in the application, until the setting is changed
to its length and the host restarted. The copy at start takes the stored documents of that length, so
nothing is indexed again unless the model changed.

## Limits on semantic search

The route is anonymous and each search embeds the query and, with pgvector, ranks every indexed entry of
the tenant and type. Three limits bound what that can cost. Their settings are under `Modules:AI` (the
older `Ai` section works the same way) and are listed in `docs/configuration.md` in the barakoCMS
repository.

- **Rate.** 60 searches a minute per client address (`SemanticSearchPermitLimit` and
  `SemanticSearchWindowSeconds`), on top of the host's global limit. Lower the first for a tenant with
  a lot of indexed content. The address is the real client only when `ForwardedHeaders:Enabled` is on and
  the proxy is named. Behind a proxy with it off, every visitor shares one address and so one bucket of 60
  a minute for the whole site.
- **Time.** `SemanticSearchTimeoutSeconds` is not set by default, so the database reads of a search run
  with the connection string's command timeout (30 seconds unless it says otherwise). Set it, 1 to 300,
  to shorten that for these reads only. A read that reaches the command timeout, set or not, is cancelled
  in the database and the search answers 503 with `Retry-After: 30`. Nothing is cached. A full connection
  pool or an unreachable server answers 500, as before. A server that accepts the connection and then
  never answers looks like a read timeout and answers 503.
- **Concurrency.** `SemanticSearchMaxConcurrentPerTenant` and `SemanticSearchMaxConcurrent` are how many
  searches may read the database at once, for one tenant and for the process. Both are 0 by default, which
  is off. A search holds a place only while it reads the database after its embedding call (the filter
  read, the ranking and the check for a stale index, or on a host without pgvector the read of the stored
  vectors). It waits for a place up to `SemanticSearchQueueSeconds` (default 2, 0 to 30, 0 refuses at
  once), oldest first, with room for four times the number of places. A full queue or an ended wait
  answers 429 with `Retry-After: 1`. Before the embedding call a search is refused at once when no place is
  free and the queue is full. That check is advisory and can race, so a search that passes it can still
  be refused afterwards, having made its call. Otherwise the limits do not bound embedding calls, which
  only the per-address rate above limits, as before. The numbers are per process, not per cluster. A
  per-tenant number above the process number acts as the process number, and a tenant at its number
  refuses its own visitors' searches until one finishes.

For a public site, 4 per tenant and 8 for the process, with a time limit of 5 for a large type, are the
advised values (see `docs/deploy-in-production.md`).

The cost of one search grows with the number of indexed entries of the type, so a large type is where
these settings matter. The rate limiter also answers 429, with its own text.

## Reindexing

`POST /api/ai/index/{type}` indexes at most 500 entries of a type, the first by id, and answers
`"more": true` when the type has others. `POST /api/ai/reindex` indexes them all. Send `{ "type": "article" }`
for one type, or `{}` for every content type of the tenant. It answers 202 with a job and a `Location` to read
it at. The job reads 50 entries after its cursor, embeds them, and writes their vectors with the moved cursor in
one transaction, so each Published, Public entry it reaches is indexed once and none twice, and a job that stopped,
a restart included, goes on from where it stopped. An entry created or published at an id the job has already
passed is not read, so start another reindex for it. An entry with no public text is skipped and counted, and does
not fail the job. A batch for which the embedding backend, asked for a vector, gives none at all fails the run,
and the queue tries it again with backoff. A batch that takes longer than half the queue's lease fails the same way. Entries that stopped being Published and Public while the job ran
are not stored.

One reindex runs per tenant. Asking for what the running job already does answers 200 with that job and
`"joined": true`. Asking for anything else answers 409. A job that has not moved for 30 minutes no longer holds the
place: the next start marks it failed and begins a new one. Until a start does, its state still reads running or
queued. A `type` that is there and empty answers 400, and leaving it out means every type.

`GET /api/ai/index/{type}` counts the entries of the type that are Published and Public: how many have a vector
under each model, how many were edited after their vector was written, how many have none, and how many carry a
model other than the configured one. Search answers 409 for a type only while none of its entries has a vector
under the configured model. Once some do, entries that still carry another model are left out of the results until
they are indexed again. It also says where search ranks, `database` or `application`. That comes from the table's state and the length of
the newest stored vectors, with no call to the embedding backend, so it reflects the last index run and not a live
probe of the model. Ranked in the application, and on a host without pgvector, it counts the stored documents,
which carry no model. All three routes need the
`manage_search_index` capability, and they read the caller's tenant only.

Jobs are kept in `mt_doc_ai_reindex_jobs` (`migrations/6.0.0/ai-reindex-jobs.sql`). A job holds its type names,
cursor and counts, and no entry text and no vector.

## Completion client

`ICompletionClient` lets another module ask a model for text through one interface. Nothing in barakoCMS
or in this module calls it yet, and it is off by default. It is registered with the rest of the module,
and a module that wants it takes `ICompletionClient` from the container.

```json
{
  "Modules": {
    "AI": {
      "Enabled": true,
      "Completion": {
        "Enabled": true,
        "Provider": "Ollama",
        "OllamaModel": "llama3.2",
        "TimeoutSeconds": 30,
        "MaxInputChars": 20000,
        "MaxOutputChars": 8000
      }
    }
  }
}
```

A request is a system block, a data block and a max length. The data block is sent inside `<data>` tags
and the model is told to treat it as data. The reply carries `Text`, `Provider` and `Model`, so a caller
can print which provider and model produced it.

The size cap, the output cap and the timeout live in the client. A call over a cap, past the timeout,
with completion off, or that the provider fails throws a `CompletionException` whose `Reason` says which.
It never throws an HTTP exception.

**What leaves the instance.** With the default `Ollama` provider, requests go to `EmbeddingBaseUrl`, your
own server. Setting `Provider` to `OpenAI` and `Completion:OpenAIKey` sends the system block and the data
block of every completion call to `api.openai.com`. Setting `Provider` to `Anthropic` and
`Completion:AnthropicKey` sends them to `api.anthropic.com` (model `claude-sonnet-5-5` unless
`AnthropicModel` says otherwise). A hosted provider with no key makes no call at all. Keep the keys in
environment variables or a secret store. The client never logs or returns them, and the module declares
no configuration keys for `GET /api/modules/{name}/configuration` to show.

## Filters

Semantic search takes the delivery list's `filter[field][op]=value` parameters, with the same
Public field rule and the same caps (see `docs/delivery-api.md` in the barakoCMS repository):

```text
GET /api/public/news/semantic?q=flood+warning&filter[Category][eq]=advisory
```

The filter runs before ranking. The entries that match are read first, up to
`SemanticSearchScanLimit`, and only their embeddings are ranked. When more entries match than the
limit, the response sets `"truncated": true`, whichever way the ranking runs. A filter on a field that is not Public, an unknown
field or operator, a sixth filter and a value over 256 characters each return 400.

The module ships **inert**: without `Ai:Enabled` (`Modules:AI:Enabled` in a module-scoped host) it registers and does nothing, so adding the
package cannot change how an existing site behaves. Point `EmbeddingBaseUrl` at your own Ollama
instance. Keep it on a private network — an embedding endpoint
exposed publicly is an open compute endpoint for anyone who finds it.

## Part of barakoCMS

This is an optional module for [barakoCMS](https://github.com/BaryoDev/barakoCMS), an open-source
headless CMS for .NET 10. Every module is published under the `barakocms-module` tag, so a single
search on nuget.org returns the whole set.

Contributions are welcome — including a module icon or other design work. See
[CONTRIBUTING.md](https://github.com/BaryoDev/barakoCMS/blob/master/CONTRIBUTING.md).

Licensed under [MIT](LICENSE).

If barakoCMS is useful to you, a star on the [repository](https://github.com/BaryoDev/barakoCMS) helps other people find it.
