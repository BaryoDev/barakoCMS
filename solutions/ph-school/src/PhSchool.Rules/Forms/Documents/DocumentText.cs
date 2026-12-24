using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Documents;

/// <summary>The paragraphs of a Word file, in the order of the file.</summary>
internal sealed class DocumentText
{
    public const string Part = "word/document.xml";

    /// <summary>The empty box the forms print to tick.</summary>
    public const char EmptyBox = '\u25A1';

    public DocumentText(XDocument document) =>
        Paragraphs = [.. document.Descendants().Where(element => element.Name.LocalName == "p" && element.Name.NamespaceName.Contains("wordprocessingml", StringComparison.Ordinal))];

    public IReadOnlyList<XElement> Paragraphs { get; }

    /// <summary>Without the text boxes that hang on the paragraph, which have paragraphs of their own.</summary>
    public static IEnumerable<XElement> TextsOf(XElement paragraph) => paragraph.Descendants(paragraph.Name.Namespace + "t")
        .Where(text => text.Ancestors(paragraph.Name).First() == paragraph);

    public static string Printed(XElement paragraph)
    {
        XNamespace word = paragraph.Name.Namespace;
        IEnumerable<string> parts = paragraph.Descendants()
            .Where(element => (element.Name == word + "t" || element.Name == word + "tab" || element.Name == word + "br")
                && element.Parent!.Name == word + "r"
                && element.Ancestors(paragraph.Name).First() == paragraph)
            .Select(element => element.Name == word + "t" ? element.Value : " ");
        return string.Join(' ', string.Concat(parts).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
