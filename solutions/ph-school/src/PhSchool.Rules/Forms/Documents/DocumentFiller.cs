#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms.Documents;

/// <param name="Problems">What was missing or does not fit. It names places and paths, never a value.</param>
/// <param name="PrintNote">What the person who prints it has to know, in words for that person.</param>
public sealed record FilledDocument(byte[] File, IReadOnlyList<DrawProblem> Problems, bool IsTheMappedBlank, string? PrintNote = null);

/// <summary>Writes values on a copy of an official blank that is a Word file, and changes nothing else in it.</summary>
public static class DocumentFiller
{
    // A box with a tick in it is drawn as a coloured picture by some programs. This one comes with the empty box in every font.
    private const string Ticked = "\u25A0";

    // In half points. The labels of the form are 13.
    private const int ValueSize = 18;

    // A letter wider than its box is not drawn at all. In this font and size even a W is within the 10.3 points of a
    // box, on a computer without the font of the form too: every system has Arial or one of the same widths.
    private const string BoxFont = "Arial";
    private const int BoxSize = 16;

    private static readonly string[] PartsOfPeople = ["comments", "footnotes", "endnotes", "customXml", "people", "glossary"];

    /// <exception cref="WorkbookException">The file is not the blank the map was made for, or it is not blank.</exception>
    public static FilledDocument Fill(DocumentMap map, byte[] blank, FormData data)
    {
        WorkbookPackage package = WorkbookPackage.Open(blank, WorkbookLimits.Default);
        XDocument document = package.ReadXml(DocumentText.Part);
        DocumentText text = new(document);
        bool known = string.Equals(Convert.ToHexString(SHA256.HashData(blank)), map.Blank.Sha256, StringComparison.OrdinalIgnoreCase);
        CheckLabels(map, text);
        if (!known)
        {
            CheckPrintsTheSame(map, package, text);
            ForeignParts.Refuse(package, ForeignParts.OfDocuments, []);
        }

        List<DrawProblem> problems = [];
        foreach (DocumentField field in map.Fields.Where(field => field.Kind != DocumentFieldKind.Tick))
        {
            string value = Value(map, field, data, problems);
            if (value.Length > 0)
            {
                Write(map, field, text, value, problems);
            }
        }

        foreach (IGrouping<string, DocumentField> boxes in map.Fields.Where(field => field.Kind == DocumentFieldKind.Tick).GroupBy(field => field.Bind))
        {
            Tick(map, [.. boxes], text, data, problems);
        }

        problems.AddRange(ValuesWithoutABox.Find(map.Fields.SelectMany(field => new[] { field.Bind, field.Bind + ".*" }), data));
        package.ReplaceXml(DocumentText.Part, document);
        TemplateCleaner.EmptyProperties(package);
        return new FilledDocument(package.ToBytes(), problems, known, map.PrintNote);
    }

    private static void CheckLabels(DocumentMap map, DocumentText text)
    {
        string[] missing = [.. map.Fields
            .Where(field => field.Paragraphs.Any(at => at < 0 || at >= text.Paragraphs.Count)
                || (field.Kind != DocumentFieldKind.Boxes && DocumentText.Printed(text.Paragraphs[field.At]) != field.Label))
            .Select(field => field.ToString())
            .Distinct()];
        if (missing.Length > 0)
        {
            throw new WorkbookException($"This is not the {map.Form} blank the map was made for, and its printed text differs at {string.Join(", ", missing.Take(10))}.");
        }

        // A box may print a stroke of a date.
        string[] taken = [.. map.Fields
            .Where(field => field.Kind == DocumentFieldKind.Boxes && field.Paragraphs.Any(at => DocumentText.Printed(text.Paragraphs[at]) is not ("" or "/")))
            .Select(field => field.ToString())];
        if (taken.Length > 0)
        {
            throw new WorkbookException($"The blank is not blank. It already has something at {string.Join(", ", taken.Take(10))}.");
        }
    }

