# Tutorial: a teacher's time out becomes a journal entry and an email

This walks from `dotnet new barakocms-service` to a teacher's time out that produces a journal entry
and an email, with a service you own doing the arithmetic. Budget about ten minutes on a machine
that has Docker running and has pulled the images before. A cold machine takes longer.

This needs barakoCMS 6.0 or later. See "What you need" for how to run it before 6.0 is released.

Every command block marked `sh step` and every file block on this page is run, in order, by
`scripts/service-tutorial-check.sh` in CI, and CI fails when a step fails or the whole run takes more
than 15 minutes. The one difference is that CI installs the templates from a package built from the
same commit instead of nuget.org. If you copy the blocks in order into one bash session, you get what
CI gets.

Not sure a service is what you want? Read [service, workflow step or module](service-workflow-or-module.md)
first. The short version: a service fits when the client owns a calculation that changes often.
Night differential pay is that.

## What you build

A teacher records a time in, then a time out. When the time out is saved:

1. A `Publish` workflow step sends the times and the rate to your service, signed.
2. The service works out the pay: day hours follow the overtime rule, hours between 22:00 and 06:00
   pay a night differential. It writes a `journalEntry` entry back to barakoCMS.
3. A second workflow sees the new journal entry and emails it.

The journal entry here is an ordinary content type you create in this tutorial. Nothing else is
needed.

## What you need

- The .NET 10 SDK.
- Docker with Compose 2.24 or later, running.
- bash, `curl`, `jq` and `openssl`.
- barakoCMS 6.0 or later. The `barakocms-service` template and the `BarakoCMS.Service.Conformance`
  package its tests use are not in the packages released before 6.0.

Until 6.0 is released, pack both from a checkout of the barakoCMS repository and use that folder as a
package source. Then follow the steps as written, except that in step 1 you run the whole block below in
place of the line `dotnet new install BarakoCMS.Templates`:

```sh
dotnet pack BarakoCMS.Service.Conformance/BarakoCMS.Service.Conformance.csproj -c Release -o ~/barako-feed
dotnet pack BarakoCMS.Templates/BarakoCMS.Templates.csproj -c Release -o ~/barako-feed
dotnet nuget add source ~/barako-feed --name barako-feed
dotnet new install ~/barako-feed/BarakoCMS.Templates.*.nupkg
```

barakoCMS listens on `127.0.0.1:5005`, which the template's compose file fixes, so that port has to be
free. Mailpit's port is chosen by Docker. The commands ask Docker for both instead of assuming them.

## 1. Create the project

```sh step
dotnet new install BarakoCMS.Templates
dotnet new barakocms-service -n Acme.Payroll
cd Acme.Payroll
```

The last line of the output says `The template "barakoCMS service" was created successfully.` The
rest of the steps run inside `Acme.Payroll`.

## 2. Change the pay rule

The template pays the first eight hours at the rate and the rest at one and a half times it.
Replace `src/Acme.Payroll/PayComputeHandler.cs` with the rule below.

The rule, as the code reads it:

- The message carries `timeIn` and `timeOut` as times with an explicit offset, such as
  `2026-12-11T12:00:00+08:00`. The offset in `timeIn` says what the clock on the wall said, so night
  hours do not depend on the time zone of the machine the service runs on.
- Hours between 22:00 and 06:00 are night hours. They pay the rate times 1.25 and do not count
  toward the eight regular hours.
- The other hours follow the overtime rule: the first eight at the rate, the rest at 1.5 times it.
- A message with `hours` and no `timeIn` is paid as before, all of it as day hours, so the template's
  own tests still hold.
- The entry it writes has a description, a debit account, a credit account and `Gross`, the amount.
  `Gross` is the field the template already writes, so the template's tests keep passing.

