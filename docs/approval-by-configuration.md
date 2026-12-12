# Approval by configuration: an invoice, end to end against the API

A clerk raises an invoice and submits it. A manager, who may not edit the amount, approves it. The
clerk cannot approve, not even their own, and the manager cannot change what they are approving.
When the approval lands, the supplier gets an email. None of that is code: it is a content type
with a lifecycle, two roles with a transition permission each, one workflow on the `Approve`
transition, and a sender address in settings. This page walks that scenario against a running
instance, one curl per step, with the status code each one answers.

Every request below was run against the test host in this order and answered the code shown. The
pieces it uses are on master and tested: a lifecycle per type (`Models/ContentTypeDefinition.cs`,
`Infrastructure/Services/ContentTransitioner.cs`, `ContentLifecycleTests`), permission on a transition
(`Infrastructure/Services/PermissionResolver.cs`, `TransitionPermissionTests`), a workflow that
fires on a transition (`Features/Workflows/WorkflowProjection.cs`) and email from settings
(`Features/Settings/Email/Endpoints.cs`, [configuring email](configuring-email.md)).

## Before you start

Bring up the [quickstart](../quickstart/) and export the base URL. The seeded administrator is
`ADMIN_USERNAME` / `ADMIN_PASSWORD` from your `.env`.

The quickstart pulls `ghcr.io/baryodev/barako-cms:latest`, which has lifecycles (they shipped in
4.0.0).

```bash
BASE=http://localhost:5005
```

Two settings are not in the quickstart compose and matter here. Add them under `environment:` of
the `api` service when the step says so, then `docker compose up -d api`.

| Key | Why |
| --- | --- |
| `Auth__RequireEmailVerification: "false"` and `Auth__AcknowledgeUnverifiedRegistration: "true"` | Step 4 registers two users. Registration emails a confirmation link. With no SMTP host set the suite image's mock logs the recipient and subject only, so either way the link never reaches anyone. The first key turns verification off and the API refuses to start unless the second one says you meant it (`EmailVerificationOptions.Validate`). Remove both once the users exist. |
| `Lifecycle__AllowSelfTransition__invoice__Submit: "true"` | Step 6. Whoever raised an entry may not move it on, by default. This lets the clerk submit their own invoice, and only on the `invoice` type. |

The examples use `jq` to pull ids out of responses. Read them off the JSON by eye if you do not have
it.

## 1. Sign in as the administrator

```bash
ADMIN=$(curl -s -X POST $BASE/api/auth/login -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"YOUR_ADMIN_PASSWORD"}' | jq -r .token)
```

Answers `200` with `token`, `expiry`, `refreshToken`. The seeded admin holds `SuperAdmin` and
`Admin`, which is what the declaration steps below need.

## 2. Declare the invoice type with its lifecycle

```bash
curl -s -X POST $BASE/api/content-types -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{
  "name": "invoice",
  "displayName": "Invoice",
  "fields": [
    { "name": "Number",        "displayName": "Number",         "type": "string",  "isRequired": true },
    { "name": "Amount",        "displayName": "Amount",         "type": "decimal", "isRequired": true },
    { "name": "SupplierEmail", "displayName": "Supplier email", "type": "email",   "isRequired": true }
  ],
  "lifecycle": {
    "states": ["Draft", "Submitted", "Approved"],
    "initialState": "Draft",
    "transitions": [
      { "name": "Submit",  "from": "Draft",     "to": "Submitted" },
      { "name": "Approve", "from": "Submitted", "to": "Approved" }
    ]
  }
}'
```

`200` with `{"id": ..., "name": "invoice", "eventSourced": false}`.

The transitions are named, and the names are the whole point. A permission attaches to `Approve`
and a workflow fires on `Approve`. "Set the state to Approved" cannot be governed; "Approve" can.
An initial state not in `states`, a transition from or to a state not in `states`, or a
transition to its own state, is refused at declaration.

`ContentStatus` (Draft, Published, Archived) is untouched by any of this. It still decides whether
public delivery serves an entry. An approved invoice is not a published one.

## 3. Two roles: one raises, one approves

The clerk may create, read and update an invoice and perform `Submit`. The approver may read and
perform `Approve`, and nothing else.

```bash
CLERK_ROLE=$(curl -s -X POST $BASE/api/roles -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{
  "name": "InvoiceClerk",
  "description": "Raises invoices",
  "permissions": [{
    "contentTypeSlug": "invoice",
    "create": { "enabled": true },
    "read":   { "enabled": true },
    "update": { "enabled": true },
    "transitions": { "Submit": { "enabled": true } }
  }]
}' | jq -r .id)

APPROVER_ROLE=$(curl -s -X POST $BASE/api/roles -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{
  "name": "InvoiceApprover",
  "description": "Approves invoices",
  "permissions": [{
    "contentTypeSlug": "invoice",
    "read": { "enabled": true },
    "transitions": { "Approve": { "enabled": true } }
  }]
}' | jq -r .id)
```

Both answer `200` with `{"id": ..., "message": "Role created successfully", "unknownCapabilities": []}`.

`transitions` is separate from `update`, and not implied by it. A transition the role does not name
is refused, rather than falling back to the update rule. That fallback would be the obvious way to
keep old roles working and it would grant approval to everyone who can edit, which is the defect
this exists to remove. Case does not matter: a rule stored as `approve` matches a transition
declared `Approve`.

