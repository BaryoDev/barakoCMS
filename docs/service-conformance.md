# Service conformance pack

`BarakoCMS.Service.Conformance` checks a service that receives messages from a `Publish` workflow
step. It sends the service signed, stale, altered, repeated and oversized deliveries, reads each
reply the way barakoCMS does, and counts what the service wrote back. A failed check names the rule,
the request that was sent and the status that came back.

It is a developer tool, not a module. It needs no barakoCMS package and no test framework. It works
against a service on the same machine, in the same process or another process, so a service
written in another language can be checked from a .NET test project. The fake barakoCMS the service
writes to listens on 127.0.0.1, so a service on another host or in a container cannot reach it. The service from `dotnet new barakocms-service` runs it in its own tests. Until a
client library exists, that service's code is what "a handler written for barakoCMS" means here.

## What a reply means

barakoCMS reads the reply to a delivery in one of three ways (see [webhooks.md](webhooks.md) and
[service-workflow-or-module.md](service-workflow-or-module.md)):

- **Accepted**: a 2xx. The message is delivered and never sent again.
- **Refused**: a 4xx other than 408, 425 and 429. The message is wrong, and it is not sent again.
  The pack also requires that a refused delivery wrote nothing.
- **Retryable**: a 5xx, 408, 425 or 429, a timeout, or a dropped connection. The message is sent
  again with the same message id. Inside one attempt barakoCMS resends the same request, timestamp
  and signature included. A later attempt, from the outbox, has a fresh timestamp and signature.

## The checks

The pack gives each delivery a fresh message id, clears the fake barakoCMS first, and runs the
checks one after another. A check passes when the service does what the last column says.

| Check | What is sent | Passes when |
|---|---|---|
| `valid-delivery-accepted` | a correctly signed delivery | Accepted, and one write to barakoCMS |
| `raw-body-is-verified` | a signed body that is indented, has CRLF line ends and a `\u00e9` escape | Accepted. A service that parses the body and writes it back out before it checks the signature fails here |
| `bad-signature-refused` | a body signed with another secret | Refused |
| `tampered-body-refused` | a signed body with the last digit of `createdAt` changed afterwards | Refused |
| `missing-header-refused` | one delivery with no `X-Barako-Signature`, one with no `X-Barako-Timestamp` | both Refused |
| `stale-timestamp-refused` | a correctly signed delivery stamped two tolerances in the past, and one stamped `abc` | both Refused |
| `future-timestamp-refused` | a correctly signed delivery stamped two tolerances ahead | Refused |
| `inside-window-accepted` | a correctly signed delivery stamped half a tolerance in the past | Accepted |
| `wrong-tenant-refused` | a correctly signed delivery whose body names the tenant `other-tenant-x` | Refused |
| `duplicate-handled-once` | the same message id twice, with a fresh timestamp and signature each time | both Accepted, and one write in all |
| `concurrent-copy-not-lost` | a copy of a message while the first copy's write is held open, then the first copy's write fails | the copy gets a retryable status (a refusal such as 409 is permanent and fails), and the message ends with one successful write after a retry |
| `retry-after-failure-handled` | a delivery whose write to barakoCMS fails with 503, then the identical request again (same timestamp and signature) | the first is Retryable, the second Accepted with one successful write, and both writes carry the same body |
| `slow-write-answers-in-time` | a delivery whose write to barakoCMS never answers | Retryable before `AttemptTimeout`, and the same id sent again is Accepted with one successful write |
| `write-carries-idempotency-key` | a correctly signed delivery | every write to `POST /api/contents` has `Idempotency-Key` equal to the message id and a bearer token |
| `oversized-body-refused` | a correctly signed, valid body of `OversizeBytes`, padded with spaces before the closing brace so the message is unchanged | Refused (any permanent refusal, not only 413) before `AttemptTimeout`, and no write |

One write per message id is strict. A service that writes twice under one `Idempotency-Key` and
relies on barakoCMS to fold them fails `duplicate-handled-once`, because the fake barakoCMS does
not fold them.

## Using it