```csharp file=src/Acme.Payroll/PayComputeHandler.cs
using System.Globalization;

namespace Acme.Payroll;

/// <summary>
/// The one handler: <c>pay.compute</c>. It reads <c>entryId</c>, <c>rate</c> and either
/// <c>timeIn</c> and <c>timeOut</c> or <c>hours</c>, works out the pay, and writes a journal entry.
/// Keep the write, which is what makes a repeat harmless.
/// </summary>
public sealed class PayComputeHandler(IResultWriter writer)
{
    public const string MessageType = "pay.compute";

    private const decimal RegularHours = 8m;
    private const decimal OvertimeFactor = 1.5m;
    private const decimal NightFactor = 1.25m;
    private const int NightStartHour = 22;
    private const int NightLengthHours = 8;
    private const decimal LongestShiftHours = 24m;

    private const string DebitAccount = "Payroll expense";
    private const string CreditAccount = "Wages payable";

    // Every format names its offset, or says Z. A time with neither matches none of them, so it is
    // refused instead of being read in the time zone of the machine.
    private static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    ];

    /// <summary>Throws <see cref="InvalidMessageException"/> for a payload that cannot be computed.</summary>
    public async Task HandleAsync(MessageEnvelope message, string resultContentType, CancellationToken ct)
    {
        var entryId = Text(message, "entryId");
        var rate = Number(message, "rate");

        var (dayHours, nightHours) = message.Payload.ContainsKey("timeIn")
            ? Shift(Text(message, "timeIn"), Text(message, "timeOut"))
            : (Number(message, "hours"), 0m);
        if (dayHours < 0 || rate < 0) throw new InvalidMessageException("hours and rate cannot be negative.");

        var regular = Math.Min(dayHours, RegularHours);
        var overtime = Math.Max(dayHours - RegularHours, 0m);

        decimal gross;
        try
        {
            gross = regular * rate + overtime * rate * OvertimeFactor + nightHours * rate * NightFactor;
        }
        catch (OverflowException)
        {
            // decimal arithmetic is always checked. A payload this large is wrong, not a fault to retry.
            throw new InvalidMessageException("hours and rate are too large to compute.");
        }

        // Deterministic: the same message gives the same body on every try, which an Idempotency-Key
        // needs (a different body under one key is refused with 422).
        var data = new Dictionary<string, object>
        {
            ["EntryId"] = entryId,
            ["Description"] = $"Pay for time entry {entryId}",
            ["DebitAccount"] = DebitAccount,
            ["CreditAccount"] = CreditAccount,
            ["Gross"] = gross.ToString("0.00", CultureInfo.InvariantCulture),
            ["OvertimeHours"] = overtime.ToString("0.##", CultureInfo.InvariantCulture),
            ["NightHours"] = nightHours.ToString("0.##", CultureInfo.InvariantCulture),
        };

        await writer.WriteAsync(resultContentType, data, message.MessageId, message.Tenant, ct);
    }

    /// <summary>The hours of a shift that are not night hours, and the hours that are.</summary>
    private static (decimal Day, decimal Night) Shift(string timeIn, string timeOut)
    {
        var start = Time(timeIn, "timeIn");
        var end = Time(timeOut, "timeOut");
        if (end <= start) throw new InvalidMessageException("timeOut is not after timeIn.");

        var total = Hours(end - start);
        if (total > LongestShiftHours) throw new InvalidMessageException("A shift is at most 24 hours.");

        var night = Hours(NightSpan(start, end));
        return (total - night, night);
    }

    /// <summary>
    /// How much of the shift falls between 22:00 and 06:00 on the clock of the offset the time in was
    /// written with. The offset comes from the message, never from the machine.
    /// </summary>
    private static TimeSpan NightSpan(DateTimeOffset start, DateTimeOffset end)
    {
        var offset = start.Offset;
        var night = TimeSpan.Zero;

        // A night begins on the date before the time in or on the date of it, and on any date after
        // that up to the date of the time out.
        for (var date = start.Date.AddDays(-1); date <= end.ToOffset(offset).Date; date = date.AddDays(1))
        {
            var from = new DateTimeOffset(date.AddHours(NightStartHour), offset);
            var to = from.AddHours(NightLengthHours);
            var overlap = (to < end ? to : end) - (from > start ? from : start);
            if (overlap > TimeSpan.Zero) night += overlap;
        }

        return night;
    }

    private static decimal Hours(TimeSpan span) => span.Ticks / (decimal)TimeSpan.TicksPerHour;

    private static DateTimeOffset Time(string text, string name) =>
        DateTimeOffset.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : throw new InvalidMessageException($"'{name}' is not a time with an offset, such as 2026-12-11T22:00:00+08:00.");

    private static string Text(MessageEnvelope message, string name) =>
        message.Payload.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidMessageException($"The payload has no '{name}'.");

    private static decimal Number(MessageEnvelope message, string name) =>
        decimal.TryParse(Text(message, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidMessageException($"'{name}' is not a number.");
}

/// <summary>The message is wrong in itself, so sending it again will not help.</summary>
public sealed class InvalidMessageException(string message) : Exception(message);
```

