# BarakoCMS

Headless CMS for .NET 10. A core web application plus optional modules shipped as NuGet packages.
This repository is the API only, and Swagger is its own surface. The console (barakoBrew) and the
marketing site live in their own repositories.

Human-facing contribution rules live in `CONTRIBUTING.md`. This file is the coding standard, and it
is the working agreement for anyone (person or agent) changing code here. It is named for the tool
that reads it automatically; `CODING_STANDARDS.md` is the signpost that makes it findable by name.

---

## 1. Layout

```
barakoCMS/                      Core application: endpoints, auth, content, workflow
BarakoCMS.*/                    Optional modules, each its own NuGet package. Not modules:
BarakoCMS.Abstractions/         The contract a module compiles against; it references no core or module
BarakoCMS.Testing/              Test host for module authors, a package
BarakoCMS.Templates/            dotnet new templates, a package
BarakoCMS.Service.Conformance/  Checks for a service that receives Publish messages, a package
BarakoCMS.Suite/                App with every module except Kubernetes registered; not packaged
BarakoCMS.Tests/                All backend tests, unit and integration
docs/                           Feature documentation
k8s/                            Deployment
scripts/                        Checks, tooling and deployment scripts
```

Modules depend on the core, never the reverse. If a module needs something from the core, the core
exposes it; do not add a reference back from `barakoCMS/` to a module.
Enforced by `ArchitectureTests.The_core_references_no_module_assembly`.

## 1a. Architecture

**Vertical slices, not technical layers.** Code is organised by feature:
`Features/<FeatureName>/<Action>/`, for example `Features/Content/Create/`. A slice holds its own
`Endpoint.cs`, `Models.cs` (request and response records) and `Validator.cs`. Resist the urge to
add a shared `Services/` or `Handlers/` folder that every feature reaches into. Enforced by
`ArchitectureTests.No_feature_namespace_is_a_shared_Services_or_Handlers_folder` and
`Every_feature_endpoint_is_internal_and_lives_in_a_feature_and_action_namespace`; the features that
predate the layout are allowlisted there and the list only shrinks.

**REPR, not controllers.** Endpoints follow Request-Endpoint-Response via FastEndpoints. There are
no MVC controllers here. Enforced by `ArchitectureTests.No_type_is_an_MVC_controller`.

**No repository pattern.** Inject Marten's `IDocumentSession` directly in the endpoint. Introduce a
service only when logic is genuinely shared or complex enough to test on its own, not reflexively.
Enforced by `ArchitectureTests.No_type_is_named_Repository_outside_the_allowlist`.

```csharp
session.Store(entity);                    // save
session.Query<T>().Where(...);            // query
await session.SaveChangesAsync(ct);       // commit
```

**Validation** uses FluentValidation through the FastEndpoints `Validator<T>` base class, not
hand-rolled checks inside `HandleAsync`. Enforced by
`ArchitectureTests.Every_validator_is_a_FastEndpoints_Validator`.

**A list endpoint is bounded.** Take `PaginatedRequest` (or cap the result), always. An unbounded
query on an anonymous endpoint is an availability problem anyone can trigger. Enforced by
`ArchitectureTests.Every_list_endpoint_takes_a_PaginatedRequest_or_is_allowlisted_with_a_reason`.

The `ArchitectureTests` named above scan the core assembly (`barakoCMS`) only; module assemblies
are not scanned yet, and several module endpoints are public or sit outside `Features/`.
`ArchitectureTests.The_scan_finds_the_endpoints_validators_and_list_endpoints_Features_holds` fails
when a scan finds too little to mean anything, and
`ArchitectureTests.Every_allowlist_entry_names_a_type_that_still_needs_it` fails when an allowlist
entry no longer excuses anything.

**Prefer an existing pattern over a new one.** If a neighbouring endpoint solves the same problem,
match it or say in the pull request why not. Check the pattern first: a pattern being existing is
not evidence it is correct, and if it looks wrong, say so rather than spreading it.

### Adding an endpoint

1. Create `Features/<FeatureName>/<ActionName>/`.
2. Define `Request` and `Response` records.
3. Add an `Endpoint` class inheriting `Endpoint<Request, Response>`.
4. Implement `Configure()` for the route and permissions.
5. Implement `HandleAsync()` for the logic.
6. Add tests. Authorisation is part of the behaviour, so test it.

