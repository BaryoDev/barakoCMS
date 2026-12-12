# MyBarakoService

A service for barakoCMS. A `Publish` workflow step sends it a signed message, it checks the
signature and the timestamp, drops a message id it has already handled, works out a result, and
writes the result back to barakoCMS with the message id as the `Idempotency-Key`.

The example handles one message type, `pay.compute`: it reads `entryId`, `hours` and `rate`, pays
the first eight hours at the rate and the rest at one and a half times it, and creates a `payResult`
entry. Replace the arithmetic in `src/MyBarakoService/PayComputeHandler.cs` with your own.

Not sure a service is what you want? See "Service, workflow step or module" in the barakoCMS docs
(`docs/service-workflow-or-module.md`).

To follow it from this template to a teacher's time out that makes a journal entry and an email, see
the tutorial in the barakoCMS docs (`docs/tutorial-night-differential.md`).

## What is where

| File | What it does |
|---|---|
| `src/MyBarakoService/DeliveryVerifier.cs` | Checks the signature and timestamp the way `docs/webhooks.md` says. |
| `src/MyBarakoService/MessageProcessor.cs` | Verify, drop a repeat, handle, in that order. |
| `src/MyBarakoService/SeenMessages.cs` | The message ids handled so far. In memory. |
| `src/MyBarakoService/PayComputeHandler.cs` | The one handler. |
| `src/MyBarakoService/BarakoResultWriter.cs` | The write back, with `Idempotency-Key`. |
| `tests/MyBarakoService.Tests` | Plain xunit tests. They need no Docker and no barakoCMS. `ConformanceTests.cs` runs the conformance pack. |

## The secret and the API key

Two values are never in a file you commit.

- **`BarakoService__Secret`** is the secret the `Publish` step signs with. The service does not start
  without it. Make one, give it to the service, and put the same value in the step's `Secret`
  parameter:

  ```sh
  export BARAKO_SERVICE_SECRET=$(openssl rand -base64 32)
  ```

- **`BarakoService__ApiKey`** is an API key (it starts `bcms_`) that may create the result content
  type and nothing else. Create it in barakoCMS (see `docs/api-key-service-principals.md`) once the
  API is running, and give it to the service as `BARAKO_SERVICE_API_KEY`.
  If the key is bound to a service principal and its role's Create rule has `writableFields`, the
  list needs the fields the service writes: `EntryId`, `Gross` and `OvertimeHours` (from
  `PayComputeHandler`, sent by `BarakoResultWriter`). A field outside the list answers 403.

Outside compose, set them as environment variables named `BarakoService__Secret` and
`BarakoService__ApiKey`, or in your platform's secret store. Do not put either in
`appsettings.json`.

The other settings are in the `BarakoService` section of `appsettings.json` or the environment:

| Setting | Default | What it does |
|---|---|---|
| `Tenant` | none, required | The tenant this service answers for. Use `default` for a site with one tenant. The service does not start without it, and a message naming another tenant, or none, is refused with 403 or 422. A holder of the secret can sign a body naming any tenant, so this is what stops it. |
| `BarakoUrl` | `http://localhost:5005` | Where barakoCMS answers. A redirect from it is a failed write and is not followed. |
| `ToleranceSeconds` | 300 | How far a delivery's timestamp may be from now, either way. |
| `ResultContentType` | `payResult` | The content type a result is written to. |
| `MaxBodyBytes` | 65536 | The largest body accepted. |
| `WriteTimeoutSeconds` | 8 | How long the write back may take. Keep it under barakoCMS's attempt timeout (`Workflows:Outbound:AttemptTimeoutSeconds`, 10 by default). |
| `RememberHours` | 24 | How long a handled message id is remembered. |
| `MaxRememberedMessages` | 100000 | The most ids held. At the cap the oldest handled id is forgotten early. |

## Run it

```sh
export DB_PASSWORD=$(openssl rand -base64 24)
export JWT_SECRET=$(openssl rand -base64 48)
export BARAKO_SERVICE_SECRET=$(openssl rand -base64 32)

docker compose up -d --build
docker compose logs app    # the admin password is printed once if you did not set ADMIN_PASSWORD
```

barakoCMS is on `http://localhost:5005`. Then:

1. Sign in as `admin` and create the content type `payResult` with the text fields `EntryId`,
   `Gross` and `OvertimeHours`.
2. Create an API key that may create `payResult`, and run
   `export BARAKO_SERVICE_API_KEY=bcms_...` and `docker compose up -d service`.