## 3. Test it, crossing midnight

These tests call the handler directly. The first is the case this tutorial ends on: a shift that
starts in the afternoon and finishes after midnight.

```csharp file=tests/Acme.Payroll.Tests/NightDifferentialTests.cs
using Xunit;

namespace Acme.Payroll.Tests;

public class NightDifferentialTests
{
    private static async Task<IReadOnlyDictionary<string, object>> Pay(string timeIn, string timeOut)
    {
        var message = new MessageEnvelope(
            Guid.NewGuid(), "pay", PayComputeHandler.MessageType, "default", DateTimeOffset.UnixEpoch,
            new Dictionary<string, string> { ["entryId"] = "e-1", ["timeIn"] = timeIn, ["timeOut"] = timeOut, ["rate"] = "100" });
        var writer = new RecordingWriter();

        await new PayComputeHandler(writer).HandleAsync(message, "journalEntry", CancellationToken.None);

        return Assert.Single(writer.Writes).Data;
    }

    [Fact]
    public async Task A_shift_that_crosses_midnight_pays_its_night_hours_at_the_differential()
    {
        // 12:00 to 02:00 is fourteen hours: ten by day (eight regular, two overtime) and four by night.
        var data = await Pay("2026-12-11T12:00:00+08:00", "2026-12-12T02:00:00+08:00");

        Assert.Equal("1600.00", data["Gross"]);
        Assert.Equal("2", data["OvertimeHours"]);
        Assert.Equal("4", data["NightHours"]);
    }

    [Fact]
    public async Task A_day_shift_pays_no_differential()
    {
        var data = await Pay("2026-12-11T08:00:00+08:00", "2026-12-11T18:00:00+08:00");

        Assert.Equal("1100.00", data["Gross"]);
        Assert.Equal("0", data["NightHours"]);
    }

    [Fact]
    public async Task A_shift_inside_the_night_pays_all_of_it_at_the_differential()
    {
        var data = await Pay("2026-12-11T22:00:00+08:00", "2026-12-12T06:00:00+08:00");

        Assert.Equal("1000.00", data["Gross"]);
        Assert.Equal("0", data["OvertimeHours"]);
        Assert.Equal("8", data["NightHours"]);
    }

    [Fact]
    public async Task The_offset_in_the_time_in_decides_which_hours_are_night()
    {
        // The same instants as the first test, written in UTC. On a UTC clock the shift is 04:00 to
        // 18:00, and only 04:00 to 06:00 is night.
        var data = await Pay("2026-12-11T04:00:00Z", "2026-12-11T18:00:00Z");

        Assert.Equal("1650.00", data["Gross"]);
        Assert.Equal("4", data["OvertimeHours"]);
        Assert.Equal("2", data["NightHours"]);
    }

    [Fact]
    public async Task A_time_out_before_the_time_in_is_refused()
    {
        await Assert.ThrowsAsync<InvalidMessageException>(
            () => Pay("2026-12-12T02:00:00+08:00", "2026-12-11T12:00:00+08:00"));
    }

    [Fact]
    public async Task A_time_with_no_offset_is_refused_rather_than_read_in_the_machines_time_zone()
    {
        await Assert.ThrowsAsync<InvalidMessageException>(
            () => Pay("2026-12-11T12:00:00", "2026-12-12T02:00:00"));
    }
}
```