## 4. Two users in those roles

Add the two `Auth__` keys from the table above and restart the API, then register both accounts.

```bash
PASS='Walkthrough-Pass-2026!'
for u in clerk approver; do
  curl -s -X POST $BASE/api/auth/register -H 'Content-Type: application/json' \
    -d "{\"username\":\"$u\",\"email\":\"$u@example.com\",\"password\":\"$PASS\"}"
done
```

Each answers `200` with `"If that email address can be registered, we have sent it a link to
confirm it."` whatever happened, so the endpoint does not say which addresses exist. With
verification off the account is created on the spot. With it on (the default) the confirmation
link arrives by email and `POST /api/auth/register/verify` with `{"token": "...", "password": "..."}` (the password chosen at registration) completes it;
that is the path to use once a real provider is configured.

The password policy is twelve characters with upper, lower, a digit and a symbol. Registration is
rate limited to five per hour per client.

Sign both in, find their ids, and assign the roles. Listing users takes `SuperAdmin`.

```bash
CLERK=$(curl -s -X POST $BASE/api/auth/login -H 'Content-Type: application/json' \
  -d "{\"username\":\"clerk\",\"password\":\"$PASS\"}" | jq -r .token)
APPROVER=$(curl -s -X POST $BASE/api/auth/login -H 'Content-Type: application/json' \
  -d "{\"username\":\"approver\",\"password\":\"$PASS\"}" | jq -r .token)

USERS=$(curl -s "$BASE/api/users?page=1&pageSize=50" -H "Authorization: Bearer $ADMIN")
CLERK_ID=$(echo "$USERS" | jq -r '.items[] | select(.username=="clerk") | .id')
APPROVER_ID=$(echo "$USERS" | jq -r '.items[] | select(.username=="approver") | .id')

curl -s -X POST $BASE/api/users/$CLERK_ID/roles -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d "{\"roleId\":\"$CLERK_ROLE\"}"
curl -s -X POST $BASE/api/users/$APPROVER_ID/roles -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d "{\"roleId\":\"$APPROVER_ROLE\"}"
```

Logins answer `200` with a token. Both assignments answer `200` with
`{"message": "Role assigned to user successfully"}`. A user or role id that does not exist is a
`404`, not a success. The tokens issued before the assignment keep working: roles are read from the
stored user on every request, not from the token.

## 5. The clerk raises an invoice

```bash
INVOICE=$(curl -s -X POST $BASE/api/contents -H "Authorization: Bearer $CLERK" \
  -H 'Content-Type: application/json' -d '{
  "contentType": "invoice",
  "data": { "Number": "INV-1001", "Amount": 1250.00, "SupplierEmail": "supplier@example.com" }
}' | jq -r .id)
```

`200` with `{"id": ..., "version": 1}`. The entry starts in `Draft`, the lifecycle's initial state.

## 6. The clerk submits it, and is refused

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X PUT $BASE/api/contents/$INVOICE/status \
  -H "Authorization: Bearer $CLERK" -H 'Content-Type: application/json' \
  -d '{"transition": "Submit"}'
```

`403`. The clerk's role grants `Submit`, so this is not the permission. It is the self transition
rule: the person who raised a record may not move it on, and the check reads `CreatedBy`, so a
later edit by somebody else does not launder it. `SuperAdmin` does not bypass it either. The API
log says why:

```
Refused a self transition of <id> by its creator. Set Lifecycle:AllowSelfTransition:invoice:Submit to allow it.
```

Whether a raiser may submit their own work is a policy, and organisations answer it differently. It
is refused by default because that is the direction that can be relaxed later. Add
`Lifecycle__AllowSelfTransition__invoice__Submit: "true"` to the `api` service, restart, and run the same
request again. The key names the content type, so another type with a `Submit` transition is still
refused. The older `Lifecycle__AllowSelfTransition__Submit` (no type) still works and allows `Submit`
on every type that has it; the host logs a warning at start when it is set.

```
200  {"message": "Submit moved this entry to Submitted"}
```

The switch is per transition. Allowing `Submit` says nothing about `Approve`, which stays refused
for the raiser even if the role granted it.

## 7. The wrong person, the wrong action, the wrong shape

The clerk tries to approve their own submission:

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X PUT $BASE/api/contents/$INVOICE/status \
  -H "Authorization: Bearer $CLERK" -H 'Content-Type: application/json' \
  -d '{"transition": "Approve"}'
```

`403`. The role has `update` enabled and no `Approve` transition, and update does not stand in for
it. It is a `403` and not a `409`, deliberately: `409` would read as "not yet, come back once it is
submitted", and the clerk can never approve at any state.

The approver tries to change the amount:

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X PUT $BASE/api/contents/$INVOICE \
  -H "Authorization: Bearer $APPROVER" -H 'Content-Type: application/json' \
  -d '{"data": {"Amount": 1.00}, "version": 2}'
```

`403`. A transition permission does not confer update, which is the other half of separation of
duties. The approver approves an amount they cannot touch.

Sending a status to a type that has a lifecycle:

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X PUT $BASE/api/contents/$INVOICE/status \
  -H "Authorization: Bearer $APPROVER" -H 'Content-Type: application/json' \
  -d '{"newStatus": "Published"}'
```