    private static void CheckPrintsTheSame(DocumentMap map, WorkbookPackage package, DocumentText text)
    {
        if (!string.Equals(text.PrintedSha256(), map.PrintedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkbookException($"This is not the {map.Form} blank the map was made for. It prints something else, or it is not blank.");
        }

        if (text.HoldsMoreThanItPrints() || package.Names.Any(name => PartsOfPeople.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase))))
        {
            throw new WorkbookException($"This version of the {map.Form} blank holds changes, comments or hidden text nobody has looked at yet.");
        }
    }

    private static string Value(DocumentMap map, DocumentField field, FormData data, List<DrawProblem> problems)
    {
        FormData? found = data.Find(field.Bind);
        string value = found switch
        {
            FormText text => text.Value,
            FormNumber number => number.Value.ToString(CultureInfo.InvariantCulture),
            FormDate date => date.Value.ToString(field.DateFormat ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => "",
        };
        if (found is null or FormList or FormObject)
        {
            problems.Add(Problem(map, field, found is null ? DrawProblemKind.MissingPath : DrawProblemKind.WrongShape));
        }

        value = string.Concat(value.Normalize().Where(XmlConvert.IsXmlChar)).Trim();
        return map.Capitals ? value.ToUpperInvariant() : value;
    }

    private static void Write(DocumentMap map, DocumentField field, DocumentText text, string value, List<DrawProblem> problems)
    {
        XElement paragraph = text.Paragraphs[field.At];
        XNamespace word = paragraph.Name.Namespace;
        if (field.Kind == DocumentFieldKind.Boxes)
        {
            if (!WriteInBoxes([.. field.Paragraphs.Select(at => text.Paragraphs[at])], value))
            {
                problems.Add(Problem(map, field, DrawProblemKind.NoPlace));
            }

            return;
        }

        if (value.Length > (field.Fits ?? int.MaxValue))
        {
            problems.Add(Problem(map, field, DrawProblemKind.DoesNotFit));
        }

        if (field.Kind == DocumentFieldKind.Under)
        {
            paragraph.Add(Run(word, ValueSize, new XElement(word + "br"), Text(word, value)));
            return;
        }

        LabelEnd(map, field, paragraph).AddAfterSelf(Text(word, " " + value));
    }

    /// <summary>The last piece of the words the value follows. Word may split them over several.</summary>
    private static XElement LabelEnd(DocumentMap map, DocumentField field, XElement paragraph)
    {
        XElement[] pieces = [.. DocumentText.TextsOf(paragraph)];
        if (field.After is null)
        {
            return pieces[^1];
        }

        string soFar = "";
        foreach (XElement piece in pieces)
        {
            soFar += piece.Value;
            if (soFar.EndsWith(field.After, StringComparison.Ordinal))
            {
                return piece;
            }

            soFar = soFar.Length > field.After.Length ? soFar[^field.After.Length..] : soFar;
        }

        throw new WorkbookException($"The {map.Form} blank does not have the words the value at {field} follows.");
    }

    private static bool WriteInBoxes(XElement[] boxes, string value)
    {
        // A cut name is a wrong name, so it is all or nothing. A printed stroke has to be where the value has one.
        if (value.Length > boxes.Length || boxes.Index().Any(box => DocumentText.Printed(box.Item) is { Length: > 0 } stroke && (box.Index >= value.Length || stroke != value[box.Index].ToString())))
        {
            return false;
        }

        foreach ((int index, XElement box) in boxes.Index().Where(box => box.Index < value.Length && DocumentText.Printed(box.Item).Length == 0))
        {
            // The boxes have no margin, so the space keeps the letter off the line. The widest two have no room for it.
            XNamespace word = box.Name.Namespace;
            XElement letter = Run(word, BoxSize, Text(word, (value[index] is 'M' or 'W' ? "" : "\u00A0") + value[index]));
            letter.Element(word + "rPr")!.AddFirst(new XElement(word + "rFonts", new[] { "ascii", "hAnsi", "cs" }.Select(kind => new XAttribute(word + kind, BoxFont))));
            box.Add(letter);
        }

        return true;
    }

    private static void Tick(DocumentMap map, DocumentField[] boxes, DocumentText text, FormData data, List<DrawProblem> problems)
    {
        FormData? found = data.Find(boxes[0].Bind);
        if (found is null or FormObject)
        {
            problems.Add(Problem(map, boxes[0], found is null ? DrawProblemKind.MissingPath : DrawProblemKind.WrongShape));
            return;
        }

        FormData[] values = found is FormList list ? [.. list.Items] : [found];
        foreach (FormData value in values.Where(value => value is not FormBlank))
        {
            DocumentField[] hits = [.. boxes.Where(box => value is FormText said && said.Value == box.Is)];
            if (hits.Length != 1)
            {
                problems.Add(Problem(map, boxes[0], DrawProblemKind.NoPlace));
                continue;
            }

            TickBox(map, hits[0], text.Paragraphs[hits[0].At]);
        }
    }

    private static void TickBox(DocumentMap map, DocumentField field, XElement paragraph)
    {
        // A box ticked before counts too, so the place of the next one does not move.
        int seen = 0;
        foreach (XElement piece in DocumentText.TextsOf(paragraph))
        {
            for (int i = 0; i < piece.Value.Length; i++)
            {
                if ((piece.Value[i] == DocumentText.EmptyBox || piece.Value[i] == Ticked[0]) && ++seen == field.Nth)
                {
                    piece.Value = piece.Value[..i] + Ticked + piece.Value[(i + 1)..];
                    return;
                }
            }
        }

        throw new WorkbookException($"The {map.Form} blank has no box to tick at {field}.");
    }

    private static XElement Run(XNamespace word, int size, params XElement[] content) => new(
        word + "r",
        new XElement(word + "rPr", new XElement(word + "b", new XAttribute(word + "val", "0")), new XElement(word + "sz", new XAttribute(word + "val", size))),
        content);

    private static XElement Text(XNamespace word, string value) =>
        new(word + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value);

    private static DrawProblem Problem(DocumentMap map, DocumentField field, DrawProblemKind kind) => new(kind, map.Form, field.ToString(), field.Bind);
}