Run the generated tests. They include the template's own, and `ConformanceTests`, which runs the
conformance pack against your service (see [service-conformance.md](service-conformance.md)).

```sh step
dotnet test --project tests/Acme.Payroll.Tests/Acme.Payroll.Tests.csproj
```

The output includes `Test run summary: Passed!`. If the night tests fail, the rule above is the
place to look. If a conformance test fails, its name says which rule the service broke.

## 4. Add a place for the mail to go

The service writes a journal entry, and a workflow emails it. Mailpit catches that mail so nothing
leaves your machine. The file below adds Mailpit, points barakoCMS's SMTP module at it, and tells the
service to write `journalEntry` instead of `payResult`. Compose reads `compose.override.yml` beside
`compose.yml` without being told.

`Security: None` is for a relay on your own machine. Unset, the SMTP module asks for STARTTLS and
refuses to send in plaintext, which is the right default everywhere else.

```yaml file=compose.override.yml
services:
  mail:
    image: axllent/mailpit:v1.35.0@sha256:e8e223dffcee725fc0e54371980e4c640a8994bcc38426a381f71988ef0749ec # axllent/mailpit:v1.35.0
    restart: unless-stopped
    ports:
      # This machine only, on a port Docker chooses. `docker compose port mail 8025` says which.
      - "127.0.0.1::8025"
    user: "1654:1654"
    read_only: true
    tmpfs:
      - /tmp:mode=1777,size=64m
    cap_drop: [ALL]
    security_opt:
      - no-new-privileges:true
    mem_limit: 256m
    pids_limit: 128
    healthcheck:
      test: ["CMD", "/mailpit", "readyz"]
      interval: 5s
      timeout: 3s
      retries: 12

  app:
    environment:
      - Modules__Email.Smtp__Host=mail
      - Modules__Email.Smtp__Port=1025
      - Modules__Email.Smtp__Security=None
      - Modules__Email.Smtp__From=Payroll <payroll@example.test>
    depends_on:
      mail:
        condition: service_healthy

  service:
    environment:
      - BarakoService__ResultContentType=journalEntry
```

## 5. Start the stack

The first command makes the secrets. They live in your shell and are never written to a file. Run it
in the same shell as the rest.

```sh step
export DB_PASSWORD=$(openssl rand -hex 24)
export JWT_SECRET=$(openssl rand -hex 32)
export ADMIN_PASSWORD=$(openssl rand -hex 16)
export BARAKO_SERVICE_SECRET=$(openssl rand -hex 32)
```

`BARAKO_SERVICE_SECRET` is the secret the `Publish` step signs with and the service checks. Bring up
Postgres, barakoCMS, Mailpit and the service. Compose builds the service image first, which is the
slow part of a cold start.

```sh step
docker compose up -d --build --wait --wait-timeout 300
```

Ask Docker where barakoCMS and Mailpit are listening, and sign in as the admin.

```sh step
BARAKO_URL=http://$(docker compose port app 8080)
MAIL_URL=http://$(docker compose port mail 8025)
echo "barakoCMS on $BARAKO_URL, Mailpit on $MAIL_URL"

TOKEN=$(jq -n '{username: "admin", password: env.ADMIN_PASSWORD}' \
  | curl -sS --fail-with-body -X POST "$BARAKO_URL/api/auth/login" -H 'Content-Type: application/json' -d @- \
  | jq -r .token)
```

The token lasts 15 minutes. If a later command answers 401, run the sign-in again.

## 6. Create the two content types

`timeEntry` is what the teacher records. Its fields are text so that the offset in the time stays
exactly as it was written. Fields are Public unless you say otherwise, and a `Publish` step sends only
Public fields.

```sh step
curl -sS --fail-with-body -X POST "$BARAKO_URL/api/content-types" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{
  "name": "timeEntry",
  "displayName": "Time entry",
  "fields": [
    { "name": "Teacher", "displayName": "Teacher", "type": "string", "isRequired": true },
    { "name": "TimeIn", "displayName": "Time in", "type": "string", "isRequired": true },
    { "name": "TimeOut", "displayName": "Time out", "type": "string" },
    { "name": "Rate", "displayName": "Hourly rate", "type": "string", "isRequired": true },
    { "name": "State", "displayName": "State", "type": "string", "isRequired": true }
  ]
}'
echo
```