`400`. A type with a lifecycle takes `transition`; a type without one takes `newStatus`, as every
type did before lifecycles existed. Sending both, neither, or the wrong one for the type is refused
rather than resolved by precedence.

## 8. A workflow on the approve transition

```bash
curl -s -X POST $BASE/api/workflows -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{
  "name": "Invoice approved: tell the supplier",
  "triggerContentType": "invoice",
  "triggerEvent": "transition:approve",
  "actions": [{
    "type": "Email",
    "parameters": {
      "To":      "{{data.SupplierEmail}}",
      "Subject": "Invoice {{data.Number}} approved",
      "Body":    "Invoice {{data.Number}} for {{data.Amount}} was approved."
    }
  }]
}'
```

`200`, and the response carries `"triggerEvent": "transition:Approve"`: the trigger is stored in
the casing the type declares, because trigger matching compares it with an equality query and a workflow
saved as `transition:approve` would otherwise never fire. The trigger is the transition name, not
the state it lands in. "State is now Approved" also describes an administrator correcting a
mistake, and a supplier notification is the thing that most needs not to fire on that.

`{{data.Field}}` reads the entry's fields; `{{id}}`, `{{contentType}}`, `{{status}}` and
`{{createdAt}}` are also available (`GET /api/workflows/variables` lists them). The
`Email` action needs `To`, `Subject` and `Body`. Values in `Body` are HTML-encoded, and values in
`Subject` and `To` lose their line breaks: see "Values in a workflow email" in
[configuring-email.md](configuring-email.md). Dates, amounts, the author and the transition are
under [Placeholders](#placeholders) below.

A workflow on a transition the type does not declare is refused:

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X POST $BASE/api/workflows \
  -H "Authorization: Bearer $ADMIN" -H 'Content-Type: application/json' \
  -d '{"name":"bad","triggerContentType":"invoice","triggerEvent":"transition:Pay",
       "actions":[{"type":"Email","parameters":{"To":"x@example.com","Subject":"s","Body":"b"}}]}'
```

`400`, naming the declared transitions. A workflow that saves and never fires looks exactly like
one that fires and fails, so the name is checked when it is saved.

One workflow can fire for several types. Send `"triggerContentTypes": ["invoice", "credit-note"]`
alongside or instead of `triggerContentType`; the workflow fires for `triggerContentType` and every
type in the list. The response carries both: the list with every type, and `triggerContentType`
holding the first. A blank entry is refused. With a transition trigger, every listed type has to
exist and declare that transition with the same spelling, and each one that does not is named in
the `400`.

Events work the same way. Send `"triggerEvents": ["Published", "Unpublished"]` alongside or instead
of `triggerEvent`; the response carries the list with every event and `triggerEvent` holding the
first. An event fires a workflow once, however many list entries it matches.

`Unpublished` fires when a Published entry changes to any other status. The status before the
change is read from the entry's event stream. An entry with no status on record there (seeded, or
stored without events) fires no `Unpublished` on its first status change; the API logs that at
Information with the entry's id and type. Later changes are on record and fire as usual.

`Deleted` fires when an entry is erased. Its run carries the entry's id and content type only:

- A `Deleted` workflow with conditions is saved but never fires, because its conditions read data
  that is gone.
- `{{id}}` and `{{contentType}}` resolve as usual. `{{status}}`, `{{createdAt}}` and
  `{{updatedAt}}` resolve to nothing, and a `{{data.X}}` token is left as written.
- A `Conditional` action whose condition reads `{{status}}` or `{{data.X}}` fails, and is not
  retried. A condition on `{{contentType}}` works.
- A `Webhook` body holds `event`, `tenant`, `contentId` and `contentType` and nothing else (see
  [webhooks.md](webhooks.md)).
- A custom `IWorkflowAction` is told by its `TriggerEvent` parameter, which is `Deleted`. The
  `Content` it is handed has the entry's `Id` and `ContentType`; every other member is a default
  and not a stored value, so the action should not send or store them.

## 9. The sender, from settings

```bash
curl -s $BASE/api/settings/email -H "Authorization: Bearer $ADMIN"
```

`200` with `apiKeySet`, `apiKeySource`, `fromAddress`, `fromAddressSource`, `updatedAt`,
`updatedBy` and `providerRegistered`. Each source is `Stored`, `Configuration` or `None`, so the
screen can say where a value came from. The key itself is never in the response.

The quickstart's default image is the suite, which carries the SMTP provider. With no
`SMTP_HOST` set it registers nothing and the mock logs each message's recipient and subject and
delivers nothing, as the core-only image (`barako-cms-decaf`) does. Set `SMTP_HOST` and
`SMTP_FROM` in `.env`, or store the sender here, which wins over the deployment's value and takes
effect on the next send with no restart:

```bash
curl -s -X PUT $BASE/api/settings/email -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{"fromAddress": "Accounts <accounts@example.com>"}'
```

`200` with `"fromAddressSource": "Stored"`. `apiKey` goes in the same request when you have one; it
is stored encrypted and never returned. This endpoint is `SuperAdmin` (the `ManageEmailSettings`
capability), not `Admin`, because redirecting where the system's mail comes from redirects every
password reset in the deployment. [Configuring email](configuring-email.md) has the precedence
rules and the test send.

## 10. The approver approves

```bash
curl -s -X PUT $BASE/api/contents/$INVOICE/status -H "Authorization: Bearer $APPROVER" \
  -H 'Content-Type: application/json' -d '{"transition": "Approve"}'
