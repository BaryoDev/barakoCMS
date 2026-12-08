# MyBarakoService

A service for barakoCMS. A `Publish` workflow step sends it a signed message, it checks the
signature and the timestamp, drops a message id it has already handled, works out a result, and
writes the result back to barakoCMS with the message id as the `Idempotency-Key`.

The example handles one message type, `pay.compute`: it reads `entryId`, `hours` and `rate`, pays
the first eight hours at the rate and the rest at one and a half times it, and creates a `payResult`
entry. Replace the arithmetic in `src/MyBarakoService/PayComputeHandler.cs` with your own.

Not sure a service is what you want? See "Service, workflow step or module" in the barakoCMS docs
(`docs/service-workflow-or-module.md`).

## What is where

| File | What it does |
|---|---|
| `src/MyBarakoService/DeliveryVerifier.cs` | Checks the signature and timestamp the way `docs/webhooks.md` says. |
| `src/MyBarakoService/MessageProcessor.cs` | Verify, drop a repeat, handle, in that order. |
| `src/MyBarakoService/SeenMessages.cs` | The message ids handled so far. In memory. |
| `src/MyBarakoService/PayComputeHandler.cs` | The one handler. |
| `src/MyBarakoService/BarakoResultWriter.cs` | The write back, with `Idempotency-Key`. |
| `tests/MyBarakoService.Tests` | Plain xunit tests. They need no Docker and no barakoCMS. |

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

Outside compose, set them as environment variables named `BarakoService__Secret` and
`BarakoService__ApiKey`, or in your platform's secret store. Do not put either in
`appsettings.json`.

The other settings are in the `BarakoService` section of `appsettings.json`: `BarakoUrl`,
`ToleranceSeconds` (300, either side of now), `Tenant` (refuse messages for any other tenant),
`ResultContentType` and `RememberHours`.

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

## Before you run more than one copy

`SeenMessages` is in memory, so a restart forgets it and a second copy does not share it. A repeat
that gets past it is still harmless as long as the write back is one `POST /api/contents` with the
message id as its `Idempotency-Key`, because barakoCMS answers the repeat with the first write. If the
handler does more than that one write, keep the message ids in a table in your own database.

This service is built for barakoCMS BARAKOCMS_VERSION. Its compose file runs that release.