```csharp
await using var sink = await FakeBarako.StartAsync();   // start the service with its barakoCMS URL set to sink.Url

var report = await ServiceConformance.RunAsync(serviceClient, new ConformanceOptions
{
    Secret = "the secret the service verifies with",
    Tenant = "default",
    MessageType = "pay.compute",
    Payload = { ["entryId"] = "e-1", ["hours"] = "10", ["rate"] = "100" },
    Sink = sink,
});

report.AssertPassed();   // throws ConformanceFailedException listing each failed check
```

`serviceClient` is an `HttpClient` for the service: `factory.CreateClient()` for an in-process
service, or one with the base address of a deployed one. `report.Results` has one entry per check
(`Id`, `Passed`, `Skipped`, `Detail`).

To get one row per check in a test framework, run one check at a time:

```csharp
[Theory, MemberData(nameof(CheckIds))]
public async Task The_service_keeps_the_rule(string id)
{
    var report = await ServiceConformance.RunAsync(client, options, only: [id]);
    report.AssertPassed();
}
```

`ServiceConformance.CheckIds` lists the ids. The service template's `ConformanceTests.cs` does this.

| Option | Default | |
|---|---|---|
| `Path` | `/messages` | The route the service receives deliveries on. |
| `Secret` | required | The secret the service verifies with. Use a test value. |
| `Tenant` | `default` | The tenant the service answers for. |
| `MessageType` | required | The message type the service handles. |
| `Payload` | required | A payload the service's handler accepts. |
| `Sink` | required | The `FakeBarako` the service writes to. |
| `Tolerance` | 300 seconds | The timestamp window the service accepts, either way. |
| `AttemptTimeout` | 10 seconds | How long barakoCMS waits for one attempt (`Workflows:Outbound:AttemptTimeoutSeconds`). |
| `OversizeBytes` | 65537 | The size of the oversized body: one byte over 64 KB. Null skips the check. |
| `Clock` | system clock | A service running on a fake clock needs the same clock here. |
| `Skip` | none | Check ids with the reason. A skipped check is reported as skipped, with the reason, never as passed. |

An id in `Skip` or `only` that is not a check is an error, so a typo cannot skip nothing.

## The fake barakoCMS

`FakeBarako` listens on a loopback port (127.0.0.1) and records every request. It answers
`POST /api/contents` with 201 and every other request with 404. `FailNext(status)` answers the next write with a status, `HoldNext()` keeps the next write
open until `Release()` or until the service gives up on it, and `Reset()` clears everything. The pack
resets it before each check. It does not replay a write for a repeated `Idempotency-Key`.

## What it cannot see

- Work that does not go through a write to barakoCMS: a service that sends an email or writes to its
  own database cannot be counted by the fake. Its `POST /api/contents` writes are all the pack sees.
- A service that reads from barakoCMS before it writes, or writes with another route or verb. The fake
  answers 404 to everything except `POST /api/contents`, so such a service fails
  `valid-delivery-accepted` for a reason it cannot change here.
- A second instance, or a restart. An in-memory store of message ids passes here and still repeats work
  after a restart or across two instances.
- The content of the write. The pack checks that it happens, how often, its key and bearer, and that the
  retried write has the same body as the failed one (barakoCMS answers 422 to a different body under the
  same key). It does not look at anything else in it.
- The reply to a waiting run (`{{callback.url}}`). The template does not implement it yet, so there is
  no check for it.
- Timing is real time. `slow-write-answers-in-time` waits as long as the service's write timeout, which
  has to be shorter than `AttemptTimeout`, and `concurrent-copy-not-lost` has to send its copy before
  that timeout ends. Leave a few seconds between the two, as the template's tests do (a 3 second write
  timeout under an 8 second `AttemptTimeout`).
- A skipped check proves nothing. A run in which no check passed, because every check was skipped or
  none was asked for, is not a pass and `AssertPassed` throws. In a per-check test, take a skipped id
  out of the test data instead of skipping it.

## Keeping it in step with barakoCMS

The pack signs with its own copy of the recipe in [webhooks.md](webhooks.md), and reads the same
header names. Tests in this repository fail if the core's signature or header names stop matching the
pack's. It is versioned on its own, not with the core.