```

`200` with `{"message": "Approve moved this entry to Approved"}`.

The transition is appended to the entry's event stream, the workflow projection picks it up, and
the runner sends the email. On the test host the message recorded was:

```
to: supplier@example.com
subject: Invoice INV-1001 approved
body: Invoice INV-1001 for 1250 was approved.
```

On a quickstart with no key the run records the provider's refusal instead, and on the core-only
image the mock logs the recipient and subject. Either way the run is on record:

```bash
curl -s "$BASE/api/workflow-runs?contentId=$INVOICE" -H "Authorization: Bearer $ADMIN"
```

`200`, one run for the workflow, with an `Email` action, its status and its error if it had one.
The runner polls every five seconds, so allow that long. [Workflow runs](workflow-runs.md) covers retries and retention.

The entry's history shows the moves as `Transitioned` entries:

```bash
curl -s $BASE/api/contents/$INVOICE/history -H "Authorization: Bearer $ADMIN"
```

`200`, with `changeType` `Created`, `Transitioned`, `Transitioned`.

Approve it again:

```bash
curl -s -o /dev/null -w '%{http_code}\n' -X PUT $BASE/api/contents/$INVOICE/status \
  -H "Authorization: Bearer $APPROVER" -H 'Content-Type: application/json' \
  -d '{"transition": "Approve"}'
```

`409`: `'Approve' moves Submitted to Approved, and this entry is Approved.` The approver is told
the state because they are entitled to act on it. A caller with no rights on the type gets a bare
`403` from the same request and is told neither the entry's state nor the type's transitions. A
second run does not fire, and the supplier is not emailed twice.

`Lifecycle:EnforceTransitions` (default on) is what makes that a `409`. Off, the move is allowed
and logged at warning level, which exists for a deployment whose entries predate its rules.

## What each answer meant

| Request | Caller | Answer | Why |
| --- | --- | --- | --- |
| `Submit` on own invoice | clerk | `403` | Self transition, refused by default |
| `Submit` on own invoice, `Lifecycle:AllowSelfTransition:invoice:Submit` on | clerk | `200` | Policy relaxed for that one transition |
| `Approve` | clerk | `403` | Role grants update and Submit, not Approve; update does not imply it |
| `PUT /api/contents/{id}` | approver | `403` | Role grants Approve, not update |
| `{"newStatus": ...}` on a lifecycle type | approver | `400` | Wrong shape for the type |
| Workflow on `transition:Pay` | admin | `400` | Not a declared transition |
| `Approve` from Submitted | approver | `200` | Granted, in order, not the raiser |
| `Approve` from Approved | approver | `409` | Out of order, and the caller may know that |

## A transition that requires fields

This part is not in the walkthrough above and its requests were not run against the quickstart. It
is tested by `TransitionRequiredFieldsTests`.

A transition can name fields of the type that must be sent with the move, and fields that may be:

```json
{ "name": "Reject", "from": "Submitted", "to": "Rejected",
  "requiredFields": ["RejectionReason"], "optionalFields": ["RejectionNote"] }
```

Both lists are optional and empty by default. Each name has to be a field the type declares, and a
name may appear once across the two lists; anything else is refused when the type is saved.

The values go in `data` on the same request that makes the move:

```bash
curl -s -X PUT $BASE/api/contents/$INVOICE/status -H "Authorization: Bearer $APPROVER" \
  -H 'Content-Type: application/json' \
  -d '{"transition": "Reject", "data": {"RejectionReason": "No receipt attached"}}'
