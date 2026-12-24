using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace PhSchool.Run;

/// <summary>
/// Fills two made-up schools once the host answers, through its own HTTP API, so what is there went
/// through the same checks a person's entry does. Runs again on every start and adds only what is missing.
/// </summary>
internal sealed class SampleSchools(
    IHostApplicationLifetime lifetime, IServer server, IConfiguration configuration, ILogger<SampleSchools> logger) : BackgroundService
{
    private static readonly SampleSchool[] Schools =
    [
        new("sample-one", "Sample School One (made up)", "Una", Learners: 8, Holders: 3, BillsSomeoneNotEnrolled: false),
        new("sample-two", "Sample School Two (made up)", "Dalawa", Learners: 5, Holders: 2, BillsSomeoneNotEnrolled: true),
    ];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var password = configuration["Sample:Password"];
        if (!configuration.GetValue("Sample:Schools", false) || string.IsNullOrEmpty(password))
        {
            return;
        }

        try
        {
            await StartedAsync(ct);
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
            using var http = new HttpClient(handler) { BaseAddress = OwnAddress() };
            foreach (var school in Schools)
            {
                logger.LogInformation("{Outcome}", await FillAsync(http, school, password, ct));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError("The sample schools are not complete, and the next start will go on from there. {Reason}", e.Message);
        }
    }

    private async Task<string> FillAsync(HttpClient http, SampleSchool school, string password, CancellationToken ct)
    {
        var (admin, adminPassword) = (configuration["InitialAdmin:Username"]!, configuration["InitialAdmin:Password"]!);
        if (await SchoolCaller.SignInAsync(http, null, admin, adminPassword, ct) is not { } platform)
        {
            return $"{school.Name} was left as it is, because the first administrator's password has been changed.";
        }

        if (!await ExistsAsync(platform, school.Slug, ct))
        {
            await platform.PostAsync("/api/tenants", new { handle = school.Slug, name = school.Name }, ct);
        }

        var principal = await SchoolCaller.SignInAsync(http, school.Slug, admin, adminPassword, ct)
            ?? throw new InvalidOperationException($"The administrator cannot sign in to {school.Slug}.");
        var data = new SampleSchoolData(school, principal, http, password);
        if (await data.IsCompleteAsync(ct))
        {
            return $"{school.Name} is ready. Its school name to sign in with is {school.Slug}.";
        }

        await data.FillAsync(ct);
        return $"{school.Name} has been filled and is ready. Its school name to sign in with is {school.Slug}.";
    }

    private static async Task<bool> ExistsAsync(SchoolCaller platform, string slug, CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var answer = await platform.GetAsync($"/api/tenants?page={page}&pageSize=100", ct);
            var items = answer.GetProperty("items");
            if (items.EnumerateArray().Any(t => t.GetProperty("slug").GetString() == slug))
            {
                return true;
            }

            if (items.GetArrayLength() < 100)
            {
                return false;
            }
        }
    }

    private async Task StartedAsync(CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStart = lifetime.ApplicationStarted.Register(started.SetResult);
        await started.Task.WaitAsync(ct);
    }

    private Uri OwnAddress()
    {
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First(a => a.StartsWith("http://", StringComparison.Ordinal));
        return new Uri($"http://127.0.0.1:{new Uri(address.Replace("+", "127.0.0.1").Replace("*", "127.0.0.1")).Port}");
    }
}

internal sealed record SampleSchool(string Slug, string Name, string FirstName, int Learners, int Holders, bool BillsSomeoneNotEnrolled);
