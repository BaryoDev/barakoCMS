using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Infrastructure;

/// <summary>
/// Every host that builds a Serilog logger installs the request log mask on it. The published image runs the
/// Suite, not the core host, and a Suite is built by <c>Program.cs</c> top level code that a test cannot call,
/// so this reads the source of every host's <c>Program.cs</c>: each logger setup (the static logger and the
/// host's own) has to call <c>MaskRequestCredentials()</c> in its own statement. A new host with a logger is
/// found by the scan and fails here until it does the same.
/// </summary>
public class RequestLogMaskSourceTests
{
    private const string Call = "MaskRequestCredentials()";

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", "BarakoCMS.Tests"];

    private static IEnumerable<string> HostPrograms()
    {
        var pending = new Stack<string>([RepoPaths.Root]);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!SkippedFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                {
                    pending.Push(sub);
                }
            }

            var program = Path.Combine(dir, "Program.cs");
            if (File.Exists(program))
            {
                yield return program;
            }
        }
    }

    /// <summary>
    /// The source with its comments removed, so a call that is commented out is not found. String and character
    /// literals are skipped over, so a <c>//</c> inside a URL string does not start a comment.
    /// </summary>
    private static string WithoutComments(string source)
    {
        var text = new System.Text.StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                text.Append('\n');
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? source.Length : close + 1;
                text.Append(' ');
            }
            else if (c is '"' or '\'')
            {
                var verbatim = c == '"' && i > 0 && source[i - 1] == '@';
                text.Append(c);
                for (i++; i < source.Length && source[i] != c; i++)
                {
                    text.Append(source[i]);
                    if (source[i] == '\\' && !verbatim && i + 1 < source.Length)
                    {
                        text.Append(source[++i]);
                    }
                }

                if (i < source.Length)
                {
                    text.Append(c);
                }
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }

    /// <summary>Each logger setup in a source whose own statement does not call the mask.</summary>
    private static List<string> BareSetups(string source, out int found)
    {
        var bare = new List<string>();
        found = 0;
        foreach (var setup in Setups(WithoutComments(source)))
        {
            found++;
            if (!setup.Contains(Call, StringComparison.Ordinal))
            {
                bare.Add(setup.Split('\n')[0].Trim());
            }
        }

        return bare;
    }

    /// <summary>The text of each logger setup in a file: from the marker to the end of its statement.</summary>
    private static IEnumerable<string> Setups(string text)
    {
        foreach (var at in Positions(text, "new LoggerConfiguration()"))
        {
            yield return text[at..(text.IndexOf(';', at) + 1)];
        }

        foreach (var at in Positions(text, "UseSerilog("))
        {
            var depth = 0;
            var end = at + "UseSerilog".Length;
            do
            {
                depth += text[end] == '(' ? 1 : text[end] == ')' ? -1 : 0;
                end++;
            }
            while (depth > 0);

            yield return text[at..end];
        }
    }

    private static IEnumerable<int> Positions(string text, string marker)
    {
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + marker.Length, StringComparison.Ordinal))
        {
            yield return at;
        }
    }

    [Fact]
    public void Every_logger_setup_of_every_host_installs_the_request_log_mask()
    {
        var bare = new List<string>();
        var setups = new Dictionary<string, int>();

        foreach (var program in HostPrograms())
        {
            var relative = Path.GetRelativePath(RepoPaths.Root, program).Replace('\\', '/');
            bare.AddRange(BareSetups(File.ReadAllText(program), out var found).Select(first => relative + ": " + first));
            setups[relative] = setups.GetValueOrDefault(relative) + found;
        }

        bare.Should().BeEmpty("a logger setup without the mask writes a request line with its credentials");

        // Otherwise a scan that finds nothing passes, which is how this test would stop testing.
        setups.Should().ContainKey("barakoCMS/Program.cs").WhoseValue.Should().Be(2, "the core host has its static logger and its host logger");
        setups.Should().ContainKey("BarakoCMS.Suite/Program.cs").WhoseValue.Should().Be(2, "the image runs the Suite, which has both too");
    }

    [Theory]
    [InlineData("Log.Logger = new LoggerConfiguration().MaskRequestCredentials().CreateLogger();", 0)]
    [InlineData("Log.Logger = new LoggerConfiguration()\n    // .MaskRequestCredentials()\n    .CreateLogger();", 1)]
    [InlineData("Log.Logger = new LoggerConfiguration()\n    /* .MaskRequestCredentials() */\n    .CreateLogger();", 1)]
    [InlineData("builder.Host.UseSerilog((c, s, l) => { l /* .MaskRequestCredentials() */ .WriteTo.Console(); });", 1)]
    [InlineData("builder.Host.UseSerilog((c, s, l) => { l.MaskRequestCredentials().WriteTo.Console(); });", 0)]
    [InlineData("var url = \"http://x\"; Log.Logger = new LoggerConfiguration().MaskRequestCredentials().CreateLogger();", 0)]
    public void A_call_that_is_commented_out_does_not_count_as_installing_the_mask(string source, int bare)
    {
        BareSetups(source, out var found).Should().HaveCount(bare);
        found.Should().Be(1);
    }
}