```

- Without a value for `RejectionReason` in `data` the answer is `400` naming the field, and the
  entry stays where it was. A blank string and `null` count as no value. A value already on the
  entry does not count either: an entry rejected, sent back and rejected again needs a reason of
  its own, or the workflow would send the first one out a second time.
- `data` may carry only the fields the transition declares. Any other key is a `400`, and the
  answer lists the fields the transition takes without repeating the key that was sent.
- The caller needs the transition permission and not `update`. That is how a reviewer who may not
  edit the entry still records why they rejected it, and the declared lists are the limit of what
  they can write.
- The values are checked the way an update checks them: a field the caller may not see is put back
  to its stored value, the type's validation runs over the whole entry (required fields, types and
  `validationRules`), and before-save hooks run. A reviewer who may not see a required field cannot
  send it, so the move is refused with the field named, whatever the entry already holds.
- The permission checks run first. A caller who may not perform the transition gets the same bare
  `403` as before and is not told which fields it requires.
- The values and the move commit together. The entry's history shows an `Updated` beside the
  `Transitioned`, and a workflow on `transition:Reject` reads `{{data.RejectionReason}}`. A workflow
  on `Updated` fires too, because the data did change.
- When `data` is sent, an edit to the entry by somebody else that commits while the move is in
  flight makes the move a `409`, and an edit that committed just before is kept. The move does not
  write another writer's field back to what it was.
- `data` sent to a transition that declares no fields, or with `newStatus`, is ignored.

The requirement is checked where a transition is made, which is `IContentTransitioner`: this
endpoint calls it, and so does any code that moves an entry (see the next section).
Scheduled publishing, `UpdateField`, collection pushes and syncs change `status` and never the
lifecycle state. A workflow can still blank the field afterwards: this is a check on the move, not
a rule the entry keeps.

A config apply replaces a type's fields and keeps its lifecycle, so it refuses a document that leaves
out a field a stored transition names, one that changes what a stored transition requires, and one
whose new lifecycle names a field the document's type does not declare. A stored transition that
names a field the type does not have anyway is skipped for that name and logged at warning level,
and the rest of what it requires still applies.

## Editing a lifecycle after the type exists

`PUT /api/content-types/{name}/lifecycle` replaces a stored type's states, initial state and
transitions, with the fields each transition requires or takes. It needs `manage_content_types`
(`SuperAdmin` and `Admin` by default), the same as creating the type. The body is
`{ "lifecycle": { "states": [...], "initialState": "...", "transitions": [...] }, "dryRun": false }`.
The edit rewrites no entry, so get, list and the change feed follow the new lifecycle at once.

A save sends the version it started from as `If-Match`, the way `PUT /api/contents/{id}` does. The
version is the type's stored document version, sent as a quoted ETag. Read it from the `version`
field of the type in `GET /api/content-types`, or from the `ETag` header and `version` field of
the last edit's 200. A save with no `If-Match` is `428`, one that is not a version is `400`, and a
stale one is `412`: the type changed since it was loaded, nothing is stored and no audit row is
written. The 412 body has `status`, `title`, `errors`, and the current `lifecycle` and `version`
so a client can reload. The version is read under the type lock, so of two edits that started from
the same version the second is refused. Any change to the type moves its version, not only a
lifecycle edit. A dry run needs no `If-Match`, and one that sends a stale version gets the same 412.

A type with no lifecycle gets one only while it has no entries. The lifecycle is checked the way
create checks it, and a transition naming a field the type does not declare is a 400.

What is refused, with 409, while anything stands in the way:

- **A state an entry holds.** Removing a state, or renaming it, is refused while any entry is in
  it. Entries are counted in the database, ignoring case, in this tenant and in every branch, and
  an entry with no stored state counts under the initial state. The body gives each state with its
  count. A case-only rename is a rename: an entry in `Approved` blocks `APPROVED`. Reordering
  states or transitions, and changing the spelling of a state no entry is in, are allowed.
- **A new initial state.** Changing it is refused while the type has any entry, event sourced or
  not, because an entry with no stored state reads as the initial state.
- **A transition that is removed or changed.** A transition counts as changed when its name, its
  from or its to differs, ignoring case, except that a workflow trigger and a module's seeded
  transitions match the name by spelling, so renaming `Approve` to `ApproVe` counts for those. It
  is refused while a role grants it on this type (`role`), a workflow is triggered by it
  (`workflowTrigger`), a workflow has a Transition action that makes it, nested or compensating
  ones included (`workflowAction`), a rule runs on it (`rule`), or a workflow run carries it
  (`workflowRun`, with the number of runs in `count`): one that is pending or running, or one
  whose rollback is still pending a compensation that makes it.
- **A state that is removed or renamed.** Also refused while a rule on this type or another one
  names it, in `inState` or in the `state` list of a condition on this type (`rule`), while a
  uniqueness rule applies in it (`uniqueness`), or while a date schedule sweeps it (`schedule`).
  A schedule matches the state by spelling, so a case-only rename of a state it names is refused.
- **What a module seeded.** A module that seeds a type with a lifecycle keeps it. Each time the
  seed runs, core records the module name and the states, transitions (name, from, to) and initial
  state the module passed. The record is kept on the default tenant, where module seeding runs. While that module is registered in the host, an
  edit is refused (`module`, with the module in `name`) if it removes or renames a seeded state,
  removes or renames a seeded transition or changes its from or to, or changes the initial state
  while it is still the seeded one. Adding states and transitions is allowed, and something the
  tenant already removed does not block. A record for a module that is no longer registered gives
  no floor. A module that overrides only the obsolete session-based `SeedAsync` records nothing and
  gets no floor: it needs the `IModuleSeedContext` overload and `EnsureContentTypeAsync`.
- **A warning, not a refusal.** An email template of a workflow on this type that links to a
  removed or changed transition with `links.transition` or `links.action` is listed under
  `warnings` with the kind `templateLink`. The edit still applies and the link is left out of the
  email.

There is no `force` and no mapping of entries to another state. To rename a state that entries
hold, add the new state, move the entries through a transition into it, then remove the old state
with a second edit.

The body of a refusal has the `status`, `title` and `errors` every 409 has, and `blockers` and
`warnings` with one object per finding:

```json
{
  "status": 409,
  "title": "Conflict",
  "errors": [{ "name": "entryState", "reason": "3 entries are in 'Approved', which this edit removes or renames. Move them to another state first." }],
  "blockers": [{ "kind": "entryState", "state": "Approved", "transition": null, "name": null, "count": 3, "message": "..." }],
  "warnings": []
}
```

`kind` is one of `entryState`, `initialState`, `role`, `workflowTrigger`, `workflowAction`,
`workflowRun`, `rule`, `uniqueness`, `schedule` or `module`, and a warning has the kind `templateLink`.
These are all the kinds the route emits.
`state` or `transition` says what the finding is about, `name` says what blocks (a role or a
workflow, null for entries) and `count` is set where there is a count.

With `"dryRun": true` the same checks run and the answer is 200 with `dryRun: true`, `canApply`,
`lifecycle`, and every blocker and warning in the same shape, not the first. Nothing is stored: no
audit row, no cache invalidation, and the `Idempotency-Key` is released. A stored edit writes the
audit row `contenttype.lifecycle.changed` with the lifecycle before and after.

A config apply still refuses a changed lifecycle, and the refusal names this
route. The comparison is order sensitive, so a reorder in the git document reads as a change. A
type edited here exports a lifecycle that differs from an older git document, so that document is
refused until it matches what `GET /api/config/export` returns.

## Making a transition from code

A webhook, a job or a module moves an entry through `IContentTransitioner`
(`barakoCMS.Core.Interfaces`, in `BarakoCMS.Abstractions`), resolved from a scope for the entry's
tenant. It applies the rules this page walked through, appends the same events, writes the same
`content.transitioned` audit row and commits. `ContentTransitionerTests` is the proof.

```csharp
var result = await transitioner.TransitionAsync(
    entry,
    "MarkPaid",
    ContentTransitionActor.ForSystem("payments-webhook"),
    new ContentTransitionOptions { SkipPermissionChecks = true },
    ct);

