using System.Text.Json;
using PhSchool.GradeRunner;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Use: PhSchool.GradeRunner cases.json [results.json]");
    return 2;
}

try
{
    string results = GradeCases.Run(await File.ReadAllTextAsync(args[0]));
    if (args.Length == 2)
    {
        await File.WriteAllTextAsync(args[1], results);
    }
    else
    {
        Console.WriteLine(results);
    }

    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InputException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
