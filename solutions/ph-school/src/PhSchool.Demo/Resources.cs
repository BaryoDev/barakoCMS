namespace PhSchool.Demo;

internal static class Resources
{
    public static string Text(string name)
    {
        using Stream file = typeof(Resources).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not in the build.");
        using StreamReader reader = new(file);
        return reader.ReadToEnd();
    }
}