## 2. Stack

- **.NET 10**, one target framework for every project (set in `Directory.Build.props`)
- **FastEndpoints** for HTTP endpoints
- **Marten** over PostgreSQL for persistence and event sourcing
- **Serilog** for logging, **prometheus-net** for metrics
- **xUnit** with **Testcontainers** for integration tests

## 3. Build and dependency rules

**Shared MSBuild settings belong in `Directory.Build.props`.** `TargetFramework`, `Nullable`,
`ImplicitUsings`, licence and company metadata are set once. A `.csproj` keeps only what is
genuinely its own: `PackageId`, `Version`, `Description`, `RootNamespace`, project references.

**Package versions belong in `Directory.Packages.props`.** Reference packages without a version:

```xml
<PackageReference Include="Marten" />
```

Adding a new package means adding a `<PackageVersion>` entry there first. This is what stops two
modules resolving different versions of the same dependency. Then run `dotnet restore` and commit
the `packages.lock.json` changes: every restore in CI, the Dockerfiles and the scripts runs in
locked mode, and a lock file that does not match fails with NU1004 instead of being regenerated.

**No floating versions.** `3.7.*` makes two builds of the same commit non-reproducible. Pin it.

**Developer-machine files stay out of the repository.** `launchSettings.json` pins ports, a launch
URL and a browser on whoever committed it, and on a test project it does nothing at all.
`.gitignore` covers it; the core app's profile is the one deliberate exception, because it is how
`dotnet run` picks up the Development environment.

**A config default must preserve existing behaviour.** Adding a flag must not turn off something
that used to work. Default it to what happens today and let people opt in. A default that silently
removes a feature from every existing deployment is a breaking change with no signature change to
show for it.

**Formatting is `.editorconfig`'s job**, enforced at build time via `EnforceCodeStyleInBuild`. Do
not reformat code you are not otherwise changing; it buries the real diff.

## 4. Testing

```bash
dotnet test --project BarakoCMS.Tests/BarakoCMS.Tests.csproj
```

**Integration tests need Docker running.** Testcontainers starts PostgreSQL and SeaweedFS. Without
Docker the suite reports a large number of failures that are environmental, not regressions. Check
the error before assuming you broke something: `DockerUnavailableException` means start Docker.

### Tests for a bug fix must fail before the fix

Either write the failing test first, or revert the production change and confirm the test goes red
before re-applying it. A test that passes both ways proves nothing.

Beware coincidental passes. Default ordering, seed data, or an empty collection can make a broken
path produce the right answer for the input you happened to pick. Construct inputs where broken
and fixed behaviour differ visibly.

**An assertion over a collection must first assert the collection is not empty.**

```csharp
items.Should().OnlyHaveUniqueItems();   // passes on an empty list, proving nothing
```

```csharp
items.Should().HaveCount(3);           // now the uniqueness assertion has something to run on
items.Should().OnlyHaveUniqueItems();
```

This is the specific form of coincidental pass that keeps recurring, and it was got wrong here in a
test whose whole purpose was to catch a bug.

### Naming

Test classes are `{Subject}Tests`. Test methods read as sentences describing the behaviour:
`A_voided_entry_is_excluded_from_balances`. Keep that style; it makes a failure list readable.

## 5. Verification discipline

- **Rebuild before trusting a green run.** `--no-build` can pass against stale output. If you are
  reporting build or test state, build fresh first.
- **Read the exit code, not the last line.** Piping through `tail` or `grep` returns *that*
  command's exit code, so a failed build can look like it succeeded.
