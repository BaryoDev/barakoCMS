# Workflow runs and how long they are kept

Every time a workflow fires it leaves a `WorkflowRun` behind: what it decided to do, every attempt at
each action, and how each went. They accumulate at the rate content is published times the number of
actions per workflow, so something has to remove them.

## The two windows

Failures are kept longer than successes, because they are interesting for longer. A run that
succeeded answers "did that go out" for a while. A run that failed is interesting until somebody
deals with it.

```json
{
  "Workflows": {
    "Retention": {
      "Succeeded": 7,
      "Failed": 90
    }
  }
}
```

Both are in days and both are the defaults, so a deployment that sets neither gets seven and ninety.
`Workflows:Retention:Enabled` turns the sweep off entirely, and then runs accumulate.

`PartiallyFailed` is kept on the failure window, not the success one. A run where the post went out
and the email did not holds a thing nobody has dealt with, which is the case the longer window is
for. `Cancelled` is kept on the failure window too: it holds an action that was stopped, and
whoever asks why wants it for as long as a failure.

**Zero or less keeps that class forever.** That reading was chosen deliberately, because "0 days"
reads as "delete immediately" just as naturally, and a setting whose two plain readings are opposite
should not be settled by a default. Keeping is the direction a mistake can be recovered from.

## What is never removed

A run that is `Pending`, `Running` or `Parked` (waiting on a `Wait` step) is never removed, whatever its age. That is a rule rather than a
consequence of the windows: a run whose provider has been unreachable for a fortnight is still an
email somebody is waiting for, and a window would otherwise delete the work rather than the record of
it.

If runs are piling up in `Pending`, the runner is not keeping up or is switched off
(`Workflows:RunnerEnabled`). Retention is not the thing to reach for.

Webhook deliveries keep their own log with its own window, `Webhooks:DeliveryLogRetentionDays`.
See `docs/webhooks.md`.

## How many actions run at once

A node runs one action at a time unless it is told otherwise. Every action is a call to a third
party, so at two seconds per webhook that is half an action a second per node, and a bigger machine
does not change it.

```json
{
  "Workflows": {
    "RunnerConcurrency": 4
  }
}
```

`Workflows:RunnerConcurrency` is how many actions one node may have in flight at once. The default
is 1. It takes 1 to 20, and a value outside that range stops the API from starting, with an error
that names the setting. Twenty is the number of due runs a pass reads per tenant.

What to know before raising it:

- **The bound is per node.** The worst case against one provider is the setting times the number of
  nodes: three nodes at 4 is twelve calls to the same provider in flight at once. Set it from the
  provider's rate limit, not from the node's cores. A provider that starts answering 429 turns the
  extra calls into retries.
- **The actions of one run still run in order, one at a time.** "Post, then email, then tweet" stays
  a sequence. Only actions of different runs overlap.
- **Runs no longer finish in the order they were queued.** At 1, a node works through a tenant's
  runs oldest first, so two runs for the same entry reach a receiver in the order they fired. Above
  1 they can be in flight together and arrive either way round. Several nodes already had this.
- **Two runs that write the same entry can collide.** Two workflows on one event, each with an
  `UpdateField` on the entry that triggered them, can be claimed in the same pass. Both load the
  entry, one write is refused, and that action spends one of its five attempts and waits out its
  backoff. It succeeds on the retry. Several nodes at 1 already behave this way.
- **Tenants share the slots.** A pass hands them out one per tenant in turn, so a tenant with a
  long queue gets a second slot only after every other tenant with due work has had one.
- **A pass waits for all of its actions before it claims again.** One slow action holds the other
  slots of its pass empty until it ends, so throughput is the bound divided by the slowest action
  of each pass, not by the average. The slowest action of any tenant sets the length of the pass
  for every tenant.
- **Custom actions run side by side.** Above 1, actions of different runs execute at the same time
  in one process, so a custom action that keeps state outside its own instance has to be safe for
  that.
- Each action in flight uses a database connection while it loads the entry and records the
  outcome, so the setting also has to fit the connection pool.

When a node stops, the actions it has in flight are cancelled and the node waits for them to end,
the same as with one. An attempt whose outcome was not recorded stays `Running` under its lease and
is taken again, by any node, when the lease ends five minutes after it was claimed.

A takeover counts as an attempt, so an action that keeps stopping its node ends at the attempt
limit of five, recorded as `Unknown`. Only an action that passes the idempotency key on, or derives
its own ids from it, is run again: Request, Webhook, CreateEntry, CreateContent, CreateTask,
UpdateField, Publish, BuildHook and ForEach. That does not make the repeat harmless: a receiver that
ignores the key, or a build provider, may still act twice. CreateTask takes its entry's id from the
key, so a rerun after the first try committed finds that task and reports success, and makes no
second one. A task that was erased is not found, so a rerun or a manual retry after the erasure makes
it again under the same id. Email, SMS, Conditional and Transition do not pass it on, so a takeover
of one ends it as `Unknown` without a second call, and a person can run it again by hand. A custom
action is treated the same way unless it returns true from `HonoursIdempotencyKey`.

The attempt number an action is given does not move on a takeover, so UpdateField still finds the
marker its lost try wrote and applies the change once. A run ended this way halts the actions
behind it when the action is set to halt, and tells the failure handlers, as any other ending does.
An undo whose lease ran out is counted and ended the same way. The `attempts` value the API serves
for an action or an undo now counts a lost try, so it can be higher than the number of tries that
finished. The takeover count itself is stored on the run and is not served.

## Retries inside one attempt

A reset socket or one 503 during a deploy should not cost a whole durable attempt and its backoff.
Outbound calls from the `Webhook` and `Request` actions, and the other calls made through the
outbound HTTP client (connector token grants, the OIDC backchannel), get a small retry inside the
attempt. The runner still owns retry across attempts; this sits inside one. It uses
[Carom](https://github.com/BaryoDev/Carom).

What is tried again:

| Failure | Tried again |
| --- | --- |
| Connection not opened, name not resolved | yes, any method |
| 408, 429, 503 | yes, any method |
| Timeout, 502, 504, connection lost mid-exchange | only GET, HEAD, OPTIONS, PUT, DELETE, a request with an `Idempotency-Key` header, or a webhook |
| Any other status, a blocked address, a TLS failure | no |

A webhook counts as safe to resend because every try carries the same `X-Barako-Delivery` id, and
the `Idempotency-Key` when the runner supplied one, so a receiver that took the first try can tell
the second is the same delivery.

A `Retry-After` up to `MaxRetryAfterSeconds` is waited for. A longer one ends the tries, and the
answer goes back to the action, which fails the attempt as retryable.

Each tenant has a breaker per destination host. After `BreakerFailures` failed calls among the last
`BreakerWindow` within `BreakerSamplingSeconds`, that tenant's calls to that host are refused without
being sent for `BreakerOpenSeconds`, then one probe is let through. A 429, and an answer asking to
wait longer than `MaxRetryAfterSeconds`, never count: on a shared host they are usually one
account's quota, and another tenant on the same host is not affected. A refused call fails the
attempt as retryable, with an error that names the host and nothing else from the URL, so the
durable queue comes back later rather than adding to the load on a provider that is down. Breakers
are kept for at most 1,000 tenant and host pairs; past that the least recently used tenth is
dropped, and a dropped pair starts again with a closed breaker.

Email is retried inside the attempt only when the provider throws `EmailNotSentException`, which
it does only when the message cannot have left. There is no idempotency key to make a second send
safe, so every other failure is sent once and recorded as `Unknown`, not retried, and email has no
breaker. A not-sent failure that outlasts its tries is a `Failed` attempt and is retried later, as
before. SMS cannot tell not-sent from sent, so a provider failure is always recorded as `Unknown`
and sent once. A failed Halt-policy email ends `Unknown`, so it no longer starts compensation, which
only a `Failed` action does.
`Retries` sets how many more tries a send that was not taken gets, cut to fit the lease: each
provider says how long a not-sent try can take (`MaxNotSentDuration`), and every try running that
long, plus the waits between them, must stay within 80% of the shorter of the runner's 5 minute
lease and `Jobs:LeaseSeconds`. SMTP's bound is three `TimeoutSeconds` (90 s by default), so with the defaults it gets one more try. A provider that
gives no bound is sent once. With `EmailSendTimeoutSeconds` set, that limit covers every try and all
of `Retries` is used.

| Provider | Not sent, so tried again | Everything else, sent once |
| --- | --- | --- |
| SMTP | Any failure to connect or log in: DNS, a refused connection, the TLS handshake, no STARTTLS, a refused login. A 4xx or 5xx answer to MAIL FROM or RCPT TO. | A refused DATA (MailKit reports it the same way as a refusal after the whole message), a dropped connection or a timeout during the send |

The SMTP failure still leaves the relay's own exception out, because it can carry the relay
password. `EmailSendTimeoutSeconds` is off by default, so a large attachment over a slow relay still
sends. When it is set it covers every try and the waits between them. When it fires during a send,
the attempt is recorded as unknown and not retried, because the message may already have gone; when
it fires between tries, after a send that was not taken, the attempt fails as retryable.

| Setting | Default | |
| --- | --- | --- |
| `Workflows:Outbound:Retries` | 2 | Tries after the first. 0 sends once. |
| `Workflows:Outbound:AttemptTimeoutSeconds` | 10 | One HTTP try, up to the response headers |
| `Workflows:Outbound:BaseDelayMilliseconds` | 200 | Floor of the jitter between tries |
| `Workflows:Outbound:MaxDelaySeconds` | 2 | Ceiling of the jitter between tries |
| `Workflows:Outbound:MaxRetryAfterSeconds` | 5 | Longest `Retry-After` waited for |
| `Workflows:Outbound:BreakerFailures` | 5 | 0 turns the breakers off |
| `Workflows:Outbound:BreakerWindow` | 10 | |
| `Workflows:Outbound:BreakerSamplingSeconds` | 60 | |
| `Workflows:Outbound:BreakerOpenSeconds` | 30 | |
| `Workflows:Outbound:EmailSendTimeoutSeconds` | 0 | One email send. 0 is no limit. |

The longest one HTTP call can spend here is every try running to its timeout plus every wait at
its ceiling: 44 seconds with the defaults. The outbound client's own timeout is that plus 30
seconds for a buffered response body, 74 seconds. The slowest action is a connector request, which
can make four calls (a token grant, the send, a second grant after a 401, and the resend): 208
seconds with the defaults, since each grant also has its own 30 second deadline. The host refuses
to start when the slowest action, or the email send timeout, is more than 80% of the shorter of the
runner's 5 minute lease and `Jobs:LeaseSeconds`, because an action that runs past its lease is run
again by another node.

Before 4.7.0 the outbound client used the standard .NET resilience handler, which made up to four
tries and also retried a 500, and a POST after a timeout. The defaults here make one try fewer and
retry neither.

## Stopping a chain at a failure

By default a failed action does not stop the ones after it. "Post, then email, then tweet" is three
independent things, the tweet still goes out when the mail server is down, and the run reads
`PartiallyFailed`.

A chain is different: if the journal entry fails, filing the document and adjusting stock should not
go ahead as though it had worked. Each action of a workflow takes `onFailure`, `Continue` or `Halt`.
Left out or sent as `null` it is `Continue`, and so is every action saved before the setting
existed. Any other value is refused with a 400, where the API used to ignore the field.

```json
{
  "actions": [
    { "type": "Webhook", "parameters": { "Url": "https://ledger.example.com/entries" }, "onFailure": "Halt" },
    { "type": "Webhook", "parameters": { "Url": "https://stock.example.com/adjust" } }
  ]
}
```

What `Halt` does:

- **Nothing after the action runs until it has succeeded.** While it waits on a retry, the actions
  after it wait too. A `Continue` action in the same position lets them run in the meantime.
- **Once it fails for good, the actions after it that have not run become `Skipped`.** That is a
  failure that is not retried, or the fifth failed attempt. Each skipped action carries `haltedBy`,
  the ordinal of the action that stopped it, and the run is finished: `Failed` if nothing of it
  succeeded, `PartiallyFailed` otherwise.
- **`Unknown` halts as well.** A timeout does not say whether the step happened, and the steps after
  it would run as though it had.
- **An action skipped because the content was deleted does not halt.** It did not fail.
- **Actions before the halting one are not touched.** One of them still waiting on its own retry
  keeps it.

`POST /api/workflow-runs/{id}/actions/{ordinal}/retry` on the action that halted the run is the
resume: fix the cause, retry it, and the actions it skipped are queued again behind it. They run
once it succeeds, and are skipped again if it fails again. The audit entry of that retry carries
`resumedActions`, the number it queued again. Retrying one of the skipped actions on its own answers
409, because that would run it past the failure.

The policy is copied onto a run when the workflow fires, like the action's parameters, so a run
already queued keeps the policy it was queued with. It applies to a workflow's own actions. The
children of a `Conditional` have no policy of their own: the `Conditional` succeeds or fails as one
action, and its own `onFailure` decides what follows. A workflow that puts `onFailure` on a child
is refused when it is saved.

A node on a version before this one does not know the policy. It runs past a failed or waiting
`Halt` action, and when it writes a run it drops `onFailure` and `haltedBy` from it, so a halted
run retried through such a node can end `Succeeded` with actions that never ran. That is true
during a rolling upgrade and after a rollback alike. Finish the rollout before saving a workflow
that uses `Halt`, and before rolling back past this version, change those workflows back or wait
for their runs to finish.

## Passing a value from one action to the next

An action can return outputs, and a later action of the same run can read them. A custom action
returns them from either `RunAsync` overload with `WorkflowActionResult.Success(outputs)`; it
overrides `RunAsync(WorkflowContext, ct)` to read the outputs of earlier actions, and still
implements `RunAsync(parameters, content, ct)`, which every action must have. None
of the built-in actions returns any except `Query`, which returns the first row of a saved query (docs/connectors.md, "The Query workflow step").

The workflow says which outputs are kept, per action, in `capture`:

```json
{
  "actions": [
    { "type": "Lookup", "capture": ["total", "reference"] },
    { "type": "Email", "parameters": { "To": "{{data.Email}}", "Subject": "Order {{actions.0.reference}}", "Body": "Total {{actions.0.total}}" } }
  ]
}
```

`{{actions.N.name}}` reads the output `name` of the action at position N, counting from zero. Only
outputs named in that action's `capture` are kept on the run, and only those can be read. Everything
else the action returned is dropped before the run is written, so a credential or an address in a
provider's response never reaches the database (D37). An action keeps at most 20 outputs, a name is
letters, digits and underscores, and a value longer than 2000 characters is not kept: the attempt's
`error` says which.

A kept output is substituted after the action's own placeholders are resolved, encoded the way the
parameter it lands in is encoded, and it is never read as a placeholder itself. Only a reference
written in the workflow is read: an entry value that holds `{{actions.0.name}}` is sent as that text. It is read only as
it is: a format such as `| upper` is not applied. It is not read inside a `Conditional`'s branches.

When the output is not there, because the earlier action has not succeeded or does not capture that
name, the reading action fails and is retried like any other failure, so an action set to `Continue`
can wait for an earlier one still on its own retry. Saving a workflow warns about a reference to an
action that does not run first or a name it does not capture.

Kept outputs are served on each attempt as `outputs` in `GET /api/workflow-runs`, except those of a
`Query` step, which are entry values read as another user and are never served. They are deleted
with the run when its retention window ends.

## Undoing what a run did

An action can declare what undoes it, in `compensate`: one action, with its own type and
parameters, checked on save the way an action is. A `Conditional` is not accepted there. Nothing is
declared by default, because not everything can be undone: an SMS cannot be unsent. In this example
both types are custom actions a module registers:

```json
{ "type": "PostInvoice", "capture": ["invoiceId"], "onFailure": "Halt",
  "compensate": { "type": "VoidInvoice", "parameters": { "InvoiceId": "{{actions.0.invoiceId}}" } } }
```

A run is rolled back in two cases. When an action set to `Halt` fails for good, if any action of the
workflow declares a compensation; a workflow that declares none halts exactly as before, and its
halted action can still be retried. And when an operator abandons it with
`POST /api/workflow-runs/{id}/abandon`, which needs `retry_workflow_actions` because the
compensations go out to third parties. An action that ended `Unknown` starts nothing on its own: it
may have arrived, so an operator decides between retrying it and abandoning the run.

Rolling back cancels what has not started, then undoes each action that succeeded, one at a time and
the last first, under the same retries, leases and backoff as an action. A compensation has its own
idempotency key, the action's key with `-undo` on the end, is handed `CompensationOf` with the
position of the action it undoes, and can read that action's captured outputs, which is how it names
the thing to undo. It runs even when the entry has been deleted since.

Each attempt in `GET /api/workflow-runs` carries `compensation` once the run is rolled back:
`Succeeded`, `Failed`, `Unknown`, `Cancelled`, or `NotDeclared` for an action that succeeded and
declares nothing that undoes it. The run carries `compensation`: `Compensating` while one is waiting
or in flight, `Compensated` when every action that succeeded was undone, and `Incomplete` when any
was not, so a run that is half applied says so. A run being rolled back reads `Running`, and its
actions cannot be retried. Cancelling it stops the compensations that have not started, and leaves
it `Incomplete`. Abandon is refused with 409 for a run nothing of which succeeded, for one that finished
with every action succeeded, while an action is in flight, for a run already rolled back or cancelled, and for a workflow switched off or deleted.

## Running a workflow on a schedule

A workflow with the `schedule` trigger carries a 5-field cron expression in `schedule` and a zone in
`scheduleTimeZone`: `tenant` (the `TimeZone` in the site settings, UTC when there is none) or an IANA
id such as `Asia/Manila`. A save checks both, and answers with `nextDueTimes`, the next five due
times in UTC. The sweep that publishes scheduled content (one timer, once a minute) starts the runs.

A run carries `{{schedule.at}}`, the time it was due, and `{{schedule.previousAt}}`, the due time
before it, so "yesterday" is worked out from when the run was due and not when it ran. The due time
is claimed in the database, so two API instances or a restart start one run for it.

`scheduleCatchUp` decides what happens for due times that passed while no host was running:

| Value | Runs started |
|---|---|
| `once` (default) | One, for the latest missed time |
| `each` | One per missed time, oldest first, for the latest 24 at most. Older ones are dropped, not caught up later |
| `skip` | None for a missed time. A time within five minutes of the sweep still counts as on time |

At a daylight saving change a due time that does not exist in the zone runs at the next valid minute
(`30 2 * * *` in `America/New_York` runs at 03:00 on the spring day), and a fixed local time that
occurs twice runs once, at the first. An expression that matches every hour or minute still runs
for each hour or minute that passes.

Switching a workflow off (see below) stops its due times without deleting the schedule. Switching it
back on counts from that moment, so the times it was off are not caught up.

## What runs a workflow

A workflow can name its executor in `executor`. Left out, or null, it is the built-in runner, which is
what every workflow has always used, and a workflow and its runs read exactly as before. Only the
built-in runner exists in this release, so a save naming anything else is refused with 400. The field
is there so a later executor can take only the workflows pointed at it and leave every other one
alone: routing, not replacement.

A run copies the executor when it is queued and shows it as `executor` in `GET /api/workflow-runs`,
null for the built-in runner. The built-in runner claims only its own runs. Whatever another
executor does, it keeps the run document current under the invariants the built-in runner keeps:
attempts advance in `ordinal` order, only the holder of a lease writes an outcome, a timeout is
`Unknown` and is not retried on its own, the idempotency key of an attempt is stable across retries,
only captured outputs are written, compensations run last first, and a cancelled or switched off run
starts nothing more.

## Changing a workflow

`PUT /api/workflows/{id}` (capability `manage_workflows`) replaces a workflow with the definition
sent, in the same shape `POST /api/workflows` takes, and validates it the same way: an unknown action
type, a missing required parameter or a trigger the content type does not declare is a 400 and
nothing is saved. It is a full update, so a field left out takes the create's default (`enabled`
left out switches the workflow on). The response carries `warnings` as a create does, and the change
is written to the audit log as `workflow.updated`.