3. Add a workflow whose action is a `Publish` step:

   ```json
   {
     "type": "Publish",
     "parameters": {
       "Url": "http://service:8080/messages",
       "Topic": "pay",
       "MessageType": "pay.compute",
       "Payload": "{\"entryId\":\"{{id}}\",\"hours\":\"{{data.Hours}}\",\"rate\":\"{{data.Rate}}\"}",
       "Secret": "the value of BARAKO_SERVICE_SECRET"
     }
   }
   ```

   The fields the payload names must be Public on their content type. See `docs/webhooks.md` in the
   barakoCMS repository.

## Test it

```sh
dotnet test --project tests/MyBarakoService.Tests/MyBarakoService.Tests.csproj
```

The tests sign messages the way barakoCMS does and cover a good message, a repeated id, a wrong
signature, an altered body, and a timestamp outside the window. They need no Docker. Keep them when
you change the handler: the repeated-id and bad-signature tests are the ones that catch a handler
that stopped checking.

`ConformanceTests.cs` runs the `BarakoCMS.Service.Conformance` pack against the service as it starts,
with a fake barakoCMS on a loopback port for the write back. Each check is its own test, so a failure
names the rule and says what was sent and what the service answered. The checks are:

| Check | The service has to |
|---|---|
| `valid-delivery-accepted` | answer a correctly signed delivery 2xx and write once |
| `raw-body-is-verified` | check the signature over the bytes received, not over a body parsed and written back out |
| `bad-signature-refused` | refuse a body signed with another secret |
| `tampered-body-refused` | refuse a body changed after it was signed (one digit of `createdAt`) |
| `missing-header-refused` | refuse a delivery with no signature, or no timestamp |
| `stale-timestamp-refused` | refuse a timestamp far in the past, or one that is not a number |
| `future-timestamp-refused` | refuse a timestamp far ahead |
| `inside-window-accepted` | accept a timestamp inside the window |
| `wrong-tenant-refused` | refuse a signed body that names another tenant |
| `duplicate-handled-once` | answer a repeated message id 2xx and write nothing more |
| `concurrent-copy-not-lost` | answer a copy that arrives while the first is being written with a retryable status, not a 409 |
| `retry-after-failure-handled` | answer a failed write with a retryable status, and handle the identical resend that follows, with the same write body |
| `slow-write-answers-in-time` | answer a write that never finishes with a retryable status before barakoCMS gives up on the attempt |
| `write-carries-idempotency-key` | send the message id as the `Idempotency-Key` of the write, with a bearer token |
| `oversized-body-refused` | refuse a body over 64 KB before it is parsed |

A second test sets `BarakoService:RememberHours` to 0, which makes the service forget a handled id at
once, and shows that only `duplicate-handled-once` fails. If you replace `SeenMessages` with a durable
store, keep both tests.

## What barakoCMS does with each answer

| Answer | barakoCMS |
|---|---|
| 200 | The message is delivered. A handled message and a repeat of one both get it. |
| 401, 403, 413, 422 (and any other 4xx except 408, 425 and 429) | A permanent failure. It is not retried. |
| 502, 503 (and any 5xx) | Retried later, with the same message id. |

So a wrong secret (401), a body over `MaxBodyBytes` (413) and a message the handler cannot compute
(422) are not retried. Fix the cause, then send the message again from barakoCMS. A 503 means another copy of the same message is being handled right now, and barakoCMS
sends it again.

The timestamp must be within `ToleranceSeconds` (300) of this service's clock. A clock that is out by
more than that gets every message answered 401, and the messages are dropped as permanent failures. Keep
the clocks of barakoCMS and this service on NTP.

## Before you run more than one copy

`SeenMessages` is in memory. A restart forgets every id, and a second instance does not share it. So a
replay of a signed message within the 300 second window after a restart, or sent to a second instance,
runs the handler again.

What keeps that harmless is only barakoCMS's own `Idempotency-Key` window (`Idempotency:KeyHours`, 24 hours by default): the
write back carries the message id as its key, and barakoCMS answers the repeat with the first write.
That covers the one `POST /api/contents`. A handler that does anything else outside barakoCMS (sends an
email, calls another API, writes to its own database) needs a durable store of message ids, shared by
every instance, in place of `SeenMessages`.

This service is built for barakoCMS BARAKOCMS_VERSION. Its compose file runs that release.