- **Confirm which branch you are on** before drawing a conclusion from a search.
- **`scripts/preflight.sh`** is the local gate to run before a pull request; CI runs more, such as
  the OpenAPI contract check. Run it as
  `bash scripts/preflight.sh -class <Namespace.ClassName> [-class ...]`, or with `--no-tests` when no
  class applies. Either way, add `--body <pr-body.md>`, a file outside the repository, when the diff
  touches production code (the holdout check reads it). Commit first: the dash, banned-word, workflow
  and top-level markdown scans read the working tree and untracked files, but other gates read only
  tracked files or commits. It restores in locked mode before any build (a build's own implicit restore rewrites
  `packages.lock.json` and would hide a stale one) and fails if a named class matches zero tests.
  Read the script for the full list of gates. One bears on how you write: a method over 70 lines may not appear or
  grow (`scripts/method-length-baseline.txt` holds today's, and its numbers only go down).
  **`scripts/sync-master.sh`**
  merges `origin/master`, regenerates lock files when a `.csproj` or `Directory.Packages.props`
  changed, and exits 1 naming either the conflicting files or a dirty working tree, whichever
  blocked the merge. **`scripts/needs-review.sh`** is advisory only, always exits 0, and prints one
  line per rule the diff against `origin/master` fires (auth/permission surface, dynamic SQL,
  secrets, background/concurrency primitives, destructive deletes, infra/supply-chain files, a
  weakened test assertion) so a reviewer knows what to look at closely.
- **A pull request that is red only because its base is old fixes itself.** When master moves,
  `.github/workflows/refresh-stale-prs.yml` updates the branch of every open pull request that is
  behind it *and* failing, then lets CI run again. It never merges and never retries a job: a retry
  hides a flake, where rebuilding on a newer base rules out one specific cause and leaves a real
  failure visible. Green-but-behind is left alone, since the merge queue builds against master
  anyway. Label a pull request `no-self-heal` to keep it on its current base.
- **A push to a branch with an open pull request runs CI once.** `ci.yml` runs on `pull_request`
  and `merge_group`. A branch push starts `.github/workflows/ci-branch.yml`, which calls `ci.yml`
  unless an open pull request into master sits at that commit and its `pull_request` run has
  started, and runs everything when it cannot tell. Its checks are named `Branch / <job name>`, which nothing
  requires, so a skipped or green push run says nothing about a pull request.

## 6. Public API stability

### What section 6 covers

The rule below applies to two surfaces, and each is a public contract for a different reason.

**The package surface** is the boundary rather than the accident of what happens to be marked
`public`. In scope:

- In `BarakoCMS.Abstractions/`, the assembly a module compiles against (D35 in `DECISIONS.md`):
  `Modules/*` and `Core/Interfaces/*` (the module contract), `Models/*` and `Events/*` (the
  documents and events a consumer stores and reads), and the workflow extension points in
  `Features/Workflows/`: `IWorkflowAction`, `WorkflowContext` and `WorkflowActionResult` for
  custom actions, and `IWorkflowWaitTrigger`, `WorkflowWaitTarget` and `WorkflowPollResult` for
  wait triggers
- `AddBarakoCMS` and `UseBarakoCMS` (`barakoCMS/Extensions/`), the entry points
- `DataSeeder` (`barakoCMS/Data/`), which a host assembling its own startup calls

If a type outside that list needs to be public, that is a deliberate addition to the package
contract. Say so in the pull request.

**The HTTP surface** is everything under `Features/*`: the routes, the JSON each endpoint accepts
and returns, and the status codes it answers with. It is a contract because barakoBrew lives in its
own repository on its own release cadence: it never compiles against these types, it reads the JSON
they produce, and a renamed field breaks it exactly as a changed signature would break a module.

So the `Endpoint`, `Request` and `Response` types under `Features/*` stay `internal`. Nothing outside
this repository builds against those classes, and FastEndpoints discovers `internal` endpoint classes
without help. `internal` says who may reference the class in C# and nothing about the wire shape.
`InternalsVisibleTo` covers the tests and the modules listed, with their reasons, in
`barakoCMS/barakoCMS.csproj`.

### What counts as a breaking change

**To the package surface:** removing or changing the signature of a public member.

**To the HTTP surface:** removing a response field, renaming one, changing a field's type, changing
a status code, or tightening request validation so a request the API used to accept is now
rejected. Adding an optional field, to a request or a response, is not breaking either surface.

### The rule

Within a major version, do not make a breaking change to the package surface. Instead:

- add a new overload, mark the old one `[Obsolete]`, and have the old one call the new one;
- add interface members with a default implementation so existing implementors still compile;
- give every `[Obsolete]` a removal version at least one full major away.

The HTTP surface has no `[Obsolete]` to reach for, and it does not share the package surface's
major-version boundary: the numbers in `barakoCMS.Features.Monitoring.Meta.ApiContract` track it
independently, the same way a module-contract change is independent of the CMS version. From 6.0 a
breaking HTTP change waits for a major, moves the number of the surface it breaks, and is called
out in the pull request.

There is one number per surface, and a change moves only the surface it touches:

- **Admin** (`ApiContract.Version`, header `X-Api-Contract-Version`, `apiContractVersion` in
  `/api/meta`): every core route that is not a delivery route. What a console drives.
- **Delivery** (`ApiContract.DeliveryVersion`, header `X-Delivery-Contract-Version`,
  `deliveryContractVersion`): the core routes under `/api/public/` and the anonymous tenant
  lookups. What a renderer reads.
- **A module** (`IBarakoModule.HttpContractVersion`, listed in the `modules` part of
  `/api/meta/describe`): every endpoint that module ships, including any it mounts under
  `/api/public/`. It never moves a core number. Deleting a module's whole project counts as
  moving its number: its routes leave with it, and it drops out of `/api/meta/describe`.

Something every core route shares, such as the error body, moves both core numbers. A consumer
checks only the surfaces it reads.

**The HTTP surface is diffed in CI.** `openapi/baseline.json` is the reviewed OpenAPI document the
Suite serves, and the `OpenAPI contract` job (`scripts/openapi-contract-check.sh`) fails when the
API breaks it, naming each removed or renamed path, response property or enum value. Additions
pass the contract gate, and the baseline is refreshed in the same PR: the job's next step fails
when the served document is not byte for byte the baseline, because a release makes the same
comparison. To accept a change, run `bash scripts/openapi-fetch.sh openapi/baseline.json` and commit the
diff; a baseline edit that is itself breaking fails unless an HTTP contract number goes up in the
same change (`ApiContract.Version`, `ApiContract.DeliveryVersion`, or a module's
`HttpContractVersion`, read by `scripts/contract-versions.py`), or unless `ApiContract.Version` or
`ApiContract.DeliveryVersion` is already above its value at the latest release tag. A release
moves a number once, so a later breaking edit in the same cycle rides on that move. The script
prints which case applied.

## 7. Comments

Default to no comment. Names and small methods carry the meaning. A comment earns its place when
it explains a non-obvious *why*, an invariant the types cannot express, or a deliberate edge case.

Linking a tracked issue to explain a surprising decision is welcome and stays useful after the
issue closes.

Do not leave provenance noise: no `// fix for X`, `// added for the Y flow`, `// see PR #123`.
That belongs in commit messages and rots in source.

## 8. Commits and pull requests

- Branch: `{type}/{issue}-{short-description}`, type one of
  `feature | bugfix | improvement | qa | chore`
- PR title: `Area: Description (closes #123)`
- PR body: `Fixes #123` on its own line, since GitHub only auto-closes from the body
- Commit messages: short and human. No AI attribution trailers, no `Co-Authored-By`.

## 9. Security

- Secrets never enter the repository. CI runs Gitleaks; treat a hit as a real incident, since
  rotating is the only fix once a secret is pushed.
- Parameterise every query. Marten handles this, but raw SQL must not be built by concatenation.
- Never log passwords, tokens, API keys or connection strings.
- Authorisation is checked server side on every endpoint. The admin UI hiding a control is not
  access control.

## 10. How work is done here

This repository follows the [lean agent](https://github.com/arnelirobles/lean-agent).

- Search open issues before filing. If one covers the area, add to its Covers list instead.
- One ticket is one agent pass, filed with the Agent-ready template: Goal, Where, Covers, Done
  when, Risks, Constraints, Out of scope.
- Scripts, not instructions: run all of `scripts/preflight.sh`, not the one gate you have in mind.
  Anything reasoned through twice becomes a script.
- A bug fix ships with a test that failed before the fix (section 4).
- Every change gets an adversarial review by a separate agent, and findings go back to the agent
  that wrote the change.
- After a batch merges, run the retro and propose method changes with evidence.