Credentials are write-only, so a console never has them to send back. An action sent back
unchanged, in the same position, of the same type and with every parameter as the API returned it,
keeps its stored credentials (`Secret`, `ApiKey`, a password, a token), and an unchanged
Conditional keeps its children's too. A credential stays with the destination it was given for, so
an action that changed (a new URL, or another action moved into its place) and leaves a credential
out is refused with a 400 naming it: send it again, or send it blank to clear it. A changed
Conditional branch is taken as sent. An action's `compensate` is kept or refused on the same rule,
against the compensation stored in the same position. Runs already queued keep the actions they were
queued with.

## Stopping a workflow or a run

Three requests, all behind `manage_workflows`, each written to the audit log.

`PUT /api/workflows/{id}/enabled` with `{ "enabled": false }` switches a workflow off. It starts no
more runs, on any trigger. Runs it had already queued are cancelled by the runner as it reaches
them, which for a run waiting on a backoff is when the wait ends, and switching the workflow back on
does not bring them back. A workflow saved before the flag existed is on. While a workflow is off, a
retry of one of its failed actions answers 409: the runner would cancel the run where it should run
it. Switch the workflow on, then retry.

`DELETE /api/workflows/{id}` deletes a workflow and cancels its queued runs in the same transaction.
It cancels at most 200 runs. A workflow with more than that queued is refused with a 409: switch it
off first, let the runner cancel them, then delete it. Its finished runs stay as history, and a
retry of one of their actions answers 409, so a deleted workflow sends nothing more. A delete and a
retry of one of the workflow's runs take turns: a retry that arrives during the delete waits and is
then refused, and a delete that arrives during a retry waits and cancels the attempt the retry
queued. A run that finishes while the delete is under way keeps the status it finished with. One gap
is left:
a run queued by an event in the instant between the delete reading the queue and committing is not
cancelled, and executes once with the actions it copied. Switching the workflow off before deleting
it closes that.

`POST /api/workflow-runs/{id}/cancel` stops one run. Every action that has not started becomes
`Cancelled`, which always means the action never went out. An action that is running is left,
because its request is already with the third party: it finishes and records its outcome as it
happened, nothing after it starts, and if it failed it is not tried again. An action that was
claimed by a node that then went quiet, so its lease ran out with no outcome, becomes `Unknown`: it
may have gone out. The run reads `Cancelled` once nothing of it is in flight, whatever its actions
did. A run that has finished cannot be cancelled, and an action of a cancelled run cannot be retried.
Both answer 409. Cancelling a run that is already stopped and still has an action out changes
nothing and records nothing.

A cancel and the runner claiming the same run cannot both be saved. If the runner got there first the
cancel answers 409 and can be sent again for what is left.

## Waiting for an entry

A `Wait` step parks the run until an entry reaches a lifecycle state, until a field of an entry changes or equals a value, until a link for a transition of an entry is confirmed, until a polled outside job is finished, or until a deadline passes. It is how a workflow says "send the reminder, then wait two days for the approval, and escalate if it never comes" without writing a loop.