`journalEntry` is what your service writes back. Its fields are the ones the handler sends.

```sh step
curl -sS --fail-with-body -X POST "$BARAKO_URL/api/content-types" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{
  "name": "journalEntry",
  "displayName": "Journal entry",
  "fields": [
    { "name": "EntryId", "displayName": "Time entry", "type": "string", "isRequired": true },
    { "name": "Description", "displayName": "Description", "type": "string", "isRequired": true },
    { "name": "DebitAccount", "displayName": "Debit account", "type": "string", "isRequired": true },
    { "name": "CreditAccount", "displayName": "Credit account", "type": "string", "isRequired": true },
    { "name": "Gross", "displayName": "Amount", "type": "string", "isRequired": true },
    { "name": "OvertimeHours", "displayName": "Overtime hours", "type": "string" },
    { "name": "NightHours", "displayName": "Night hours", "type": "string" }
  ]
}'
echo
```

Each answers 200 with the new type's id and name.

## 7. Give the service an API key

The service writes with an API key, not with the admin's login. The key has the `content:write`
scope and no other, so it can write entries and cannot change content types, workflows or users. It
can write entries of any content type. A key limited to named content types can only push to
`/api/collections/{type}/push`, and this service writes with `POST /api/contents`, so the limit is
not used here. The key is shown once, so the command keeps it in a variable and gives it to the
service by restarting it with the key in its environment.

```sh step
BARAKO_SERVICE_API_KEY=$(jq -n '{name: "payroll-service", scopes: ["content:write"]}' \
  | curl -sS --fail-with-body -X POST "$BARAKO_URL/api/api-keys" \
      -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d @- \
  | jq -r .key)
export BARAKO_SERVICE_API_KEY
docker compose up -d --wait service
```

The key starts `bcms_`. Do not print it or commit it.

## 8. Add the two workflows

The first fires when a time entry is updated to `State` `closed`, which is what the time out does. It
publishes the times and the rate to the service, signed with the secret. The payload names every
field it sends, and each is a Public field of `timeEntry`.

The service address is `service:8080`, a name on the compose network. The template's compose file
already lets barakoCMS send a signed message there over plain http. That is for a local stack. In
production the service sits behind https.

```sh step
jq -n '{
  name: "Time out: compute pay",
  triggerContentType: "timeEntry",
  triggerEvent: "Updated",
  conditions: { State: "closed" },
  actions: [{
    type: "Publish",
    parameters: {
      Url: "http://service:8080/messages",
      Topic: "pay",
      MessageType: "pay.compute",
      Payload: "{\"entryId\":\"{{id}}\",\"timeIn\":\"{{data.TimeIn}}\",\"timeOut\":\"{{data.TimeOut}}\",\"rate\":\"{{data.Rate}}\"}",
      Secret: env.BARAKO_SERVICE_SECRET
    }
  }]
}' | curl -sS --fail-with-body -X POST "$BARAKO_URL/api/workflows" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d @-
echo
```

The answer shows `secretSet` and not the secret. No read of a workflow returns it.

The second fires when the service creates a journal entry, and emails it to payroll.

```sh step
jq -n '{
  name: "Journal entry: email payroll",
  triggerContentType: "journalEntry",
  triggerEvent: "Created",
  actions: [{
    type: "Email",
    parameters: {
      To: "payroll@example.test",
      Subject: "Journal entry: {{data.Description}}",
      Body: "<p>Debit {{data.DebitAccount}}, credit {{data.CreditAccount}}, amount {{data.Gross}}.</p>"
    }
  }]
}' | curl -sS --fail-with-body -X POST "$BARAKO_URL/api/workflows" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d @-
echo
```

## 9. Record a time in and a time out

The teacher clocks in at noon. The time is written with its offset, `+08:00`. Nothing fires yet,
since no workflow listens for a new time entry.

