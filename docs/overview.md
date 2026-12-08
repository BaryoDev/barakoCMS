# Overview

`GET /api/overview` is the rule-based "Today at a glance": counts with a prior period, the items that
need a person, and the health strip. It exists so every client reads one set of facts. There is no AI
here. The rules are in `barakoCMS/Features/Overview/OverviewRules.cs`, one function each.

Any signed-in caller may ask, and so may a `monitor:read` key (it acts as its owner, so the owner's
capabilities decide the parts). A part the caller cannot read is `null`, never zero. Everything is
for the caller's tenant, and every number is a count or a capped list.

## Range

`GET /api/overview?range=24h|7d|30d|90d` sets how far back the three counts that look back go:
`counts.failedRuns`, `counts.bounces` and `counts.signIns`. Each is `{ current, prior }`, where
`current` covers the range up to now and `prior` the same length before it. With no `range` the
answer is the `24h` one, exactly as before. Any other value, including `7D` or an empty string,
answers 400 with `Range must be one of: 24h, 7d, 30d, 90d.` on `range`.

A row created exactly at the start of the range counts as current, not prior.

The rest does not move with the range, because it says what is true now: `workflows` (`runs24h` and
the success rate stay the last 24 hours), `health`, `needsYou` (the `workflows.failing` item still
reads the last 24 hours) and `counts.publishesDue` (the next 24 hours).

What a long range costs: `failedRuns` counts runs by status and creation time, `signIns` counts the
tenant's `auth.login.succeeded` audit events by creation time (the tenant and time index finds the
rows, the action is checked on each), and
`bounces` is the email module's own count. All three are counts, never loaded rows, and none is
capped. At `90d` the prior period reaches back 180 days. Two limits on what the prior period can
show:

- `WorkflowRunRetentionService` removes runs, failed ones after 90 days by default, so on a
  deployment with retention on, a `90d` `prior` for `failedRuns` is short or zero.
- Audit events have no retention, so `signIns` reads as far back as the tenant has them, and a busy
  tenant pays for 180 days of that tenant's audit events at `90d`.

## Response

| Field | Needs | Meaning |
| --- | --- | --- |
| `verdict` | | `ok`, `warn` or `bad`: the worst status among the parts the caller sees |
| `headline` | | `All systems normal`, or `1 warning` (`1 problem` when any is bad) |
| `generatedAt` | | when it was read |
| `counts.publishesDue` | content read | scheduled entries due in the next 24 hours, overdue ones included. `prior` is null, since a publish clears its time when it runs |
| `counts.failedRuns` | `view_workflow_runs` | failed and partially failed runs in the range (24 hours by default), and the same length before it |
| `counts.bounces` | `manage_email_settings` and an email module | bounces in the range, and the same length before it |
| `counts.signIns` | `view_audit_log` | successful sign-ins to the tenant in the range, and the same length before it |
| `workflows` | `view_workflow_runs` | `runs24h`, `successRate`, `verdict` and `summary`, the same facts as `GET /api/workflows/health` |
| `health` | `view_monitoring` | `verdict` and `items`: API (with `version`, left out for an API key), Database (with `ms`), Storage, Runner, and Mail (only with `manage_email_settings` as well) |
| `needsYou` | | items the caller may see, worst first then by id: `id`, `severity`, `text`, `ref`, `resolvable` |

A count is `{ current, prior }`, so a client can write "+12% vs prior" or "3 fewer". `ref` is
`{ kind, id }`. The kinds are `mailBounces`, `workflowRuns`, `content` and `runner`.

Storage is the disk space health check. Mail is left out of `health.items` when no email module
reports bounces, and `counts.bounces` is null: with no data it is not called ok.

## Rules

| Function | Result |
| --- | --- |
| `Api` | always ok, carries the version |
| `Database` | the Database health check, and warn from 500 ms, bad from 2000 ms |
| `Storage` | the Disk Space health check |
| `Runner` | the Workflow Projection health check. Not ok also adds the `runner.stalled` item |
| `Mail` | warn while any bounce is unresolved, otherwise ok ("Delivering.") |
| `Bounces` | item `mail.bounces` (warn, resolvable) while any bounce is unresolved |
| `FailedRuns` | item `workflows.failing` when the 24 hour workflow verdict is not ok, with that verdict as severity |
| `OverduePublishes` | item `content.overdue` (warn) for entries still scheduled 5 minutes past their time |
| `Verdict` | the worst of the statuses |
| `Headline` | the count of rules that are not ok |

The workflow verdict is `WorkflowHealthRules`, shared with `GET /api/workflows/health`: ok at 90
percent and up, warn at 70, otherwise bad, and ok when nothing has finished.

## Resolving

`POST /api/overview/items/{id}/resolve` (needs `manage_email_settings`) clears a resolvable item.
For `mail.bounces` it marks every unresolved bounce of the tenant resolved, including any that arrived after the page loaded (it clears what is unresolved at the time of the click), so the next read shows
Mail delivering, no item, and a verdict that no longer counts it. An unknown or non-resolvable id,
or a deployment with no bounce source, answers 404. A key cannot call it.

## Bounce sources

Bounce data comes from `IMailBounceSource` (in `BarakoCMS.Abstractions`), which an email module
registers. The core stores nothing. Without one, Mail and bounces are left out.

## Reading the items from a module

A module that wants the same needs-you items as the page (a mobile shell, a digest mailer) injects
`INeedsYouSource` from `BarakoCMS.Abstractions` and calls
`ReadAsync(tenant, capabilities, ct)`. It needs no request. The source opens its own session on the
tenant and returns `NeedsYouEntry(Id, Severity, Text, RefKind, RefId, Resolvable)` in the same order
as `GET /api/overview`. `GET /api/overview` uses the same source code, so the two cannot disagree.

Each item is included only if the capabilities passed hold what the endpoint asks for:

| Item | Needs |
| --- | --- |
| `workflows.failing` | `view_workflow_runs` |
| `runner.stalled` | `view_monitoring` |
| `mail.bounces` | `manage_email_settings`, and a registered `IMailBounceSource` |
| `content.overdue` | a set that holds `*` |

`content.overdue` appears only for a set that holds `*`, because the route reads it through the
content read check that a narrower set cannot pass. This is deliberate. A user with a per-type read
rule or a branch sees the item on the page and not from the source, because a capability string cannot
carry per-type rules or branches. The source grants less than the route, never more. A set that holds
`*` counts every type, with no branch scope.

Get the set from `ICapabilityResolver` (`ForPrincipalAsync` or `ForUserAsync`) rather than building
one by hand.

The reads are counts and capped lists (at most 5000 scheduled entries per source) with no writes, so
polling every minute on every replica is safe.