A `Webhook` step can do the same, with the address in its body: see [A `Webhook` step](#a-webhook-step).

```json
{ "Type": "Wait", "Parameters": {
    "Until": "EntryState", "State": "Approved", "Timeout": "48h",
    "OnTimeout": "[{\"Type\":\"Email\",\"Parameters\":{\"To\":\"admin@example.com\",\"Subject\":\"Still waiting\",\"Body\":\"No decision yet.\"}}]" } }
```

| Parameter | |
| --- | --- |
| `Timeout` | Required. A whole number and `m`, `h` or `d`: `30m`, `48h`, `7d`. At least 1 minute and at most 30 days. A save naming more is refused with a 400, and so is one with no unit. |
| `Until` | Required. The trigger. Core ships `EntryState`, `EntryField`, `ActionLink` and `Poll`. `GET /api/workflows/actions` lists the step with these parameters. |
| `State` | Required for `EntryState`. A state the entry's content type declares. |
| `Field`, `Equals` | `Field` is required for `EntryField`, and `Equals` is optional. See [Waiting for a field](#waiting-for-a-field). |
| `Transition` | Required for `ActionLink`. A transition the entry's content type declares. See [Waiting for a link](#waiting-for-a-link). |
| `Request`, `Job`, `Interval`, `Status`, `Done`, `Failed`, `Pending` | For `Poll`. See [Polling a stored request](#polling-a-stored-request). |
| `Target`, `ContentType` | The entry to watch. Leave `Target` out to watch the entry the run is about, or name another entry by id (or by a placeholder that resolves to one) and give its `ContentType`, as a `Transition` step does. The entry has to be in the same branch. Saving a workflow that names another entry needs the read right on that `ContentType`, and a run that acts as a person is held to that person's read right. A target that is missing, of another type, in another branch or unreadable gets one answer, so the step tells its author nothing about an entry they cannot read. A workflow started only by a schedule has no entry, so it has to name a `Target`, and a save without one is refused. |
| `OnTimeout` | Optional. A list of child actions as a `Conditional` branch holds, run when the deadline passes first. Without it the step fails when the deadline passes. |

What the step does:

- If the entry is already in the state, the step succeeds at once and the run does not park.
- Otherwise the attempt becomes `Parked` and the run `Parked`. A parked step holds no lease and no slot, and nothing after it is offered. It is stored with the run, so a restart loses nothing.
- When the entry reaches the state, the step is called again and succeeds with the output `result` set to `ConditionMet`. The steps after it run as usual. Like any output, `result` is kept on the run, and readable as `{{actions.N.result}}`, only when the step lists it in `capture`.
- When the deadline passes first, the runner claims the step the way it claims any step. The `OnTimeout` steps run, and the step succeeds with `result` set to `TimedOut` if they all do. Without `OnTimeout` the step fails, for good, with a message that says it timed out. Before it takes the timeout the step asks the trigger whether the wait was met after all, since a signal can fail to arrive, and if it was, it succeeds with `ConditionMet`.
- A `Wait` step with no `onFailure` set halts the run when it fails: the steps after it do not run, because "wait for the approval, then send" must not send without it. Set `onFailure` to `Continue` on the step to let them run. The saved and served `onFailure` of such a step reads `Halt`.
- Retrying a failed `Wait` (`POST /api/workflow-runs/{id}/actions/{ordinal}/retry`) makes it wait again, with a deadline from the retry.
- The condition and the deadline can arrive together. Each is one write of the run, and a run is saved with its version, so one write lands and the other finds the step no longer parked. The step is resumed once.

An entry is found as the transition happens. The projection that observes `ContentTransitioned` signals the runs waiting on that entry, by an indexed read on the entry's id, so an entry nothing waits on costs one query. For `EntryState` a signal only says look again: the entry is read once for each state the runs on it wait for, and a run resumes when the entry is in the state now, which does not depend on the clocks of the node that wrote the transition and the node that parked the run, and a late or replayed signal does no harm. One signal resumes at most 50 runs itself. The rest, and any run it could not resume, are marked due in one statement, and the runner reads the entry for each, resumes the ones whose state holds and puts the others back to their deadline, so the projection's work stays bounded however many runs wait on one entry and none is skipped. A run that cannot be read or written is logged with its id and does not stop the others. The check made when the step first runs and again once the park is stored covers a transition that landed in between. A signal the projection could not deliver at all is logged, and a run another writer saves at the moment it is marked keeps its own due time: either way the wait ends at its deadline, where the step reads the entry again before it takes the timeout. A transition through the state and out again before anything reads it is not seen.

A run that acts as nobody, which is every run an event starts, is held to the read right only when its workflow is saved, and only on `ContentType`, as a `Transition` step that names another entry is. An author who may read the type but not every entry of it can learn from `resumedBy`, `resumedAt` and the step's outcome whether an entry they cannot read reached a state.

Two bounds, both with a reason in the answer:

| Bound | Where | What happens |
| --- | --- | --- |
| Longest wait, 30 days | At save | The save is refused with a 400 that names `Timeout`. |
| Most waiting runs per tenant, `Workflows:MaxWaitingRuns`, default 1000 (1 to 100000) | When the step would park | The step fails with a message that says the tenant already has that many runs waiting, and is tried again with the usual backoff, since a place frees up when a run stops waiting. Once its tries are used the run halts, as above. Runs that park at the same moment can pass the bound by as many as the runners work on at once, and no further. |
| Most polling runs per tenant, `Workflows:MaxPollingRuns`, default 20 (1 to 1000) | When a step that polls would park the first time | The same, with a message that says the tenant already has that many runs polling. A polling run counts here and in the bound above. A poll that parks again is a run already counted and is never refused. |

A run that is waiting shows in `GET /api/workflow-runs` and `GET /api/workflow-runs/{id}` with the status `Parked`, and `status=Parked` filters to them. `statusCounts` has a `Parked` count. The run, and the action that is parked, carry `wait`: `kind`, a `description` of what it waits for, the `expect`ed value, the `deadline` and `parkedAt`, and once it ended `resumedBy` (`ConditionMet` or `TimedOut`) and `resumedAt`. A wait that polls also carries `poll`: `intervalSeconds`, `polls` (how many were made, bad ones and the one at the deadline included), `maxPolls` (the most the wait makes, the deadline's included, at most 500), `lastPolledAt`, `lastOutcome` (`Waiting`, `BadStatus`, `NotJson`, `NoStatus`, `TooLarge`, `TimedOut`, `Refused`, `Unknown` or `Failed`), `lastHttpStatus` and `nextPollAt`, which is null when no poll comes before the deadline and once the step is no longer parked. A poll that came due does not end the wait, so `resumedBy` stays null until the step does. Nothing a service answered is in `poll`. The key a signal finds the wait by is not served. A parked run can be cancelled like any run. Deleting its workflow cancels it, and switching the workflow off cancels it when the runner next reaches it, which for a waiting run is its deadline. Its action cannot be retried while it waits.

A `Wait` cannot be the undo of another step, and cannot be inside a `Conditional` branch, an `OnTimeout` or a `Decision` branch, since a branch runs inside one attempt and cannot park it. Both are refused at save. To wait for a person rather than an entry, see [Asking a person to decide](#asking-a-person-to-decide). Put the `Wait` among the workflow's own steps. A run copies its steps when it is queued, so editing the workflow does not change a run that is already waiting.

### Waiting for a field

`Until: EntryField` parks the run until a named field of an entry changes, or equals a value. `Target` and `ContentType` name the entry as they do for `EntryState`, with the same single answer for a target the step cannot wait on.

```json
{ "Type": "Wait", "Parameters": { "Until": "EntryField", "Field": "Status", "Equals": "Paid", "Timeout": "7d" } }
```

| Parameter | |
| --- | --- |
| `Field` | Required. A field name of letters, digits and underscore, at most 64 characters, written out. Saving checks that every type the step can watch declares it as a field the saver may read, and the step checks the entry's type again when it begins. The types a step can watch (its watched types) are the content type of its `Target` when it has one, otherwise the content types the workflow fires on. When neither names a type the save is refused with status 403 and "A Wait on EntryField needs a known content type: the workflow has to fire on one, or the step has to name its Target and ContentType.", and a placeholder in `ContentType` is refused as for any `Wait` on another entry (403, "You cannot read '{{data.kind}}' entries, so you cannot save a workflow that waits on one."). A watched type that does not exist yet is not judged at save. |
| `Equals` | Optional, at most 100 characters, written out. A placeholder is refused at save, because `expect` is shown on the run and a resolved placeholder would put entry data in the answer. With it the wait is "the field equals this". Without it the wait is "the field differs from what it held when the step began". It has to be of the field's type, as the field checks it on a write: one that is not is refused at save with status 400 and the field's own sentence, such as "Field 'Paid at' expects type 'datetime' but received 'string'". Only the type is checked. A `money` value with more decimal places than the field allows, or a `choice` value that is not one of its options, saves and is compared as written, so it never matches a stored value the field would have accepted. |
| `Target`, `ContentType`, `Timeout`, `OnTimeout` | As for `EntryState`. A workflow started only by a schedule has to name a `Target`. |

What the step does:

- With `Equals`, a field that already holds the value ends the step at once, as `EntryState` does. Without it the step records a baseline when it begins and parks. A change is a stored value that differs from the baseline (a `date` or `datetime` is compared as the text stored, so a value such as `10:00`, which the field reads against today's date, is not a change when the day turns over), so a field that goes from A to B and back to A before anything reads it is not seen, and a value written again as it was is not a change.
- Every answer is read from the stored entry, never from the event that signalled, so a late, repeated or replayed signal is harmless and one run resumes once, through the same claim as the deadline.
- On success the step has the output `result` (`ConditionMet` or `TimedOut`) and nothing read from the entry. The run view gives `kind` `EntryField`, a `description` such as "a field 'Status' of an entry of type 'Order' to change", and `expect` as `Field` or `Field=value`. The baseline, the key and the entry's id are not served.
- A field removed from the type or renamed while a run waits, or one the run's user may no longer read, is a wait that is not met. The wait ends at its deadline and takes `OnTimeout`. A run that acts as a user is checked before each of its steps, and that check leaves the wait's field to the wait, so such a run takes `OnTimeout` as well.
- An entry that is erased or missing is not met either, and the wait ends at its deadline.

How values are compared with `Equals`, by the field's declared type:

| Type | Comparison |
| --- | --- |
| `string`, `text`, `email`, `url`, `slug`, `markdown`, `choice` (one value) | Exact text, case sensitive. |
| `uuid` | Parsed, so case and braces do not matter. |
| `bool` | `true` or `false` in any case. |
| `int`, `decimal`, `money` | Parsed with the invariant culture and compared as numbers, so `2` equals `02`, and for a `decimal` `1.5` equals `1.50`. A `money` amount is stored as a plain number. |
| `date` | The date of the instant in UTC, read as the field reads it. |
| `datetime` | The instant in UTC, read as the field reads it, so `2026-12-11T10:00:00+02:00` equals `2026-12-11T08:00:00Z`. |

A `date` or `datetime` value, stored or in `Equals`, is read by the check the field makes on a write. It takes ISO 8601 text: `2026-12-11`, `2026-12-11T10:00`, `2026-12-11T10:00:00`, the same with a fraction of any length (more than 7 digits are rounded), and with `Z` or an offset written `+02:00`, `+0200` or `+02`. It also takes any other text .NET's `DateTime.TryParse` reads in the server's culture, such as `2026-12-11 10:00:00`. Text with no offset is UTC. Text with no date, such as `10:00`, is read as the day it is read on, so write the date.

Any other type (`time`, `json`, `object`, `array`, `reference`, `geopoint`, `file`, `inlineimage`, `richtext`, a field holding several values, a rollup) is refused for `Equals` with the type named, and can be waited on for a change. A change is a hash of the canonical value, with object keys in order, so only the hash is kept.

The signal comes from the projection that observes every event that changes entry data: an edit, the restore of a version, a transition that carries data, a bulk or collection push that updates an entry, a collection sync, a workflow step that writes (`UpdateField`, a `Decision` task), and the field jobs (rename, convert, remove, and a rollup recount). A job event wakes the runs and starts no workflow, so a workflow that listens for edits does not run for a rename. That is one more indexed read for every content update, whatever the tenant. A write that raises no event is not signalled: `UpdateField` on an entry with no event stream, a content type with `EventSourcing:DocumentTypesAppend` off, and a module that stores entries through a session. For those the deadline is the net, because the step reads the entry before it takes the timeout, so the wait ends as `ConditionMet` late and is not lost.

A field the run may not read gives no oracle. Saving a workflow with this step needs every type it can watch to declare the field as one the saver may read. A type that hides it and a type that does not declare it get one answer, status 403 and "Field is not one this step can wait on.", so the save does not say which, and a type that does not resolve is not judged. When the step begins, the user the run acts as (or the user behind the event, or nobody, who reads only `Public` fields) and the person who last saved the workflow (`lastSavedBy`) are each held to the same right with the same answer. A field either may not read ends the step at once, as a field the type does not declare does, with the same status and the same stored reason, so a saver who may not read a field cannot tell it from one that is not there by the run, even when its type did not exist at save. Before it answers, the step loads both users and asks the read rule of each, in the same order, whether or not the type declares the field. A user who no longer exists is not asked, since the load returns nothing first, and reads nothing. What the rule reads depends on the field and the user, so the time a step takes is not promised to be the same. While the run waits, a field either of them may no longer read is a wait that is not met, and ends at its deadline, whoever wrote the entry. The saver is fixed when the wait opens: a later save of the workflow does not change a wait already open, and only their rights are read again. A run on a clock is judged as the saver it was queued under. A wait on a field that is not `Public` is never met when the workflow has no recorded saver (saved by a service principal key, from the host's configuration file or by a module) or the saver no longer exists: it is refused when the step begins, and one already open is not met. A later save by a service principal key clears the saver a person's earlier save recorded. An author who may read the type and the field learns from `resumedBy` and the outcome that the field changed.

The baseline is `v1:` and 64 hex digits of the hash (nothing for `Equals`), then `|`, the id of the user the run reads the field as, `|` and the id of the person who last saved the workflow, at most 133 characters. An id is 32 hex digits, and no saver or no user reads as nobody. A baseline a trigger asks to keep is at most 200 characters, the length of a wait's text, and a longer one is refused: the step fails and does not park.

One signal resumes at most 50 runs itself, and the runs on the entry past that are marked due for the runner, which reads the entry again for each. A workflow that waits on a field after every edit parks one run per edit on the same key, so with many parked waits on one entry each edit hands the runner every run past the first 50, up to the tenant's ceiling on waiting runs (1000 by default). Nothing is lost and no cap is applied, but the runner does that work again after every edit until those waits end. Keep a `Timeout` that ends them, or start such a workflow once per entry.

Upgrade every node before a workflow with an `EntryField` wait is saved. A node from a release without it fails the step with "No wait trigger is registered for Until".

### Waiting for a link

`Until: ActionLink` parks the run until a link for one transition of an entry is confirmed after the run began. It is how a workflow says "email the approver a link, then wait for them to use it, and chase them if they never do". Action links are off unless `Workflows:ActionLinks:Enabled` is true.

```json
{ "Type": "Wait", "Parameters": { "Until": "ActionLink", "Transition": "Approve", "Timeout": "72h" } }
```

| Parameter | Meaning |
| --- | --- |
| `Transition` | Required. The name of a transition the entry's content type declares, written out and at most 100 characters. A placeholder is refused at save, since `expect` is served on the run. |
| `Target`, `ContentType`, `Timeout`, `OnTimeout` | As for `EntryState`. A workflow started only by a schedule has to name a `Target`. |

- The wait is tied to the entry and the transition, not to one link. The step ends when a link for that transition of that entry was confirmed at or after the moment the run was created, whoever issued the link and whichever way it reached the person. The moment is the run's stored start, so it does not depend on the clock of the node that parks the run. A link confirmed after the run was made and before the step began counts, and one confirmed before the run was made does not. A mark at exactly that moment counts.
- A run that waits for `Approve`, reopens the entry and waits for `Approve` again asks the second time: the first answer does not end the second wait. When the run has an earlier link wait for the same entry and transition that has ended, the second wait needs a link confirmed at or after the instant the latest such wait ended, met or timed out, and strictly after the newest answer such a wait took. The instant is the wait's own, not the end of its step, so a link sent by an `OnTimeout` branch and confirmed while the branch still runs ends the next wait. A wait that was met keeps the time of that answer, read from the answer's own mark when the step ended, and the run view does not serve it. That read is a second one, after the read that met the wait, and the time is stored when the step ends. A second confirmation made in between, or one at the same instant as the first, is then taken as the first wait's answer too, and a crash before the step ends reads again and can do the same: the second wait then waits to its deadline. It never ends early. The second rule compares the time one confirmation stored with the time another stored, so it holds when the node that ended the first wait has a clock behind the node that confirmed the link. What is left is two confirmations made on two nodes whose clocks differ by more than the time between them: the second can read as older than the first and is then not seen, and the wait ends at its deadline. It never ends a wait with the earlier answer.
- The earlier waits are matched on the entry each one resolved to and the transition the type declares, not on how the step wrote `Target`: no `Target`, `subject`, the entry's id in any form, a placeholder that resolves to it, and `ContentType` given or left out are one entry, and a `Target` that resolves to another entry the second time is another entry. An earlier link wait for the same transition that kept no entry, as a wait in an imported run does, is taken to be for the same entry. The runner reads all this from the run's own stored attempts. A retry of a step keeps the bounds it had, since only the steps before it count. A confirmation that lands between the first wait's answer and its end is not seen by the second wait.
- A confirmation stores a mark of the link in the same commit as the transition: the entry's id and the transition's name join the key that already stops a link being used twice. The step reads those marks for the tenant, never the token. The wait does not read, store or log a token, and the run view does not serve one.
- The signal comes from the projection that observes `ContentTransitioned`. A transition made without a link, by a person, a workflow or an import, signals too. The step reads the marks, finds none that match and the run stays parked with its tries and its deadline as they were. A signal only says look again, so a late, repeated or replayed one does no harm, and one run resumes once, through the same claim as the deadline.
- A link that has expired, been revoked, or whose entry has left the state it was issued for is not confirmed and stores no mark, so nothing tells the wait. It ends at its deadline and takes `OnTimeout`. Set `Timeout` no longer than the lifetime of a link (`Workflows:ActionLinks:ExpiryHours`, 72 by default). A longer one is saved with a warning on `Until`, and so is one saved while action links are off in this host.
- With action links off, or on with no signing key set, the step fails for good when it runs, with "Action links are not turned on, or no signing key is set, so no link can answer this step.", and a retry fails the same way. As for the other kinds, a `Wait` that fails halts the run unless `onFailure` is `Continue`, so the steps after it do not run. The save warns when the setting is off, and does not see a missing signing key. The save is not refused, since the setting can differ between the host that saves and the host that runs.
- Saving needs the right to read every type the step can watch. A type the saver may not read and a type that does not exist get one answer, status 403 and "You cannot read '{type}' entries, so you cannot save a workflow that waits on one.". When the step begins, a transition the type does not declare, a type with no lifecycle, and a type the user the run acts as may not read get one stored reason, "Transition is not one this step can wait on.", so the run does not say which. A target that is missing, of another type or one the user may not read gets the answer `Target` gives for the other kinds.
- A run with no entry and no `Target` fails as for the other kinds. A run for a `ForEach` item has the item as its entry and the user its parent acts as. Two runs on one entry and transition are judged each by its own start. A `Wait` inside a branch is refused at save, as for every kind.
- On success the step has the output `result` (`ConditionMet` or `TimedOut`). The run view gives `kind` `ActionLink`, a `description` such as "a link for the 'Approve' transition on an entry of type 'Claim' to be answered", and `expect` as the transition's name, as it gives them for the other kinds. An `ActionLink` step that was met when it began keeps its wait too, with no `parkedAt`; an `EntryState` or `EntryField` step met when it began serves no `wait`, as before. The start, the time of the answer, the key and so the id of a `Target` entry are not served. The run's own entry is served as `contentId`, as for every run. The stored start is blanked in a tenant export and cleared when the step ends. The time of the answer is blanked in a tenant export too, and the erasure of an entry clears it from the waits on that entry, with the start; a wait on another entry keeps its own, since a later wait on that entry needs it.
- The erasure of an entry removes its marks, and clears the start from the entry's own runs and from runs of other entries that wait on its links.
- A mark is read by an index on the entry's id that holds only the marks that name an entry. Marks stored before this release name none, still stop their link being used twice, and never answer a wait. A database that already has the table needs `migrations/6.0.0/action-link-use-content-id-index.sql` (see `docs/migrations.md`). Without it every read scans the tenant's marks.

Upgrade every node before a workflow with an `ActionLink` wait is saved. A node from a release without it fails the step with "No wait trigger is registered for Until".

### Polling a stored request

`Until` set to `Poll` is for a service that takes a job and cannot call back. A `Request` step starts the job and lists the job id in its `capture`, and the `Wait` step sends a stored GET request about that id every `Interval` until the answer says the job is finished.

```json
{ "Type": "Wait", "Parameters": {
    "Until": "Poll", "Request": "video-job-status", "Job": "{{actions.0.jobId}}", "Interval": "5m",
    "Status": "$.state", "Done": "[\"done\",\"completed\"]", "Failed": "[\"error\",\"cancelled\"]",
    "Timeout": "6h",
    "OnTimeout": "[{\"Type\":\"Email\",\"Parameters\":{\"To\":\"admin@example.com\",\"Subject\":\"Video late\",\"Body\":\"Still not done.\"}}]" } }
```

| Parameter | |
| --- | --- |
| `Request` | Required. The slug of a stored [request](connectors.md), written out. Its method has to be `GET`. |
| `Job` | Optional. What the request asks about. The request reads it as `{{poll.job}}` in its path, a header or its body. See below. |
| `Interval` | Required. A whole number and `m`, `h` or `d`, from `1m` to `24h`, and no longer than `Timeout`. |
| `Status` | Required. The path to the job's state in the answer, such as `$.state`. |
| `Done` | Required. A JSON list of 1 to 10 values, each at most 64 characters, that mean the job succeeded. |
| `Failed` | Required. The same, for values that mean the job failed. A value may not be in both. |
| `Pending` | Optional. The same, for values that mean the job is still running. Without it any other value means that. With it, a value in none of the three lists is a bad poll. |

Values are compared as text, ignoring case.

`Job` is plain text, placeholders for a field of the entry (with a format if it needs one), and `{{actions.N.name}}` for an output an earlier step kept. Expressions, loops and `query.*` are refused, and other placeholders are not filled, so the step fails. A field follows the rule a Request template follows: a Public field passes, a Sensitive or Members field needs the request's connector to grant it (see [Granting fields](connectors.md#granting-fields)), and a Hidden field is never sent. It is checked when the workflow is saved, when the step begins and before every poll, so taking a grant away stops the next poll. A save that reads a granted field needs a saver who may read it. Store the request before the workflow: with no request there is no connector, and only Public fields pass. The value that comes out has to be 1 to 200 characters of letters, digits and `_ - . : = ~ +`, and not `.` or `..` alone.

How each poll goes:

- The state is read from a 2xx answer. The request's own success rule is not asked, so a job that reports its failure in a 200 is a failed job.
- A `Done` value ends the step. The outputs the request declares are read from that answer only, so declare what the finished answer holds. The step also gets `status`, spelled as the workflow spells it, and `result` set to `ConditionMet`. A request may not declare an output with either name. As with any step, only what `capture` lists is kept.
- A `Failed` value fails the step, and the message names the value as the workflow spells it. There is no separate branch for a failed job; `onFailure` decides what follows.
- An answer that is not 2xx, is not JSON, has no value at `Status`, is too large or does not come within 10 seconds is a bad poll. Three in a row fail the step, and a 401 or 403 fails it at once.
- A poll is one request. It gets none of the [retries inside one attempt](#retries-inside-one-attempt), and the next poll is its retry. The one exception is a connector with a cached token that is answered 401: the sender gets a new token and sends once more.
- The answer has to start within 9 seconds, or less if `AttemptTimeoutSeconds` is lower, so a service that hangs counts against the breaker for its host. A poll cut off at 10 seconds instead (after a slow token fetch, or on a body that does not end) counts nothing against it.
- `Timeout` and `OnTimeout` work as for any wait, with one last poll at the deadline.
- Nothing in an answer is followed. The step holds no URL, header or secret of its own: the address, the credential and the allowed hosts are the request's and the connector's.

A request that stops being a GET, is deleted, or has its connector disabled fails the step at the next poll. A poll answered with a success and readable outputs leaves no row in the [delivery log](connectors.md#the-delivery-log), and that includes a 200 whose state is a `Failed` value, or one that is in neither list when `Pending` is set. A poll cut off at the 10 second limit leaves none either. Any other poll that does not go through leaves a row with no response body.

To see what a poll would send, dry run the request with `POST /api/requests/{slug}/dry-run/{entryId}?poll=true`. It builds the call as a poll does, with `sample-job` for `{{poll.job}}`, and refuses a method other than GET.

A [configuration test](config-tests.md) sends nothing. Its test tenant holds no requests, so a case that reaches such a step is `notRun`, as for a `Request` step.

### Writing a trigger in a module

`EntryState`, `EntryField`, `ActionLink` and `Poll` are `IWorkflowWaitTrigger`s. A module adds its own the way it adds an action, from `ConfigureWorkflowWaits`:

```csharp
public void ConfigureWorkflowWaits(IModuleWorkflowWaits waits) =>
    waits.Add<PaymentSettledTrigger>("Payments.Settled");
```

The kind has to start with the module's name and a dot, and a kind core owns, or another module already added, is refused when the host starts. The trigger says what to watch (`OpenAsync` returns a `WorkflowWaitTarget` with a key, an optional expected value and a description with no personal data, since it is served over the API), may check parameters at save (`Validate`), and may say whether the wait is already met (`IsMetAsync`, which is also used right after a park). The module wakes the runs by calling `IWorkflowWaits.SignalAsync(kind, key, value, occurredAt, ct)` from where it sees the change. `occurredAt` is when the change happened. A wait that began after it is not resumed. A trigger whose `ChecksCurrentState` is true is asked once per expected value and baseline for one signal, so the answer may depend on the wait's kind, key, `Expect` and `Baseline` and nothing else. `WorkflowWaitTarget.Baseline` is copied onto the wait, is never served, is at most 200 characters (a longer one fails the step), and is cleared when the step ends. A signal for such a trigger resumes at most 50 runs and hands the rest to the runner as above, so it is safe to call from a projection. A trigger trusted on the value cannot be asked later, so the call resumes every run that matches, a page at a time, in the caller's time.

### Polling for an outside job

A trigger can be polled, for a service that cannot call back. It names `WorkflowWaitTarget.PollEvery`, and the runner asks it how the thing stands every interval until it is final or the deadline comes. Core's `Poll` above is one such trigger, and a module can write its own.

```csharp
public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
    Task.FromResult(WorkflowWaitTarget.Of(jobId, $"job '{jobId}' to finish") with { PollEvery = TimeSpan.FromMinutes(5) });

public async Task<WorkflowPollResult> PollAsync(WorkflowContext context, WorkflowWait wait, CancellationToken ct)
{
    var state = await jobs.StateOfAsync(wait.Key, ct);
    return state switch
    {
        "done" => WorkflowPollResult.Done(new Dictionary<string, string> { ["url"] = jobs.UrlOf(wait.Key) }),
        "error" => WorkflowPollResult.Failed("The job reported a failed state."),
        _ => WorkflowPollResult.Waiting(),
    };
}
```

How it runs:

- The step parks as for any wait. The first poll is one interval after the park, and each next one is one interval after the end of the last, so a host that was down for an hour polls once when it comes back, not twelve times.
- A poll that comes due is the same claim as a deadline: one write of the run, so two hosts never make the same poll, and the state is on the run, so a restart loses nothing. The step is called again with `Resumed` set to `Poll`, with its parameters resolved again, and asks `PollAsync`.
- `Done` ends the step as `ConditionMet`, with the outputs the trigger gave plus `result`. `Failed` fails the step for good with the reason the trigger gave, and the step's `onFailure` policy decides what follows. `Waiting` parks the step again.
- `Bad` is a poll that could not tell: a service that did not answer, an answer that could not be read. It parks the step again and counts in `Failures`. The last one is kept as `lastOutcome` and `lastHttpStatus` and in the step's `error`, and none is added to the history. Three bad polls in a row fail the step, with the number and the last HTTP status in the message and nothing a service said. A good poll sets the count to zero. A refusal (the outcome `Refused`, or a status of 401 or 403) fails the step at the first.
- A poll is not an attempt. It adds none to the step's `attempts` and none to its history, and `barakocms_workflow_attempts_total` does not count a poll that parks the step again, so a wait that polls for days does not use up the tries a real failure needs. A node that stops in the middle of a poll costs that poll and not the wait, and the lost try is counted: a poll only reads, so it is made again. The poll at the deadline is the exception: a node that stops in it ends the step as `Unknown`. A deadline that comes with a poll due is one claim, for the deadline.
- At the deadline the trigger is asked once more before the step takes its timeout, so a job that finished after the last poll is not reported as timed out. `Done` and `Failed` win, anything else takes `OnTimeout`. That last poll is made once, so a retry of a failed `OnTimeout` branch does not ask again. It is told from times two nodes wrote: when the node that made the last poll is ahead of the node that takes the deadline by more than the time between the two, the step takes the timeout without asking again.
- A tick cannot move the deadline, the key or the interval. The runner keeps the time of the next poll, the count and the time of the last, and the trigger only says how the poll went.

Bounds, enforced for every trigger, a module's included, and refused with a sentence that names the bound:

| Bound | Where | What happens |
| --- | --- | --- |
| Interval from 1 minute to 24 hours | When the step opens | The step fails for good. |
| At most 500 polls in a wait, the one at the deadline included | When the step opens | The step fails for good, with the count `Timeout` over the interval allows. |
| 10 seconds a poll | In the step | A poll that runs longer is a bad poll, and the runner stops waiting for it. A poll that ignores its token goes on in the background, so write it to honour the token. |
| Most polling runs per tenant, `Workflows:MaxPollingRuns` | When the step parks | See above. Twenty polling runs at one poll a minute make at most 20 polls a minute for a tenant. |

`Workflows:MaxPollingRuns` limits how many runs of one tenant can be polling. [`Workflows:RunnerConcurrency`](#how-many-actions-run-at-once) limits how many actions one node works on at once, polls included.

A module's poller is not asked in a configuration test: the wait stays parked, since a test must not reach a real service. A host older than this has no `PollAsync` and never polls, and a wait stored by it has no poll state. A trigger that polls has to be on every node before a workflow uses it.

## Asking a person to decide

A `Decision` step makes a task for one user or one role, parks the run, and carries on with the steps of the option the assignee picks. It is the human version of `Wait`: "ask finance to approve the refund, send it if they do, escalate if nobody answers in a day".

```json
{ "Type": "Decision", "Capture": ["option", "result"], "Parameters": {
    "Title": "Approve the refund",
    "AssigneeRole": "Finance",
    "Timeout": "24h",
    "Options": "[{\"id\":\"approve\",\"label\":\"Approve\"},{\"id\":\"reject\",\"label\":\"Reject\"}]",
    "Branch.approve": "[{\"Type\":\"Email\",\"Parameters\":{\"To\":\"customer@example.com\",\"Subject\":\"Refunded\",\"Body\":\"Your refund is on its way.\"}}]",
    "OnTimeout": "[{\"Type\":\"Email\",\"Parameters\":{\"To\":\"admin@example.com\",\"Subject\":\"No decision\",\"Body\":\"Nobody answered.\"}}]" } }
```

| Parameter | |
| --- | --- |
| `Title` | Required. Plain text, at most 200 characters. It is the title of the task. |
| `Options` | Required. A JSON list of `{ "id", "label" }`, from 2 to 8 options. An `id` is 1 to 40 characters of `a-z`, `0-9`, `_` or `-`, and no two are alike. A `label` is 1 to 80 characters of plain text: `<`, `>`, `{{` and control characters are refused. Core never renders a label or a title as HTML, and a client that does has to escape them. |
| `AssigneeUser`, `AssigneeRole` | Exactly one, written out. Neither takes a placeholder: a save is refused, and a step that finds one fails, because whoever wrote the entry the workflow reads could otherwise name who approves it. `AssigneeUser` is a user id. The user must exist, be unblocked and be a member of the tenant. `AssigneeRole` is a role name. The step looks the role up once, when it starts, and keeps its id, so renaming the role later changes nothing and a second role given the old name is not the assignee. A name that more than one role this tenant reaches carries is refused at save, and fails the step if it got in anyway. |
| `Timeout` | Required, as for `Wait`: 1 minute to 30 days. |
| `Branch.<id>` | Optional, one per option: the child actions to run when that option is picked, as a `Conditional` branch holds. An option with no branch just carries on. A `Branch.<id>` for an id that is not an option is refused at save. |
| `OnTimeout` | Optional. The child actions to run when the deadline passes first. Without it the step fails for good with "The decision timed out." |
| `TaskType` | Optional. The content type of the task, `Task` by default. A save needs the create right on it. |

What the step does:

- It creates one task entry (content, so it shows wherever entries show, and its creation and updates are content events that other workflows may trigger on), stores who may answer, the title and a value for this park on the run, and parks the run as `Wait` does. Nothing after it is offered. The tenant's bound on waiting runs is checked first, so a tenant at its bound gets the usual retried failure and no open task with nothing behind it. Control and bidi format characters are taken out of the title.
- When the assignee answers, the task is marked answered and the step resumes. It runs `Branch.<option>`, then succeeds with the outputs `option` (the id) and `result` (`ConditionMet`). Both are readable as `{{actions.N.option}}` when the step lists them in `capture`.
- When the deadline passes first, the task is marked timed out and the `OnTimeout` steps run. The step succeeds with `result` set to `TimedOut` and an empty `option`.
- A `Decision` with no `onFailure` set halts the run when it fails, like `Wait`. Retrying a failed one opens the same task again with a new deadline.
- A `Decision` cannot be inside a branch or an `OnTimeout`, and cannot be the undo of a step. Both are refused at save, as for `Wait`. A `Wait` cannot be in a `Decision` branch either.
- Core sends no notification. The assignee finds the task with `GET /api/workflow-decisions`, and a workflow that triggers on the task entry (or an email step before the `Decision`) can tell them.

The answer is claimed the way a `Wait` is resumed: one write of the run with its version, shared with the deadline. Whichever lands first wins, and the other finds the step no longer parked.

### Answering

`POST /api/workflow-decisions/{taskId}/answer` with `{ "option": "approve" }`. It needs a signed-in user, and answers:

| Status | When |
| --- | --- |
| 200 | The answer was taken, or the same user sent the same option again after it was taken. |
| 400 | The option is not one of the stored options. The message lists the ids that are. |
| 403 | The caller is not a user (an API key, a station or a service), a user who is blocked or has no access to the tenant, or is neither the assigned user nor holds the assigned role in this tenant now. The role is read when the answer arrives, so a role taken away after the run parked closes the door. |
| 404 | The task does not exist in this tenant, or no run holds a decision for it, or the run is gone. |
| 409 | The decision was already answered with another option or by another user, its deadline has passed, its run was stopped, its workflow is switched off or deleted, the entry the run is about was deleted, or the answer lost a race. A refused answer changes nothing. A decision still being opened answers 409 with `Retry-After: 1`. |

Nothing is said about where a decision stands (answered, timed out, stopped) until the caller is the assignee, so a user it is not for gets 403 whatever its state. The options and the assignee are read from the run, never from the task entry, so editing the entry changes neither. The option id is checked against the stored options before it is used for anything. The answer resumes the run only if the step is still parked as the caller was checked against: it carries the value made for that park and the assignee, so an answer cannot resume a step a retry parked again. An answer is audited as `workflow.decision.answered`.

A deleted entry is the case the runner already treats as a skipped step ("The content no longer exists."), for a `Decision` as for a `Wait`. The answer route refuses it up front, so the answerer is not told 200 for a branch that cannot run.

`GET /api/workflow-decisions` lists the open decisions the caller may answer, soonest deadline first, paged like the other lists: `taskId`, `title`, `options` (`id`, `label`), `deadline` and `workflow`. It holds nothing else of the run. The title is the one stored on the run, so editing the task entry does not change it. A decision whose run was stopped, whose deadline has passed or whose workflow is switched off or deleted is not listed. The runs are found by a text match on the stored wait kind, bounded by `Workflows:MaxWaitingRuns`, since the run is indexed by the wait's key and not its kind.

The task entry of a decision whose run was stopped keeps the state `Open` until somebody tries to answer it, when it is marked `Cancelled`. The run is the truth, not the entry.

In the run views, `wait.answer` holds the option id of an answered decision. `wait.kind` is `Decision`. The key, the assignee and who answered are not served.

## Hand off and resume

A `Request` step can hand its work to another service and wait for the answer. The step sends its request, parks the run, and the run goes on when that service posts to a one-time address minted for that send. It is how a workflow starts a render, a review or a payment at a provider that answers later, without a step that polls.

```json
{ "Type": "Request", "Capture": ["receipt"], "Parameters": {
    "Request": "start-render", "ResumeOn": "callback", "Timeout": "24h" } }
```

The request definition puts the address where the provider will read it, in the body or a header:

```json
{ "BodyTemplate": "{\"job\":\"{{Title}}\",\"notify\":\"{{callback.url}}\"}",
  "Outputs": { "receipt": "$.receipt" } }
```

| Parameter | |
| --- | --- |
| `ResumeOn` | `callback`. Without it the step is a plain `Request`, exactly as before. Any other value is refused at save. |
| `Timeout` | Required with `ResumeOn`. A whole number and `m`, `h` or `d`, at least 1 minute and at most 30 days, as a `Wait` has. It is also when the address stops working. Refused at save without `ResumeOn`. |
| `OnTimeout` | Optional. A list of child actions run when the deadline passes first, as a `Wait` has. Without it the step fails for good with the timeout as the reason. |

`{{callback.url}}` is the whole address and `{{callback.id}}` is the id in it. They are filled in only in the body and in a header, never in the path, where a URL is logged, and only for a step with `ResumeOn`. The address is `POST {App:BaseUrl}/api/workflow-callbacks/{tenant}/{id}`, so the deployment needs `App:BaseUrl` set to its public `https` URL (`http` is accepted only in Development, since the id travels in clear text), and a step without it fails before it sends.

`GET /api/workflows/variables` lists both with that scope in their description. To see a request as such a step sends it, `POST /api/requests/{slug}/dry-run/{contentId}?resumeOn=callback` fills them with stand-ins, `https://{App:BaseUrl}/api/workflow-callbacks/{tenant}/{callback-id}` and `{callback-id}`. Nothing is minted or stored, so the preview never holds a real id. The stand-in address is fixed text: it shows neither the configured `App:BaseUrl` nor the caller's tenant. The preview does check `App:BaseUrl` the way a real send does, and when it is not an https URL (http is allowed in Development) the response's `note` says a real send would refuse. Without `resumeOn` the holes are shown as written, as a plain `Request` sends them, and any other value is a 400. The workflow dry run (`POST /api/workflows/dry-run`) resolves a step's own parameters and does not compose its request, so it shows neither.

What the step does:

- Before it sends, the step mints the id (32 random bytes, 43 characters) and saves its SHA-256 and its deadline on the attempt. The id itself is never stored. A callback that arrives before the send has finished recording its answer finds the wait and is kept.
- When the provider answers 2xx, the attempt becomes `Parked` and the run `Parked`, through the same park a `Wait` uses, holding no lease and surviving a restart. If the send fails, the wait is dropped, which voids the address, and the retry mints a new one.
- The callback is the signal. It resumes the run with one write of the run, the same write the deadline claim and a `Wait`'s signal use, so a callback and the deadline racing, two callbacks at once, and two nodes resume the run once. The step then finishes without sending again and succeeds with the outputs read from the callback body. Retrying a step that is waiting is refused, as for a `Wait`.
- A request with no `ResumeOn` and collection sync do not change.

The route is anonymous. The id is the credential. It is checked like this:

| What was posted | Answer |
| --- | --- |
| The first valid post | 200 `{"received":true}`. The run resumes. |
| A repeat of it, while the run still holds the wait | 200, nothing changes. A sender retrying after a lost answer stops. |
| An id that was never minted, belongs to another tenant, has expired, was voided by a retry, or belongs to a cancelled run. An id with a path separator, a non-base64 id and one over 43 characters too | 404, the same empty body for all of them. The id is hashed and the hash is looked up in the tenant's own partition whatever its shape, so the work done does not say which case it was. |
| A body over 64 KB | 413. The run keeps waiting. |
| A body that is not JSON, when the step reads outputs | 400. The run keeps waiting. |
| An output that is missing, longer than 2000 characters, or holds the id, or a step that keeps more than 20 outputs | 422 naming the output. The run keeps waiting, and the service can post again. |
| The run was being changed by something else and kept changing | 503 with `Retry-After`. Nothing changed. |

Outputs are read from the JSON body by the paths the request definition declares, in the form a `Request` step's response outputs use, at most 20 outputs of 2000 characters each. They are readable by the next step as `{{actions.N.receipt}}` when the step lists them in `Capture`. Nothing else of the body is stored. The repeat-200 answer is found by the hash of the address, kept on the run (`UsedCallbackKey`, in its own index from `migrations/6.0.0/workflow-run-used-callback-key-index.sql`) and removed with the run, so only the latest used address of a run answers a repeat with 200. A workflow with two callback steps answers a repeat of the first step's address with 404 once the second step's callback has ended.

The address is a secret and is redacted wherever the request leaves a copy. The application's own request log writes the path of a callback with the id as `{id}`. It writes a placeholder in place of any other credential carried in a path or a query. A reverse proxy's access log still holds the whole path, so treat that log like any other secret in a URL, or drop the query and path of this route from it. A log enricher also rewrites the `RequestPath` property ASP.NET Core attaches to every event logged during a request, and a `Path` property that holds a callback address, so the host's own lines (such as `Request starting`, which is logged only if an operator raises the `Microsoft` level from its default of `Warning` to `Information`) carry `{id}` too. The built-in console and file sinks write the message only, with no properties; a JSON or other structured sink an operator adds writes the rewritten values. The delivery row (`GET /api/connector-deliveries`), the execution log and the run view hold the hash or nothing, and the row's URL, headers and response body are scrubbed of the id even when the service echoes it back. The run view gives the wait's `kind`, `description` and `deadline`, never its key.

`Request` has `onFailure` `Continue` by default, so a deadline with no `OnTimeout` lets the steps after it run. Set `onFailure` to `Halt` on the step to stop the run instead.

Bounds:

| Bound | Where | What happens |
| --- | --- | --- |
| Longest wait, 30 days | At save | The save is refused with a 400 that names `Timeout`. |
| `Workflows:MaxWaitingRuns`, default 1000 per tenant, shared with `Wait` | Before the send | The step fails without sending, with a message that says the tenant already has that many runs waiting, and is tried again with the usual backoff. The bound is soft: the count and the save are not one atomic step, and a step that has sent but not yet parked is not counted, so runs that start at the same moment can pass it by as many as the runners work on at once. |
| 120 callbacks a minute for each caller address and bucket (`workflow-callback`, fixed) | The route | 429. The tenant in the address falls into one of 64 buckets, and a value that is not shaped like a tenant into a 65th of its own (a single-tenant deployment has one key). A caller that varies the slug gets at most 65 times the limit, not an unbounded number. |
| Body 64 KB, 20 outputs of 2000 characters | The route | As in the table above. |

A `Request` step sends the runner's `Idempotency-Key` unchanged, even with `ResumeOn`, so after a retry the key is the same and the address is new. A receiver of a `Request` that dedupes on the key and not on the address it was given can keep the voided address and leave the run waiting to its deadline. Dedupe on the address, or take the key as per attempt; making the `Request` key follow the address is a separate change.

A `Request`, `Webhook` or `Publish` that resumes on a callback cannot be the undo of another step, and cannot be inside a `Conditional` branch, an `OnTimeout` or a `Decision` branch, since a branch cannot park. Both are refused at save. The wait and its hash are removed with the run when `WorkflowRunRetentionService` removes it, and a callback for a removed run answers 404.

A `Request`, `Webhook` or `Publish` that resumes on a callback is refused an `http` URL, with or without a `Secret`, unless `Webhooks:AllowInsecureSignedUrls` is `true`, since the one-time address is a bearer secret and would travel in clear text. For a `Request` the URL is its connector's base URL. See [webhooks.md](webhooks.md#signed-deliveries-need-https).

### A `Webhook` step

A `Webhook` step takes the same `ResumeOn`, `Timeout` and `OnTimeout`, with the same rules at save and the same route, answers, bounds and wait as a `Request` step:

```json
{ "Type": "Webhook", "Parameters": {
    "Url": "https://example.com/hook", "Secret": "a shared secret",
    "ResumeOn": "callback", "Timeout": "24h" } }
```

A webhook has no request definition to place the address in, so the step adds it to the body it already sends. The default JSON body gains one field, last:

```json
{ "event": "Published", "tenant": "default", "contentId": "...", "contentType": "ticket", "status": "Published",
  "data": {}, "createdAt": "...", "updatedAt": "...",
  "callback": { "url": "https://cms.example.com/api/workflow-callbacks/default/<id>", "id": "<id>" } }
```

The body is signed as usual, so a receiver that checks `X-Barako-Signature` reads `callback` from the bytes it verified. The address is in the body and nowhere else: no header carries it, and there is no body parameter to move it. A deleted or erased entry carries the field too, after `contentType`.

- **Nothing changes without `ResumeOn`.** The body and the headers are the ones a `Webhook` has always sent, byte for byte, with no `callback` field.
- **No outputs.** A webhook declares no paths to read, so the callback body is not read and the run resumes with none, even if the step carries capture parameters. Post `{}`. A `Request` step is the one that reads outputs.
- **A 2xx parks the run.** Any other answer fails the step as a webhook does today, drops the wait and voids the address, and a retry sends again with a new one.
- **A new address goes with a new `Idempotency-Key`.** A webhook sends the runner's key, which is the same on every retry of a step. With `ResumeOn` the key is the runner's key, a hyphen and 16 hex characters of a digest of the address's hash, so a retry that mints a new address sends a new key. Tries inside one attempt carry one address and one key. A receiver that dedupes on the key then does not keep an address a retry voided. The digest is not the stored hash.
- **The address stays out of every record.** The delivery row (`GET /api/webhook-deliveries`) holds no body, and its recorded request headers and its stored response body are scrubbed of the id and the url, as written, with the slashes escaped, or URL-encoded, even when the receiver echoes them back in its answer. Neither is logged.

### A `Publish` step

A `Publish` step takes the same `ResumeOn`, `Timeout` and `OnTimeout`, with the same rules at save and the same route, answers, bounds and wait as a `Request` step. A published message goes out through the outbox, so the step parks the run in the same save that stores the message, and the outbox sender sends it later:

```json
{ "Type": "Publish", "Parameters": {
    "Url": "https://example.com/in", "Topic": "tickets", "MessageType": "ticket.created",
    "Payload": "{\"title\":\"{{data.Title}}\",\"notify\":\"{{callback.url}}\",\"callbackId\":\"{{callback.id}}\"}",
    "ResumeOn": "callback", "Timeout": "24h" } }
```

The `Payload` template may name two more placeholders, and only on a step that has `ResumeOn: callback`: `{{callback.url}}`, the whole address, and `{{callback.id}}`, the id alone. Any other name under `callback.`, and any format on these two (`{{callback.id|upper}}`), is refused when the workflow is saved, and the message lists the names that are allowed. A payload that names either one on a step with no `ResumeOn` is refused the same way. This is read on the workflow's own steps. A `Publish` inside a branch or an undo cannot have `ResumeOn`, so it cannot name either one, and it is refused when the step runs.

The id is never stored. The outbox message holds a reference (a random nonce, the SHA-256 hash of the id, the step's position, the deadline and the address up to the id) and a stand-in string where each placeholder was. When the sender sends the message it derives the id again from the nonce, the tenant, the run and the step under a key made from the `Secrets:Key` key ring, checks that its hash is the stored one, puts the address and the id in place of the stand-ins in a copy of the body, signs the copy and sends it. Nothing of the copy is written back. The stored message, the delivery row, `GET /api/webhook-deliveries`, the run and the logs never hold the id or the url, even when the receiver echoes them. The key ring is the one that protects secrets, so a rotated key still finds the ids of messages stored before the rotation.

- **A redelivery sends the same bytes.** After a failed try the sender sends the same id in the same body, with the same `X-Barako-Delivery` and `Idempotency-Key` (the message id), signed again with a new timestamp.
- **A new attempt sends a new id.** When the step runs again, it mints a new nonce, so a new id and a new hash, and a new message with a new message id. The old id answers 404.
- **Nothing changes without `ResumeOn`.** A message with no reference is sent exactly as it was stored, with the same body, the same message id (derived from the step's key alone) and the same headers.
- **No outputs.** A published message declares no paths to read, so the callback body is not read and the run resumes with none, even if the step carries capture parameters. Post `{}`.
- **A message that cannot be filled is dead-lettered.** If the stored hash matches the id derived under no key of the ring (the key was removed), or the message no longer names the tenant it was derived for, or the deadline has passed, the sender does not send. It dead-letters the message with a reason that names no secret.
- **An address goes only over https.** A `Request`, `Webhook` or `Publish` that resumes on a callback is refused an `http` URL unless `Webhooks:AllowInsecureSignedUrls` is `true`, with or without a `Secret`. See [webhooks.md](webhooks.md#signed-deliveries-need-https). A `Publish` is refused at save and again when the sender sends it, and the message is dead-lettered with no request made.
- **Keep the old key until the callbacks are done.** A parked message is derived from the key that minted it, so after a key rotation keep the old key in the ring until the longest `Timeout` of a `Publish` with `ResumeOn` has passed. A message whose key was removed is dead-lettered.
- **Upgrade every node first.** A node from a build without this change sends a parked message with its stand-ins unfilled and marks it delivered, so save a `Publish` with `ResumeOn` only once every node runs this build.
- **A dead-lettered message leaves the run parked.** The run does not fail early. It waits for its deadline, and then takes `OnTimeout` or fails as a timeout does. The dead letter shows in `GET /api/webhook-deliveries`.

## Watching the runner

The queue and the runner publish to `/metrics`, the Prometheus endpoint, which needs
`Metrics:ScrapeKey` (see `docs/upgrading-to-4.0.md` for the scrape config). These are the numbers
that answer "are workflows running" without a query against the database.

| Metric | Type | Labels | What it counts |
| --- | --- | --- | --- |
| `barakocms_workflow_runs_queued_total` | counter | `trigger`, `tenant` | Runs queued, by the kind of event that fired them. |
| `barakocms_workflow_attempts_claimed_total` | counter | none | Action attempts this node's runner claimed. |
| `barakocms_workflow_attempts_total` | counter | `action`, `outcome`, `tenant` | Attempts whose outcome this node recorded. A poll that parks a waiting step again is not an attempt and is not counted. |
| `barakocms_workflow_action_duration_seconds` | histogram | `action`, `tenant` | How long the action took, for those attempts. |
| `barakocms_workflow_runs_finished_total` | counter | `status`, `tenant` | Runs this node's runner finished. |
| `barakocms_workflow_runs_halted_total` | counter | `tenant` | Runs where a `Halt` action failed and later actions were skipped. |
| `barakocms_workflow_runner_last_pass_timestamp_seconds` | gauge | none | Unix time this node's runner last completed a pass. |
| `barakocms_workflow_due_runs` | gauge | none | Runs with an action that could be claimed now. |
| `barakocms_workflow_oldest_due_run_age_seconds` | gauge | none | Seconds since the oldest due run was queued. 0 when none is due. |
| `barakocms_workflow_backlog_measured_timestamp_seconds` | gauge | none | Unix time the two gauges above were last measured. |

The label values are fixed, so the number of series is too:

- `trigger` is `created`, `updated`, `deleted`, `published`, `unpublished`, `transition` or `other`.
  Every lifecycle transition is counted as `transition`, whatever it is called. 7 series at most.
- `outcome` is `succeeded`, `failed`, `retried`, `unknown` or `skipped`. `retried` is a failure the
  runner queued again, and `failed` is one it did not. `skipped` is the content having been deleted
  before the action ran. An action skipped behind a `Halt` was never attempted and is not counted
  here.
- `action` is the type of a registered action (`Email`, `Webhook` and so on, and any custom action
  the host registers), or `other`. A type no handler is registered for is counted as `other`, and so
  is every registered type past the first 50 a node sees. So `barakocms_workflow_attempts_total` is
  at most 51 actions times 6 outcomes (the five above and a spare `other`), 306 series, and a host
  with the seven built in actions has up to 40. The duration histogram has 15 series per action (12
  buckets from 50 ms to 5 minutes, `+Inf`, sum and count), 765 at most.
- `status` is `succeeded`, `failed`, `partially_failed` or `cancelled`. 4 series.

`tenant` is the slug of the tenant the run belongs to (`default` for the default tenant). The
series above multiply by the number of tenants, so a deployment with many tenants sets
`Metrics:TenantLabel` to `false` (environment variable `Metrics__TenantLabel`). The label stays on
every series and reads `all`, so a dashboard query does not change shape. The same label is on the
HTTP request metrics and on `barakocms_jobs_attempts_total`. It defaults to on.

No other label holds a workflow, a run, a content type or an error message. Whoever can read
`/metrics` learns how much workflow activity each tenant has, which action types it uses, how long
they take and how often they fail. That is the same kind of exposure as the request metrics
already there, which name every route and count its traffic.

What the numbers do not include:

- `runs_finished_total` counts a run when the runner writes its last outcome, or cancels what is
  left of it. A run cancelled through the API with nothing in flight is finished by the API and is
  not counted. A run that finishes, is retried by hand and finishes again is counted twice.
- An attempt is counted when its outcome is saved. An outcome that could not be saved (the node ran
  past its lease, or the run was written twice in between) is claimed but not counted, so
  `attempts_claimed_total` running ahead of `attempts_total` by more than what is in flight is a sign
  of that.
- The counters are per node and start at zero when the node starts. Sum them across nodes.

### The backlog gauges

`due_runs` and `oldest_due_run_age_seconds` are measured by the runner between passes and never by
a scrape. A scrape reads the last numbers.

```json
{
  "Workflows": {
    "BacklogIntervalSeconds": 30
  }
}
```

`Workflows:BacklogIntervalSeconds` is the least time between two measurements. The default is 30.
It takes 0 to 3600, and a value outside that range stops the API from starting, with an error that
names the setting. **0 switches the measurement off**: the three backlog gauges are then never
published, and the backlog alerts below have nothing to read, so remove them with it.

What a measurement costs: one count per tenant partition, which reads what a pass already reads
there to find what is due, and one more read of a single timestamp in a partition that has something
due. An idle runner makes a pass every 5 seconds, so at the default the measurement adds about one
partition sweep to every six the runner makes anyway. The partitions are the ones a pass orders:
those holding unfinished runs, or every registered tenant when the list comes from the tenant
registry (`Tenancy:DatabaseEnforcement` on, or `Multi` mode). A measurement stops after 10 seconds,
and that is the most it can hold up the next pass.

If a measurement fails or runs out of time, nothing is published and the gauges keep their last
values. The runner goes on to its next pass either way. The node logs one warning when the failures
start, naming the kind of failure, and then at most one every five minutes while they go on. That is
why the time of the measurement is published beside the numbers: old numbers are told apart by
their age. On a node where no measurement has ever finished, the three gauges are not published at
all, which is what the "never measured" alert below is for.

Every node measures the same database, so two healthy nodes report the same backlog. Do not sum
them.

What the age gauge does not catch on its own:

- **A runner that has stopped.** The runner measures the gauge itself, so the number freezes when
  the runner does. The last pass alert is the one that catches it.
- **A provider that is down.** A run that failed and is waiting on a retry is not due until its wait
  ends, and after five attempts it is `Failed` and no longer waiting at all. The failure ratio alert
  is the one that catches it.

What it does catch is a runner that is alive and not keeping up. A retried run's age is counted
from when it was first queued, so a run on its fifth attempt reads a few minutes old the moment it
comes due. Set the age threshold above that.

A node with `Workflows:RunnerEnabled` off publishes none of the four gauges.

### Alerts

Each expression below is evaluated per node (Prometheus adds an `instance` label to every series it
scrapes), except the failure ratio. With `max` over the nodes, one node whose runner had stopped
would be hidden by another whose runner had not.

**A node's runner has not completed a pass in ten minutes.** Fires once for each such node, while
the node still answers scrapes. A pass waits for its actions, so the threshold has to be longer than
the slowest action. A node that is down altogether drops out of this one, and `up == 0` reports it.

```
time() - barakocms_workflow_runner_last_pass_timestamp_seconds > 600
```

**A node has never completed a pass.** Fires for each scraped node that publishes no last pass:
its runner has not finished one since it started. It also matches a node with
`Workflows:RunnerEnabled` off, so leave those out by `instance`. Change `job` to the name in your
scrape config.

```
up{job="barakocms"} == 1 unless on (instance) barakocms_workflow_runner_last_pass_timestamp_seconds
```

**No node at all reports a pass.**

```
absent(barakocms_workflow_runner_last_pass_timestamp_seconds)
```

**Work has been due for fifteen minutes and is not being taken.** Read only from a node whose
measurement is fresh, so a node that stopped measuring cannot keep an old age firing. Use a few
times the measurement interval for the freshness. Every node with a fresh measurement fires
together, since they count the same database.

```
barakocms_workflow_oldest_due_run_age_seconds > 900
  and on (instance) (time() - barakocms_workflow_backlog_measured_timestamp_seconds < 120)
```

**A node's backlog numbers are old.** Its measurements have been failing or timing out for five
minutes, so the alert above says nothing for that node.

```
time() - barakocms_workflow_backlog_measured_timestamp_seconds > 300
```

**The backlog has never been measured.** The first is for one node, or for "no node at all". The
second fires for each scraped node that has never finished a measurement, which is the case where
the count does not fit in its 10 seconds from the start. Both also fire when
`Workflows:BacklogIntervalSeconds` is 0, so they go with the setting.

```
absent(barakocms_workflow_backlog_measured_timestamp_seconds)
```

```
up{job="barakocms"} == 1 unless on (instance) barakocms_workflow_backlog_measured_timestamp_seconds
```

**More than half the attempts of one action type are failing**, across all nodes, which is usually
a provider being down:

```
sum by (action) (rate(barakocms_workflow_attempts_total{outcome=~"failed|retried|unknown"}[10m]))
  / sum by (action) (rate(barakocms_workflow_attempts_total[10m])) > 0.5
```

Do not alert on queued against finished. A run cancelled through the API is queued and never
counted as finished, and so is a run of a workflow with no actions.

## Every try of an action, and what changed since

`GET /api/workflow-runs/{id}` returns the run with an `actions` list. Each action has:

| Field | Meaning |
|---|---|
| `ordinal`, `actionType`, `status`, `onFailure`, `haltedBy` | Which action it is and where it stands |
| `attempts` | How many tries so far |
| `nextAttemptAt` | When the next try is due, null when none is |
| `responseStatus`, `error`, `retryable`, `durationMs`, `completedAt` | The latest try |
| `history` | Every try, oldest first, up to 20 |
| `droppedAttempts` | How many older tries were dropped to stay within 20 |
| `outputs`, `compensation` | What the action produced, and its undoing |

Each `history` entry has `number`, `startedAt`, `finishedAt`, `outcome`, `responseStatus`, `error`, `retryable` and `durationMs`. A screen showing "Took", "Response" and "Next attempt in N s" reads `durationMs`, `responseStatus` and `nextAttemptAt` of the action, and the attempt list is `history`.


An action keeps a history of its tries. Each entry has the try number, when it started and finished, the outcome, the response status the remote call answered with, the error, whether it could be retried, and how long it took. The attempt itself still shows the latest try, so a client that ignores the history sees what it saw before.

The history holds the newest 20 entries, oldest first. When a twenty-first arrives the oldest is dropped and `droppedAttempts` goes up by one. A manual retry adds to the same history and never clears it. A run stored before this existed shows one entry built from what it has, and reading it does not rewrite it.

Errors are redacted before they are stored, on the attempt and in the history alike: bearer tokens, credential-shaped query parameters and the like are replaced, then the text is cut to 500 characters. The rules are in `CredentialRedaction` in the abstractions package, and the diagnostics module uses the same ones. Ids and addresses in error text are masked too, since an API key can look like a GUID; the run and action carry their ids in their own fields.

Worst case for the document is every action holding 20 entries with 500-character errors. One such entry is about 680 bytes of JSON, so one action is about 14 KB, and a run of ten such actions is about 137 KB. Compensation (`CompensationState.Attempts`) keeps no history.

`GET /api/workflow-runs` takes `changedSince` to read what changed. The first call passes a timestamp, and every response then carries a `cursor` to pass back. Runs come back oldest change first, ordered by `updatedAt` and then id, and paged with the usual `page` and `pageSize`. A page whose last run changed more than 5 seconds ago returns the cursor of that run. Any other page, with more behind it or not, returns a cursor 5 seconds behind now, so a run whose write committed late is still seen on the next poll. When a page lies wholly inside that margin and more follows, the cursor of its last run is returned instead, so a client always moves forward. That means a run can be returned twice, and a client should replace by id. The lag is 5 seconds, so a repeat is the worst case, never a skip, with one exception: a save held for more than 5 seconds on a lock can commit after the cursor has passed its stamp, and that run is missed until it is written again. This is accepted. Without `changedSince` the list is newest first as before and `cursor` is null.

Each run in the list carries `contentTitle`, the title of its entry as the caller may read it. A `changedSince` delta lists the runs that changed, and a run is not written when its entry's title changes, so the delta does not carry a new title for a run that was not otherwise touched. A client that shows titles keeps the one it has until it reads the run again, for example with the plain list or `GET /api/workflow-runs/{id}`.

The list response also carries `statusCounts`, the number of runs in each status for the current `contentId` filter, whatever the `status` filter and page, except that it is null when `changedSince` is given, since a poll should not pay for a count of the table. Each status is counted up to `statusCountCap` (1000), so the cost does not grow with the history. A status with more runs than that reports the cap, and its name is in `statusCountsCapped`, meaning "the cap or more". It carries too `succeededRetainedFrom` and `failedRetainedFrom`, the times before which the retention sweep removes finished runs (null when the sweep is off or keeps them).

`updatedAt` is set by the store on every write of a run and is indexed. A run written before it existed has none until it is next written.

## Live updates

There is no stream endpoint. Subscribe to the `workflow-runs` topic on the realtime hub (`/hubs/realtime`, see `docs/realtime.md`) and read what changed with `changedSince`:

```
await connection.InvokeAsync("Subscribe", "workflow-runs");
connection.On("changed", n => /* GET /api/workflow-runs?changedSince=<cursor> */);
```

The topic needs `view_workflow_runs`, the same capability as the list. A notice goes out to the tenant's subscribers each time a run is written, and holds only `{ topic: "workflow-runs", sequence: 0, streamId: <run id>, type: "WorkflowRun" }`. Runs are documents and not events, so there is no sequence and `GET /api/changes` does not take this topic. The list with `changedSince` is the read. A run written in another tenant is never announced to yours. Notices come from the server instance that wrote the run, so a client on a multi-instance host keeps a slow poll as a fallback.

Deleted runs send no notice. A live view that wants removals reads the list on a slow poll with the ETag, and a changed total or page body shows them.

The hub already runs over WebSockets, so the nginx and Caddy samples need nothing new for it.

When a client cannot use the hub, `GET /api/workflow-runs` sends a weak `ETag` and answers `304 Not Modified` with no body to a matching `If-None-Match`. The tag covers the runs, the page, the counts and the configured retention windows. It leaves out `cursor` and the retention dates, which move with the clock, so keep the cursor from the last 200. The query still runs; the saving is the body.

## Running one by hand, and how healthy a workflow is

`POST /api/workflows/{id}/run` with `{ "entryId": "..." }` queues one run of that workflow on that entry and answers 202 with `{ "runId": "..." }`. The run has trigger `Manual` and `startedBy` set to the caller, and the runner picks it up like any other. It needs `run_workflows` and read access to the entry. A role of your own that holds `manage_workflows` is given `run_workflows` once, on the first start after the upgrade, so it keeps being able to run what it could edit. The seeder records that it did and does not give it again, so a grant you remove from such a role stays removed. The seeded Admin and SuperAdmin roles are different: they get their default capabilities back on every start, like every other default capability, `run_workflows` included.

Refusals:

| Status | When |
| --- | --- |
| 404 | The workflow or the entry is not in the caller's tenant, or the caller cannot read the entry. |
| 400 | The entry's content type is not one the workflow runs on. |
| 409 | The workflow is switched off, or the entry fails its conditions (the body names the first one). |

Conditions are checked, not bypassed. A definition stored without an `Enabled` key counts as enabled.

Send an `Idempotency-Key` header to make a retry safe. The run id is derived from the tenant, the workflow, the entry and the key, so a repeat by the same caller answers 200 with the same `runId` and `repeated: true`, two requests at once make one run, and the same key on another workflow or entry, or from another caller, makes another run. The repeat holds until retention removes the run, not past it. This route reads the header itself, and the global idempotency filter leaves it alone.

The action is recorded in the audit log as `workflow.run.manual`, with the actor and the run id.

### Who a scheduled run acts as

A run on the Schedule trigger has no entry and so no author. It acts as the person who last saved the workflow, and asks again at every step whether that person may still do what the step does.

- Every save by a person (`POST /api/workflows`, `PUT /api/workflows/{id}`, and a configuration apply that a person runs) records the saver on the definition: `lastSavedBy` (the user id) is served on the workflow's response, and the tenant it was saved in is kept with it. A request cannot set either. Switching a workflow that runs on a clock on is a save by the person who switches it on: they are judged with the same rights check (403 with the missing rights when they fall short) and become the saver. Switching it off changes nothing. A save by a service principal key, a definition from the host's configuration file, and a definition a module seeded record no saver. A definition saved before this release has none until a person saves it again.
- When the clock queues a run, the run copies the saver's id (`runAsUserId` on the run) and every content type the workflow fires on. A step then reads and writes as that user: a `Query` or `ForEach` reads what the user may read, an `Email` reference or template dataset is read as the user, and the entries a step creates or updates, and the transitions it makes, are recorded as the user's. A step inside a `Conditional` acts exactly as the same step at the top level.
- A `Transition` is judged against the transition right of the user's role. A create is judged for field sensitivity and field sets as the user's stored roles say, so a field the user may not write is dropped as it is for a request. An `UpdateField` is asked for each target entry, as a request to update the entry is: the entry must be in a branch the user holds, the user needs the update right on it (a rule's conditions are read against it), the field must be in the update field set for it, and the user must be allowed to see the field, so a Sensitive field is refused without `view_sensitive`. A `CreateTask` step is asked the same of what it copies: a field outside the user's create field set refuses the step, and a field the user may not see is dropped. A write to `Status` is refused on a type that declares a lifecycle, as a request to change status is, since that type moves by a named `Transition`.
- A `ForEach` hands the user to each run it stages, so each staged run is judged against its own steps and fails, with the reason, if the user lost the right to them.
- Before each step starts, the user is loaded again, with their membership and roles, from the database and not from the permission cache. The run fails, with the reason in the step's error and nothing written, when the user no longer exists, is blocked, is in a tenant the deployment refuses (in `Tenancy:Mode` Multi, the default partition and a slug that is not a registered, active tenant), belongs to a tenant that is not active or has no active membership in it (in Single mode the default tenant and an unregistered slug need none), or no longer holds what the steps need (the rights a save asks: create, update and transition on each type the steps write, on every type the workflow fires on, the capabilities they name, read of what a query or template reads). The error is worded for the run: "The user this workflow runs as can no longer create 'X' entries." The failure is permanent: a retry a moment later asks the same user. The next scheduled run asks again, so giving the right back lets that run through. An edit to the workflow after a run was queued changes nothing for that run's own steps (the workflow a `ForEach` starts is read fresh when the step runs).
- A definition with no saver, or one whose recorded tenant is not the tenant it sits in, has no identity: its runs read as nobody, as they did before. The save-time refusal of a `ForEach` over data a visitor cannot read still applies to such a definition. For a definition a person saves, the check is whether that person may read the data.
- The audit entry `workflow.fan-out` names the user in `actorUserId`. Runs started by an event, by hand, or by a `ForEach` step are not affected.

## Running a workflow for each entry a query finds

A `ForEach` step takes a saved query and the name of another workflow, and stages one run of that workflow for each entry the query finds. The definitions stay flat: the parent has one step, the target is an ordinary workflow, and each entry's run is executed, retried and failed on its own.

```json
{ "type": "ForEach", "parameters": { "Query": "open-time-entries", "Workflow": "close-time-entry", "Cap": "500" },
  "capture": ["matched", "staged", "existing", "skipped"] }
```

- `Query` is a saved query's slug and `Workflow` is the target's name. Neither is filled in from entry data. The query is read as the user behind the event, as a Query step reads it, with the same checks on fields and entries. A parent on the Schedule trigger has no entry author, so it reads as the user who last saved the workflow (see "Who a scheduled run acts as"). A definition with no recorded saver reads as a visitor, who sees only the fields a type marks Public. Saving judges it the same way, and refuses a query the saver may not read, naming the field.
- `Cap` is the most runs the step stages. It defaults to 1000 and is at most 1000, the most rows a saved query returns. The saved query's own `limit` is not used.
- Each run is started as `POST /api/workflows/{id}/run` starts one: trigger `Manual`, no event of its own, for one entry. The target's conditions are checked per entry, and an entry that fails them, or is gone, is skipped and counted. The runs are staged in the tenant of the parent run, and the query reads only that tenant.
- A run's id is made from the parent run, the target workflow and the entry. A retry of the step, a takeover after its node stopped, or a run again by hand stages nothing for an entry that already has its run, and the output says how many it found. A second parent run is a second sweep and stages its own runs. Each staged run has the trigger key `fan-out:` plus the parent run's id without dashes, so the runs one step made can be found together. The repeat holds until retention removes the runs.
- The outputs are `matched`, `staged`, `existing` and `skipped`, as numbers, for a later step to read when the step captures them. `GET /api/workflow-runs` serves `staged` and `existing` only, as it serves nothing of a Query step: `matched` and `skipped` say how many entries the query's reader could see. The attempt's note holds the staged and existing counts and no entry id.
- Each time the step runs it writes one audit entry, `workflow.fan-out`, on the target workflow, with the target's name, the parent run's id and the four counts. No entry id is in it.
- The step holds the target workflow's definition lock from before it reads the target until the runs are saved, as a delete of that workflow does. A delete that got there first leaves no target to find, so nothing is staged. One that arrives later waits, and then cancels the runs the step staged.
- **Over the cap, the step fails for good and stages nothing.** The step asks the query for one row more than the cap to see whether there are more, and may read 1001 rows for that, so a `Cap` of 1000 stages up to 1000 entries and refuses 1001. Staging the first part instead would leave a sweep that looks done, with no list of what was left, and a retry could pick a different part when the order has ties. After a failure raise `Cap` for the next run, or narrow the query and retry the step. A retry keeps the `Cap` the run was given, and reads the query as it is saved then, so narrowing the query is what a retry picks up.

Saving refuses a workflow when:

- the target does not exist in the tenant, or two workflows have its name. A configuration document that holds both the parent and its target saves them together, and applies the targets first;
- the target has a `ForEach` of its own, anywhere in its steps. A workflow a `ForEach` starts cannot start another, so one step can never cause more than `Cap` runs. The same check stops a workflow that is already a target from being saved with a `ForEach`, and from being changed so it runs on a clock or reads a transition;
- the target runs on a clock (the Schedule trigger), or its steps read `transition.` or `schedule.` placeholders, since a run started for an entry has neither;
- the target does not run on the content type the query finds;
- the parent fires on any event but a manual start or a clock (Created, Updated, Published, Unpublished, Deleted or a transition) of a type the target writes (UpdateField, Transition, CreateEntry, CreateContent or CreateTask). Nothing in the engine stops a workflow's own write from firing the workflows that listen for it, so each fan-out would start the next. The same check runs when the target is saved, and again when the step runs, against the parent as it is stored then;
- the `ForEach` is inside a Conditional or a compensation. It is a step of the workflow;
- the saver does not hold `run_workflows`, or may not read everything the query reads;
- the saver could not have written the target's own steps: it is asked for the rights those steps need (create, update and transition on their types, the capability each step names, the queries and templates they read), as if the saver had put them in the parent;
- `Cap` is not a whole number from 1 to 1000.

A workflow that a `ForEach` starts cannot be deleted or renamed. `DELETE /api/workflows/{id}` and a `PUT` that changes the name answer 409 and name the workflows whose step starts it. Switching it off is allowed, and the step then fails for good until it is switched on. The target, its conditions and its steps are checked again when the step runs, since any of them can change after the parent is saved.

`GET /api/workflows/health` (needs `view_workflow_runs`) is paged by workflow. Each item has the last 10 finished runs, `successRate`, `finishedRuns` and `averageActionDurationMs`. The rate is succeeded over succeeded, failed and partially failed in the window. Pending, running and cancelled runs are left out, and a workflow with no finished run has a null rate. `windowDays` defaults to 7 and is clamped to what retention keeps (at most 90); the response says the window it used. The average skips actions with no recorded duration and looks at the newest 200 runs in the window.

The `lastOutcomes` list includes cancelled and abandoned runs. Workflows are ordered by name, then id.

The same response also carries the tenant's last 24 hours, whatever the page or `windowDays`:

| Field | Meaning |
| --- | --- |
| `runs24h` | Runs created in the last 24 hours, any status. |
| `recent` | The newest ten runs, newest first, each with `runId`, `workflowId`, `status`, `createdAt` and `outcome`. |
| `successRate` | Succeeded over succeeded, failed and partially failed in the last 24 hours, 0 to 1. Null when none has finished. |
| `verdict` | `ok`, `warn` or `bad`. |
| `summary` | One line saying the same. |
| `workflows` | The rate and verdict per workflow that ran in the last 24 hours, by name, at most 100. |

`outcome` is `ok` for Succeeded, `warn` for PartiallyFailed and `bad` for Failed. Pending, running, parked and cancelled runs are listed with their own `status`, have a null `outcome`, and are left out of the rate. The verdict is `ok` at 90 percent and up, `warn` at 70 percent and up, otherwise `bad`. A tenant with no finished run in the last 24 hours is `ok`. The thresholds are `WorkflowHealthRules.OkAtOrAbovePercent` and `WarnAtOrAbovePercent`, and nothing else in the code states them. The reads group on the indexed `CreatedAt` and `Status`, so no run is loaded to count it.

`GET /api/workflow-runs` also takes `range` (`24h`, `7d` or `30d`), or `from` and `to`, and `series` (`hour` or `day`), the same as `GET /api/contents/counts`. `statusCounts` then counts the runs created in that window under the same `contentId` and `workflowId` filters, and the response adds `window`, `previousStatusCounts` (the window of the same length before it, for a delta) and, with `series`, `series`: one entry per bucket with `start`, `total` and `counts` by status. The runs listed are not narrowed by the window. A window is at most 90 days and a series at most 200 buckets, 400 past either. `from` and `to` are ISO 8601, read as UTC when they have no zone. With `changedSince` the window is ignored, not even checked, and no counts are returned, as before.

`GET /api/workflow-runs` takes `workflowId`. `statusCounts` follow it. When you page with a `changedSince` cursor, send the same filters (`workflowId`, `contentId`, `status`) on every page: the cursor does not remember them.

### Running a sweep twice: a uniqueness rule and the steps that write entries

A sweep that records one entry per day, such as an absence, is run again by a catch-up or a retry, and the type's uniqueness rule (for example one absence per Teacher and Date) refuses the second entry. A `CreateEntry` step treats that refusal as final: the step fails at once, is not retried, and the attempt keeps the rule's own words, the ones `POST /api/contents` answers 409 with. It names the rule and the type, and not the entry that holds the values, since the person reading the run may have no right to read it. A refusal because another write of the same values has not finished is the one that may pass later, so that one is still retried.

A write to a type with a field change running is not a uniqueness refusal and is not final: the field change finishes and the same write then passes. `CreateEntry` and `CreateContent` fail that attempt as retryable with a text that says the type is busy, whether the checks or the writer found it so, and it is retried with the normal backoff. After five tries the step stops with the busy text, and the run can then be retried by hand once the change is done. When a missing branch or any other refusal comes with it, the step fails once, since that refusal does not pass by waiting.

Every step that writes an entry treats a uniqueness refusal the same way: `CreateContent`, `CreateTask`, `UpdateField` (a value another entry already holds) and `Transition` (a move into a state where another entry holds the values). Each fails at once and is not retried. `CreateContent`, `CreateTask` and `UpdateField` record `The <type> entry was refused: ` and then the rule's words, and `Transition` records the rule's words alone. A numbering refusal, such as a number that does not fit the series or one already issued, is permanent in `CreateEntry` and `CreateContent` too. `CreateEntry` records it as `The <type> entry was refused: ` and then the reason, and `CreateContent` records the reason alone. Only `CreateEntry` takes `SkipIfExists`.

Set `SkipIfExists` to `true` on the step to count the refusal as done. The step then succeeds with the output `skipped` set to `true` and writes nothing, as a `Transition` of an entry already in its end state does. No id is returned, because the refusal does not say which entry holds the values. `SkipIfExists` covers a uniqueness rule only: a missing field or any other refused value still fails the step. It takes `true` or `false` (false is the default), or a value that is wholly one placeholder, resolved when the step runs. A placeholder that resolves to blank counts as false, and saving refuses any other text.

When `skipped` is `true` the step has no `Id` output, so a later step that reads `{{actions.N.Id}}` fails and is retried until its attempts run out. Guard such a step with a Conditional on `skipped`.

## Tracing a run and what it created

An action that creates entries reports them in its result with `WorkflowActionResult.Success(outputs, created)`, each a `CreatedRef(ContentType, Id, Number)`. They are kept on the attempt as `Created`, and only when the attempt succeeds. An entry a run created through `IContentCreator` also carries the run's id in `Content.SourceRunId`. That field lives on the document only, so a projection rebuild loses it; the attempt's `Created` list is the record.

`GET /api/contents/{id}/runs` lists the runs of an entry, newest first, capped at 100. With `includeCreated=true` it also lists the runs whose actions created the entry. It needs the `ViewWorkflowRuns` capability, and a caller who cannot read the entry gets 404.

A module can fire its trigger with a key: `IWorkflowTriggers.FireAsync(trigger, content, triggerKey, ct)`. A second fire with the same key, for the same entry and workflow, queues nothing, so a retried request starts the work once. A null key queues a run every time. The key is kept on the run as `TriggerKey`.

A workflow can name a role in `NotifyRoleOnFailure`. It is stored and returned by the workflow API; a module that wants to tell that role about a failed run implements `IWorkflowRunFailureHandler`.

## This is not an audit trail

Say it plainly, because a retention setting is exactly the kind of thing that quietly becomes a
compliance control.

The sweep removes operational records. The audit entries a retry writes are separate documents and
are not touched by any of this. If you need workflow history kept for longer than the operational
window, export it: a longer retention window is a database that grows without bound, and it is still
not an audit trail, because a run can be deleted by an operator changing a setting and nothing
records that it was.

## How it runs

Hourly, on one instance at a time. It takes a Postgres advisory lock the way the scheduled content
sweep does, so a two-node deployment does not have both nodes deleting the same batch. Deletion is
batched and bounded, five hundred runs per batch and twenty batches per tick, so a backlog is worked
through over a few hours rather than in one transaction that holds a connection all night.

The first sweep waits two minutes after start, so a rollout finishes booting before anything is
deleted.