if (!result.Succeeded)
    logger.LogWarning("Not moved ({Outcome}): {Errors}", result.Outcome, string.Join(" ", result.Errors));
```

The actor is stated, and it is one of two kinds:

- `ForUser(id)` is a stored user. Read on the type and the transition permission are checked
  through the permission resolver the endpoint uses, against the roles the user holds in the tenant
  of the scope. A value in `Data` for a field the user may not see is put back, so a required one
  counts as not sent. An id that is no user is refused.
- `ForSystem("name")` is code under a fixed name. It holds no permissions, so on its own it is
  refused. `SkipPermissionChecks = true` is the caller saying it authorised the move itself.

`SkipPermissionChecks` is off unless set, works for either kind of actor, and skips four things:
tenant membership (below), read on the type, the transition permission, and field sensitivity on
the values sent. It does not skip the lifecycle (a move from the wrong state is `Conflict`), the
required fields, validation, the before-save hooks, or the self transition rule for a user actor.
A system actor is not subject to the self transition rule, which is about the person who raised
the entry.

The result's `Outcome` is `Transitioned`, `Forbidden`, `Invalid` or `Conflict`, which the endpoint
answers as `200`, `403`, `400` and `409`. Check it for `Transitioned`, or read `Succeeded`: the
zero value, `Unknown`, is never returned and is not a success.

### What a module author has to know

**A user actor is not a request by that user.** A request carries a token, and a token is only
issued to a user who is not locked out and whose sessions have not been revoked. Neither is read
for a user actor named from code: naming the user is the calling code saying this user is acting,
and the code is trusted to have established that. One rule of the token issuer is applied. In a
registered tenant, the tenant has to be active and the user has to hold an active membership in
it, so a user's global roles alone do not let them act in a tenant they could hold no token for.
The default tenant and a slug nobody registered have no membership to check. Inside the user's own
request for the same tenant none of this is asked again, since the token already answered it.

**Sensitive and Hidden fields.** A transition returns no field values, so there is nothing for it
to mask: the result carries the outcome, the states and error text that names fields, never what
they hold. What it writes is decided the way an update is. For a user actor the sensitivity service
is given the user's id and looks up the roles the user holds in the tenant: a field that lists
roles in `visibleToRoles` is written only by a holder of one of them, a Sensitive field with no
list needs a role with `view_sensitive`, a Hidden one needs `view_hidden`, and the seeded
SuperAdmin role writes any. Nothing the calling code states about roles is read, inside a request
or outside one, and role names on a token decide nothing. A system actor is no user, so there is
nothing to look up for it: the only way it writes a field that is not Public is
`SkipPermissionChecks`, which writes the values as sent. That is the one place the skip lets a
caller store a value no stored role was asked about. It reaches only the fields the transition
declares, since `Data` may carry no others with or without the skip.

**The entry you pass may be stale.** The service reads the entry again before it writes. If its
lifecycle state is no longer the one your copy holds, the answer is `Conflict` and nothing is
written. The write is bound to the version that second read saw, so a write that lands after it
is a `Conflict` too. Load the entry again and decide again.

**History does not say the checks were skipped.** The events carry the user's id, or `Guid.Empty`
for a system actor, which is what scheduled publishing and collection syncs already record, and
nothing else. So `GET /api/contents/{id}/history` shows a move made with `SkipPermissionChecks` as
an ordinary move by that user, and shows every system actor as the same empty id with no name. The
`content.transitioned` audit row is the record of who or what made the move and on whose authority:
the user's id and username, or neither for a system actor with `"actor": "system:<name>"` in its
metadata, and `"permissionChecks": "skipped"` when the checks were skipped.

**A system name is not reserved.** Nothing stops two modules using the same name, and the audit row
cannot tell them apart if they do. Prefix it with the module's own name.

**The call commits.** It saves the scope's session, so anything staged in that session beforehand
commits with the move. After a `Conflict` that came from the commit, the session still holds what
was staged; do not reuse it.

## Placeholders

A `{{...}}` in a workflow action parameter holds one of the shapes below. Anything else between
the braces is sent as written. An email template stored as content resolves the same way
([email-templates.md](email-templates.md)).

| Written as | Gives |
| :--- | :--- |
| `{{createdAt}}`, `{{data.Field}}` | The value as stored |
| `{{createdAt \| date "MMM d, h:mm tt"}}` | A date in the site's time zone, in a .NET date format of at most 64 characters. With no format it is `yyyy-MM-dd HH:mm` |
| `{{createdAt \| date "h:mm tt" "Asia/Manila"}}` | The same in the zone named, whatever the site says |
| `{{data.Amount \| money}}` | Two decimals with thousands separators, after the site's currency code when it has one: `PHP 1,250.00` |
| `{{data.Amount \| money "USD"}}` | The same after the code named |
| `{{data.Name \| upper}}`, `{{data.Name \| lower}}` | The value in capitals or in small letters |
| `{{data.Lines \| json}}` | The value as compact JSON, for a parameter that takes JSON text such as the `Lines` of `Inventory.Receive`. A list or object is written as JSON, text is quoted, a number keeps its stored digits. Text that is already a JSON array or object is written as that array or object and not quoted again. An empty value gives nothing |
| `{{duration createdAt transition.at}}` | The time between two dates: `8 hours 30 minutes`. Seconds are dropped |
| `{{hours createdAt transition.at}}` | The same in hours to one decimal: `8.5` |
| `{{createdBy.name}}`, `{{createdBy.email}}` | The username and address of whoever created the entry |
| `{{transition.name}}`, `{{transition.at}}` | The transition that fired the workflow, and when |
| `{{transition.by.name}}`, `{{transition.by.email}}` | Whoever made that transition |
| `{{data.Supplier.Email}}` | The `Email` field of the entry the reference field `Supplier` points at |
| `{{#each data.Runners}}{{data.FirstName}} {{/each}}` | The text between the markers once for each entry the reference field `Runners` points at |
| `{{links.console}}`, `{{links.edit}}` | The entry in the console: `{App:ConsoleUrl}/content/{id}` |
| `{{links.transition "Approve"}}` | The same with the transition named: `{App:ConsoleUrl}/content/{id}?transition=Approve` |
| `{{links.entry}}` | The entry in this API: `{App:BaseUrl}/api/contents/{id}` |
| `{{links.site}}`, `{{links.site "/approvals/"}}` | The `Url` of the site settings, and a page on it |
| `{{links.public}}` | The entry on the public site, the same address the feed and the sitemap give it |

The time zone is the `TimeZone` field of the tenant's published `site` entry
([site-settings.md](site-settings.md)) and the currency is its `Currency`. With no `site` entry or
no `TimeZone`, dates are UTC. Month and day names, `AM` and `PM`, and the number separators are the
invariant (English) ones on any server.

A date is `createdAt`, `updatedAt`, `transition.at`, or a field holding an ISO 8601 date
(`2026-09-14`, `2026-09-14T08:30Z`, `2026-09-14T08:30:00+08:00`). A time with no zone on it is read
as UTC. An end before its start gives a duration with a minus sign in front.

The `transition.` placeholders are filled only when the trigger is a transition. Where no user is
behind a change (a scheduled publish, an import, an account since deleted), the name and the
address are empty. In a registered tenant they are also empty for a user who is not an active
member of it: a platform administrator working in the tenant, a member since removed or suspended,
the owner of an API key who has no membership there. The default tenant and a tenant nobody
registered have no memberships, and every user of the deployment is named there.

What the engine cannot fill is sent as written: an unknown name or format, a `date` on a value that
is not a date, a `money` on one that is not a number, a time zone the server does not know (the
site's included), a format .NET refuses. Saving a workflow lists what can be told from the template
alone in `warnings`, each with the parameter it is in, on the `POST /api/workflows` response and
on `POST /api/workflows/validate`. A warning never refuses the save. A `data.` field is not
checked, since whether an entry has it is only known when one arrives. A warning quotes the
placeholder it is about, except in a credential parameter (the ones the responses leave out), where
it gives a count. Other workflow responses (the list, switching one on or off) do not check and
carry no `warnings` field, so an empty array always means checked and clean.

An `UpdateField` or `CreateTask` parameter that names `{{createdBy.email}}` or
`{{transition.by.email}}` gets a warning of its own: those actions write into an entry, and a
public field of a deliverable type is served by delivery, address included. The save is not
refused, because the field and the entry such an action writes can themselves be placeholders.

### Conditions

The `Condition` of a `Conditional` keeps its old form: `{{data.Status}} == Approved`, one
placeholder, `==` or `!=`, then a plain value, compared without regard to case. Any other condition
is an [expression](expressions.md) with `data.Field`, `status`, `contentType`, `id`, `createdAt`,
`updatedAt` and the output of an earlier step as `actions.N.Name`:

```text
actions.1.count > 3 and data.Total >= 100
```

`==` and `=` both compare. `{{data.X}}` around a name is read as the name. A step output that is a
plain number is a number, and every other output is text, so an output holding a quote or `{{...}}`
is only a value to compare and never part of the formula. A right side that is unquoted and holds
`and`, `or`, `not` or any of `()<>=!` is read as an expression first. If that cannot be built, for
example `{{data.Stage}} == Not started`, the old compare is used. Quote the value to always get the
old compare.

A condition that cannot be read or has no value is false, and the action result and the log say why,
with no value in them. `today()` and `now()` read the site's time zone.

### References and loops

`{{data.Field.Other}}` follows `Field` when the entry's type declares it a `reference` field, and
reads `Other` from the entry it points at. A loop, `{{#each data.Field}}...{{/each}}`, renders the
text between its markers once for each entry the field points at, in the field's order. Inside it,
`{{data.X}}`, `{{id}}`, `{{status}}`, `{{createdAt}}` and the formats read that entry, and a link
names that entry. A loop works on a single reference too, as a list of one. A field that holds a
list is read only by a loop: `{{data.Runners.FirstName}}` on a list renders empty.

What renders is decided by the read permission of the user who fired the workflow: the creator for
`Created`, and the user on the event for anything else (for a transition, whoever made it). The
checks are the ones `GET /api/contents/{id}` makes. An entry that user may not read renders empty,
exactly as one that does not exist, and a loop leaves it out. A field of a readable entry renders
only when that user's read would show it unchanged, so a Sensitive or Hidden field they are not
allowed to see renders empty, and so does a field whose mask would show its last four characters
or that their Read rule's field list leaves out. On a referenced entry, a `data.` field it does not
hold renders empty too, never as written, since that is also what a withheld field looks like. A
document that user's read answers as hidden gives `HIDDEN` for `{{contentType}}` in a loop and
no data, as `GET /api/contents/{id}` does. A change with no user behind it (a scheduled publish, an import) reads no reference, and every one
renders empty.

References are followed one level deep. A loop item's own references are not followed, and a loop
inside a loop is sent as written. A field literally named with a dot, such as `Supplier.Email`, is
still read first, as it always was.

**A parameter past 262,144 characters is sent as written.** Its placeholders are not resolved, and
the run records it: the attempt's `error` on a succeeded attempt (or the action's `errorMessage` in
the execution log) gives its length and the cap. Saving such a workflow is not refused; the save
and `POST /api/workflows/validate` list a warning naming the parameter, such as
`actions[0].parameters.Body`. A Conditional's branch is one parameter, so its children count toward
it. Resolving a template is linear in its length: an opening `{{#each}}` is paired with the first
`{{/each}}` after it, and one with no closing marker is sent as written.

**A loop stops at 50 entries.** A many-valued reference holds at most 100 ids, and a loop renders
the entries among the first 50 and stops there. The run records it: the attempt's `error` (on a
succeeded attempt) says "The loop over data.Runners rendered from the first 50 of its 73 references
and stopped there." Nothing past the cap is dropped without that line.

The reads do not grow with the template. A prepare reads the entry's type, the user, and one query
for every id the named fields hold, then checks each entry with the cached permission and
sensitivity services.

`POST /api/workflows/dry-run` has no user to read as, so it does not follow references, and those
placeholders are shown as written.

### Links

Links are built from configured bases only, never from a request, and carry no token. The approver
signs in, and the transition's own permission and conditions decide whether it runs.

A workflow can wait for the person to use a `links.action` link: a `Wait` step with `Until` set to `ActionLink` and `Transition` set to the transition's name parks the run until the link is confirmed, and `OnTimeout` handles a link that never is. See [Waiting for a link](workflow-runs.md#waiting-for-a-link).

| Placeholder | Base |
| :--- | :--- |
| `links.console`, `links.edit`, `links.transition` | `App:ConsoleUrl`, the console's URL |
| `links.entry` | `App:BaseUrl`, this API's public URL |
| `links.site` | The `Url` field of the tenant's published `site` entry |
| `links.public` | That `Url`, else `Feeds:SiteUrl`, else `App:BaseUrl`, followed by the type's route template (or `Feeds:Paths:{type}`, or `/{type}/{slug}`) |

`links.public` is empty unless public delivery serves the entry at a slug: its type is publicly
deliverable with a Public slug field, and the entry is Published and Public. A draft, a Sensitive
entry and a type that is not delivered get no address, so a slug delivery does not serve never
reaches a message.

A `links.transition` or `links.action` that names a transition the content type does not declare is listed in the `warnings` of a workflow save and of an email template preview. The save is not refused. A `links.action` for it renders empty, and a `links.transition` leads the console to a move it cannot make. A rollback restores an entry's data and keeps the lifecycle state it is in, so editing a lifecycle cannot make a rollback put an entry into a state the type no longer declares.

A base that is not set, or is not an absolute http or https URL, makes its links render empty. The
path given to `links.site` starts with one `/` (two would name another host) and is at most 200
characters of a URL path, query and fragment. The transition name is escaped into the query. A
link to the entry for a `Deleted` trigger renders empty, since the entry is gone.

A formatted value, a name, an address, a link and a referenced entry's value are encoded like any
other value: HTML-encoded in an `Email` body, stripped of line breaks in its `Subject` and `To`.

`POST /api/workflows/dry-run` does not look a user up. It fills the author and the transition with
`sample.user` and `sample.user@example.com`, and takes the sample entry's `updatedAt` as the
transition time.

A request definition sent through a connector has its own placeholders
([connectors.md](connectors.md)) and does not read these formats. Neither does the condition of a
`Conditional`.

## What this page does not cover

`GET /api/contents/{id}` returns the lifecycle state as `lifecycleState`, the type's initial state
for an entry that has not moved; the status change response, the history and the workflow runs
show it too. `Submitted` and `Approved` do not change
`status`, so an approved invoice stays out of public delivery unless somebody also publishes it
and the type is opted in (`isPubliclyDeliverable`). Conditions on a transition permission (row
level rules, [access control](access-control.md) layer 2) apply to transitions the same way they
apply to update, and are not exercised here.
