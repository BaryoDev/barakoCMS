using System.Globalization;
using System.Text;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Forms;

/// <summary>Turns the text, binding, template or total of a cell into its content.</summary>
internal sealed class CellEvaluator(
    SheetLayout sheet,
    FormData data,
    IReadOnlyDictionary<string, IReadOnlyList<FormData>> items,
    Action<DrawProblem> report)
{
    private const string EmptyGap = "________";

    private const string DefaultDateFormat = "yyyy-MM-dd";

    public IReadOnlyList<FormData> ListFor(BlockLayout block)
    {
        string at = $"block {block.Name}";
        switch (data.Find(block.List))
        {
            case FormList list:
                return list.Items;
            case FormBlank:
                return [];
            case null:
                report(new DrawProblem(DrawProblemKind.MissingPath, sheet.Name, at, block.List));
                return [];
            default:
                report(new DrawProblem(DrawProblemKind.WrongShape, sheet.Name, at, block.List));
                return [];
        }
    }

    public CellContent Evaluate(CellPlace place)
    {
        if (place.Scope is { Item: null } && place.Cell.Total is null)
        {
            return CellContent.Empty;
        }

        CellContent content = EvaluateContent(place);
        int length = content switch
        {
            TextContent text => text.Value.Length,
            NumberContent number => CellStyle.Plain.Format(number.Value).Length,
            _ => 0,
        };
        if (length > (place.Cell.Fits ?? int.MaxValue))
        {
            ReportHere(DrawProblemKind.DoesNotFit, place, PathOf(place.Cell));
        }

        return content;
    }

    private static string PathOf(CellLayout cell) => cell.Bind ?? cell.Template ?? "";

    /// <summary>For what is wrong with one value. A mistake in the layout is reported once, at the first item.</summary>
    private void ReportHere(DrawProblemKind kind, CellPlace place, string path) =>
        report(new DrawProblem(kind, sheet.Name, place.At.ToString(), path, place.Page.Pages > 1 ? place.Page.Page + 1 : null));

    private CellContent EvaluateContent(CellPlace place)
    {
        CellLayout cell = place.Cell;
        if (cell.Bind is string path)
        {
            FormData value = Resolve(place, path);
            return value is FormNumber number ? CellContent.Number(number.Value) : Fit(place, ToText(cell, value));
        }

        if (cell.Template is string template)
        {
            StringBuilder text = new();
            bool anyValue = false;
            foreach (TemplateText.Part part in TemplateText.Split(template)!)
            {
                string value = part.IsPath ? ToText(cell, Resolve(place, part.Value)) : part.Value;
                anyValue |= part.IsPath && value.Length > 0;
                text.Append(cell.Printed is not null && value.Length == 0 ? EmptyGap : value);
            }

            return cell.Printed is not null && !anyValue ? CellContent.Empty : Fit(place, text.ToString());
        }

        return cell.Total is TotalLayout total ? Total(place, total) : CellContent.Text(cell.Text ?? "");
    }

    private FormData Resolve(CellPlace place, string path)
    {
        ItemScope? scope = place.Scope;
        switch (path)
        {
            case "#page":
                return FormData.Number(place.Page.Page + 1);
            case "#pages":
                return FormData.Number(place.Page.Pages);
            case "#index" when scope is not null:
                return FormData.Number(scope.Index + 1);
        }

        bool fromRoot = scope is null || path.StartsWith('/');
        FormData start = fromRoot ? data : scope!.Item!;
        return Find(place, start, path.TrimStart('/'));
    }

    /// <summary>Finds a path, with <c>*</c> standing for the column of a cell that is repeated across.</summary>
    private FormData Find(CellPlace place, FormData start, string path)
    {
        string[] steps = path.Split('.');
        int star = Array.IndexOf(steps, "*");
        if (star > 0 && start.Find(string.Join('.', steps[..star])) is FormList list)
        {
            if (list.Items.Count > place.Cell.Across)
            {
                ReportHere(DrawProblemKind.TooManyItems, place with { At = place.At.Offset(-place.Across, 0) }, path);
            }

            if (place.Across >= list.Items.Count)
            {
                return FormData.Blank;
            }

            steps[star] = place.Across.ToString(CultureInfo.InvariantCulture);
        }

        if (start.Find(string.Join('.', steps)) is FormData found)
        {
            return found;
        }

        report(new DrawProblem(DrawProblemKind.MissingPath, sheet.Name, place.Cell.At, path));
        return FormData.Blank;
    }

    private CellContent Fit(CellPlace place, string text)
    {
        string cut = SpreadsheetText.Cut(text);
        if (cut.Length < text.Length)
        {
            ReportHere(DrawProblemKind.TooLong, place, PathOf(place.Cell));
        }

        return CellContent.Text(cut);
    }

    private string ToText(CellLayout cell, FormData value)
    {
        switch (value)
        {
            case FormText text:
                return text.Value;
            case FormNumber number:
                return CellStyle.Plain.Format(number.Value);
            case FormDate date:
                return date.Value.ToString(cell.DateFormat ?? DefaultDateFormat, CultureInfo.InvariantCulture);
            case FormBlank:
                return "";
            default:
                report(new DrawProblem(DrawProblemKind.WrongShape, sheet.Name, cell.At, PathOf(cell)));
                return "";
        }
    }

    /// <summary>
    /// A total of values that are all blank is blank, because nothing was recorded. A total of no items is 0.
    /// </summary>
    private CellContent Total(CellPlace place, TotalLayout total)
    {
        int page = place.Page.Page;
        int count = 0;
        int numbers = 0;
        decimal sum = 0;
        foreach (string name in total.Blocks)
        {
            int perPage = sheet.Blocks.First(block => block.Name == name).ItemsPerPage;
            int from = total.Scope == TotalScope.Page ? page * perPage : 0;
            int to = total.Scope == TotalScope.All ? int.MaxValue : (page + 1) * perPage;
            IReadOnlyList<FormData> all = items[name];
            for (int i = from; i < Math.Min(to, all.Count); i++)
            {
                count++;
                FormData value = total.Field is null ? FormData.Blank : Find(place, all[i], total.Field);
                if (value is FormNumber number)
                {
                    numbers++;
                    sum += number.Value;
                }
                else if (value is not FormBlank)
                {
                    report(new DrawProblem(DrawProblemKind.NotANumber, sheet.Name, place.Cell.At, total.Field!));
                }
            }
        }

        if (total.Field is null)
        {
            return CellContent.Number(count);
        }

        return numbers == 0 && count > 0 ? CellContent.Empty : CellContent.Number(sum);
    }
}
