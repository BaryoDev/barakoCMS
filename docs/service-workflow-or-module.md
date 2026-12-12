# A service, a workflow step or a module

Three ways to add behaviour to barakoCMS. They differ in where the code runs and who owns it.

| | Runs | Owned by | Talks to barakoCMS through |
|---|---|---|---|
| Workflow step | inside barakoCMS, after a write | whoever edits the workflow | configuration, no code |
| Module | inside barakoCMS, in the write | whoever ships the module | the module contract, compiled in |
| Service | its own process, anywhere | whoever runs it | signed messages out, the HTTP API back |

## Pick a module when the rule is part of the write

A module is compiled code loaded into the host. Pick it when a write has to be refused, changed or
completed before it is stored: a content hook that rejects a definition using the word it defines, a
capability, a seeded content type, an endpoint that reads tenant data in the same transaction. The
rule lives in the same release and the same tests as the host. See [MODULES.md](../MODULES.md) and
[your first module](your-first-module.md), and `dotnet new barakocms-module`.

Do not pick a module for a rule that changes per client or per country. Every change is a release of
the host.

## Pick a service when the client owns a calculation

A service is a separate program that receives a message and sends a result back. Pick it when the
rules are the client's, change often, or need a language or a library the host should not carry:
night differential and overtime, tax tables, a price list, a call to a system only the client can
reach. It can be deployed, rolled back and tested on its own, and a slow or broken service never
holds up a write in barakoCMS.

The shape is fixed:

1. A workflow's `Publish` step queues a message in the same transaction as the write. Delivery is a
   signed `POST` with retries, so a service that is down only delays the message.
2. The service verifies the signature and timestamp, drops a message id it has seen, computes, and
   writes the result with `POST /api/contents`, using the message id as the `Idempotency-Key`. The
   signature format and the headers are in [webhooks.md](webhooks.md); the key is in
   [idempotency.md](idempotency.md).
3. The result is an ordinary entry. It starts its own workflow, which can send the email.

A step that waits for the service's reply inside the same run is not available. The result comes
back as its own write.

`dotnet new barakocms-service` gives you that service with the verification, the duplicate check and
the write back already in place, tests that need no Docker, and a `compose.yml` that runs barakoCMS,
Postgres and the service together. You write the handler. To check a service against the rules
barakoCMS relies on, run the [conformance pack](service-conformance.md); the template's tests do. The [night differential tutorial](tutorial-night-differential.md) takes it from
the first command to a mail.

A service costs you a process to run and monitor, and a secret and an API key to keep. If the work is
a few field changes after a write, use a workflow step.

## Pick a workflow step when the work is formatting or sending

A workflow is configuration an admin edits. Pick a step when the work is a fixed action after an
event: send an email, call a URL, change a field, build a site. There is no code to deploy and no
secret to hold beyond the one the step uses. Rules that need loops, state or a library do not fit
here.

## How to decide

- Must it refuse or change the write itself? A module.
- Does the client own the rules, or do they change faster than a release? A service.
- Is it one fixed action after an event? A workflow step.
- A service whose rules turn out to be the same for everyone can become a module later. A module that
  keeps changing per client can be split into a service. The message and the write back do not change
  when the code behind them does.
