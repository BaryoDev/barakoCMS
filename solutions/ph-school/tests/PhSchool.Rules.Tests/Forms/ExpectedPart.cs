using System.Xml.Linq;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>What may differ in the parts of a filled copy that are not sheets, worked out without the code under test.</summary>
internal static class ExpectedPart
{
    private static readonly string[] SaysNothingOfAPerson =
        ["created", "modified", "lastPrinted", "revision", "Application", "AppVersion", "DocSecurity", "ScaleCrop", "LinksUpToDate", "SharedDoc", "HyperlinksChanged",
         "TotalTime", "Pages", "Words", "Characters", "Lines", "Paragraphs", "CharactersWithSpaces"];

    public static bool IsAsExpected(string part, byte[] before, byte[] after, bool clears) => part switch
    {
        "docProps/core.xml" or "docProps/app.xml" or "docProps/custom.xml" => Same(before, after, DropPersonal) && Load(after).Root!.Elements().All(element => SaysNothingOfAPerson.Contains(element.Name.LocalName)),
        "xl/workbook.xml" => Same(before, after, DropPathAndRecalculation) && !Any(after, element => element.Name.LocalName == "absPath"),
        "xl/sharedStrings.xml" => clears && OnlyEmptiesTexts(before, after),
        _ when part.StartsWith("xl/comments", StringComparison.Ordinal) => Same(before, after, DropAuthors),
        _ when part.StartsWith("xl/worksheets/_rels/", StringComparison.Ordinal) => clears && Same(before, after, DropLinksOut),
        _ when part.StartsWith("xl/externalLinks/_rels/", StringComparison.Ordinal) => Same(before, after, DropTargets),
        _ => false,
    };

    private static bool Same(byte[] before, byte[] after, Action<XDocument> even) => Even(before, even) == Even(after, even);

    private static string Even(byte[] part, Action<XDocument> even)
    {
        XDocument document = Load(part);
        even(document);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static void DropPersonal(XDocument document) =>
        document.Root!.Elements().Where(element => !SaysNothingOfAPerson.Contains(element.Name.LocalName)).Remove();

    private static void DropPathAndRecalculation(XDocument document)
    {
        document.Root!.Elements().Where(element => element.Descendants().Any(inner => inner.Name.LocalName == "absPath")).Remove();
        document.Descendants().Attributes("fullCalcOnLoad").Remove();
    }

    private static void DropAuthors(XDocument document)
    {
        XElement[] authors = [.. document.Descendants().Where(element => element.Name.LocalName == "author")];
        authors.Remove();
        document.Descendants().Where(element => element.Name.LocalName == "r" && element.Value.TrimEnd().EndsWith(':')).Remove();
    }

    private static void DropTargets(XDocument document) => document.Descendants().Attributes("Target").Remove();

    private static void DropLinksOut(XDocument document) =>
        document.Root!.Elements().Where(link => ((string?)link.Attribute("Type"))?.EndsWith("/hyperlink", StringComparison.Ordinal) == true).Remove();

    private static bool OnlyEmptiesTexts(byte[] before, byte[] after)
    {
        XElement[] old = [.. Load(before).Root!.Elements()];
        XElement[] now = [.. Load(after).Root!.Elements()];
        return old.Length == now.Length
            && old.Zip(now).All(pair => pair.Second.Value.Length == 0 || XNode.DeepEquals(pair.First, pair.Second))
            && old.Zip(now).Count(pair => !XNode.DeepEquals(pair.First, pair.Second)) is > 0 and < 10;
    }

    private static bool Any(byte[] part, Func<XElement, bool> found) => Load(part).Descendants().Any(found);

    private static XDocument Load(byte[] part) => XDocument.Load(new MemoryStream(part), LoadOptions.PreserveWhitespace);
}
