# BarakoCMS.Service.Conformance

A conformance pack for a service that receives messages from a barakoCMS `Publish` workflow step.
It sends the service signed, stale, altered, repeated and oversized deliveries, reads the replies the
way barakoCMS does, and says which rule the service broke and what it answered.

It has no test framework and no barakoCMS package. It works against a service on the same machine or
in the same process, since the fake barakoCMS it writes to listens on 127.0.0.1.

```sh
dotnet add package BarakoCMS.Service.Conformance
```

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

There are 15 checks: a valid delivery, the raw body, a wrong or missing signature, a tampered body,
stale, future and in-window timestamps, a wrong tenant, a repeated message id, a copy that arrives
while the first is still running, a retry after a failed write, a write that never answers, the
`Idempotency-Key` on the write back, and an oversized body. `ServiceConformance.CheckIds` lists them.

The service from `dotnet new barakocms-service` runs the pack in its own tests.

The checks, the options and what the pack cannot see are in
[docs/service-conformance.md](https://github.com/BaryoDev/barakoCMS/blob/master/docs/service-conformance.md).
