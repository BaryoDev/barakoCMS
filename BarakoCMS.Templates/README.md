<div align="center">
  <img src="https://raw.githubusercontent.com/BaryoDev/barakoCMS/master/BarakoCMS.Templates/assets/icon.png" width="96" height="96" alt="BarakoCMS.Templates logo" />
  <h1>BarakoCMS.Templates</h1>
  <p><em>dotnet new templates for barakoCMS.</em></p>
</div>

---

```sh
dotnet new install BarakoCMS.Templates
dotnet new barakocms-module -n Acme.Notes
cd Acme.Notes
dotnet test
```

## barakocms-module

A module that builds, registers, and passes its own tests, so you start by deleting rather than
assembling. `-n Acme.Notes` gives a module named `Notes` in the `Acme.Notes` package:

```
Acme.Notes/
  Acme.Notes.slnx
  global.json                    opts dotnet test into Microsoft.Testing.Platform, which xunit.v3 needs
  Directory.Build.props          shared packaging metadata: the barakocms-module tag, icon, README
  Directory.Packages.props       package versions, in one place
  src/Acme.Notes/
    NotesModule.cs               IBarakoModule: contract version, scoped configuration, seeder
    NotesCapabilities.cs         what the endpoints ask for, granted to Admin by the seeder
    NotesScreens.cs              the console screens: a list of notes and a form that creates one
    NotesOptions.cs              bound from Modules:Notes
    NotesContentTypes.cs         the note content type the seeder adds, read through IContentReader
    Features/Notes/List/         GET /api/notes/notes, gated on the capability, bounded, tenant scoped
    Features/Notes/Create/       POST /api/notes/notes, gated on its own capability
    README.md                    the package page
    assets/icon.png              a placeholder to replace
  tests/Acme.Notes.Tests/
    NotesModuleTests.cs          five tests on BarakoCMS.Testing, over a real PostgreSQL
```

Options:

| Option | Default | What it sets |
|---|---|---|
| `--BarakoCMSVersion` | the core this template shipped beside | the `BarakoCMS` package version |
| `--TestingVersion` | the harness it shipped beside | the `BarakoCMS.Testing` package version |
| `--Author` | `Module authors` | `<Authors>` in the shared props |
| `--License` | `MIT` | `<PackageLicenseExpression>` in the shared props |

The note content type is seeded on the default tenant only, like every module seed, so a tenant
that is not the default has no definition of it until one is added there.

The tests need Docker. [MODULES.md](https://github.com/BaryoDev/barakoCMS/blob/master/MODULES.md)
is the module contract and has the publishing conventions.

## barakocms-service

A small ASP.NET Core service that receives a signed message from a barakoCMS `Publish` step,
checks the signature and timestamp exactly as `docs/webhooks.md` specifies, drops a message id it
has handled already, and writes a result back to barakoCMS with the message id as the
`Idempotency-Key`. `dotnet new barakocms-service -n Acme.Payroll` gives:

```
Acme.Payroll/
  Acme.Payroll.slnx
  compose.yml                    barakoCMS, Postgres and the service, images pinned
  Dockerfile                     the service image
  README.md                      how to set the secret and the API key, and run the loop
  src/Acme.Payroll/
    DeliveryVerifier.cs          the signature and timestamp check, in your source, not a package
    MessageProcessor.cs          verify, drop a repeat, handle
    PayComputeHandler.cs         the one handler, for the example message type pay.compute
    BarakoResultWriter.cs        POST /api/contents with Idempotency-Key
  tests/Acme.Payroll.Tests/      plain xunit tests, no Docker needed, and the conformance pack run against the service
```

| Option | Default | What it sets |
|---|---|---|
| `--BarakoCMSVersion` | the core this template shipped beside | the barakoCMS release the generated `compose.yml` runs |
| `--ConformanceVersion` | the pack this template shipped beside | the `BarakoCMS.Service.Conformance` version the generated tests run |

The shared secret and the API key are read from the environment and have no default value. The
service does not start without the secret. The generated tests run
[`BarakoCMS.Service.Conformance`](https://github.com/BaryoDev/barakoCMS/blob/master/docs/service-conformance.md)
against the service, one test per check. See [when to use a service, a workflow step or a
module](https://github.com/BaryoDev/barakoCMS/blob/master/docs/service-workflow-or-module.md).

## Part of barakoCMS

This package belongs to [barakoCMS](https://github.com/BaryoDev/barakoCMS), an open-source headless
CMS for .NET 10.

Licensed under [MIT](LICENSE). What the template produces is yours, under whatever licence you pick.