```sh step
ENTRY_ID=$(jq -n '{
  contentType: "timeEntry",
  data: { Teacher: "Ms. Reyes", TimeIn: "2026-12-11T12:00:00+08:00", Rate: "100", State: "open" }
}' | curl -sS --fail-with-body -X POST "$BARAKO_URL/api/contents" \
    -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d @- \
  | jq -r .id)
echo "time entry $ENTRY_ID"
```

She clocks out at two in the morning. An update replaces the whole entry, so every field is sent
again. Setting `State` to `closed` is what the first workflow listens for.

```sh step
jq -n '{
  data: { Teacher: "Ms. Reyes", TimeIn: "2026-12-11T12:00:00+08:00", TimeOut: "2026-12-12T02:00:00+08:00", Rate: "100", State: "closed" }
}' | curl -sS --fail-with-body -X PUT "$BARAKO_URL/api/contents/$ENTRY_ID" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d @-
echo
```

## 10. See the journal entry and the mail

Workflows run in the background, and the message goes through an outbox, so give it a few seconds.
This waits up to three minutes for both.

```sh step
for _ in $(seq 1 60); do
  JOURNAL=$(curl -sS --fail-with-body "$BARAKO_URL/api/contents?contentType=journalEntry&pageSize=100" \
    -H "Authorization: Bearer $TOKEN" \
    | jq -c --arg id "$ENTRY_ID" '[.items[] | select(.data.EntryId == $id)]')
  MAILS=$(curl -sS --fail-with-body "$MAIL_URL/api/v1/messages" \
    | jq -c --arg id "$ENTRY_ID" '[.messages[] | select(.Subject | contains($id))]')
  if [ "$(jq length <<< "$JOURNAL")" -ge 1 ] && [ "$(jq length <<< "$MAILS")" -ge 1 ]; then break; fi
  sleep 3
done
jq '.[] | .data' <<< "$JOURNAL"
jq '.[] | {Subject, To: [.To[].Address]}' <<< "$MAILS"
echo "journal entries: $(jq length <<< "$JOURNAL"), mails: $(jq length <<< "$MAILS")"
```

You should see one journal entry:

```text
{
  "EntryId": "<the time entry id>",
  "Description": "Pay for time entry <the time entry id>",
  "DebitAccount": "Payroll expense",
  "CreditAccount": "Wages payable",
  "Gross": "1600.00",
  "OvertimeHours": "2",
  "NightHours": "4"
}
```

and one mail:

```text
{
  "Subject": "Journal entry: Pay for time entry <the time entry id>",
  "To": [
    "payroll@example.test"
  ]
}
```

Fourteen hours: ten by day, eight at 100 and two at 150, makes 1100. Four by night at 125 makes 500.
Together 1600.

Open `$MAIL_URL` in a browser to read the mail.

## Take it down

```sh step
docker compose down -v
```

## What the template does not do

- **It forgets message ids on a restart.** `SeenMessages` is in memory. barakoCMS's own
  `Idempotency-Key` window keeps the write harmless, but a handler that sends email or calls another
  API needs a durable store of ids. See "Before you run more than one copy" in the template's README.
- **It does not answer a waiting run.** A `Publish` step can wait for a reply through
  `{{callback.url}}`. This service does not send one. See [service-conformance.md](service-conformance.md).
- **The secret and the key are yours to keep.** Production wants them in your platform's secret store,
  and the service behind https. See [webhooks.md](webhooks.md) for the signature and
  [idempotency.md](idempotency.md) for the key.

## If a step does not finish

- `docker compose logs app service` shows what each side saw. A signed message the service refuses
  shows as a 401, 403 or 422 in the `service` log, and barakoCMS does not retry those.
- A time out that produces nothing: `GET $BARAKO_URL/api/workflow-runs` lists the runs and why one
  failed ([workflow-runs.md](workflow-runs.md)).
- A journal entry with no mail: the `app` log names the SMTP error. Check that
  `Modules__Email.Smtp__Security` is `None` for Mailpit.
- A slow first start is the image pulls and the service build. Run it again and it is faster.
