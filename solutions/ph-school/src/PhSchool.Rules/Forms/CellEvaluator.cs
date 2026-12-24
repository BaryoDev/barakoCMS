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

    public CellContent Evaluate(CellLayout cell, int across, ItemScope? scope, PageContext page)
    {
        if (scope is { Item: null } && cell.Total is null)
        {
            return CellContent.Empty;
        }

        CellContent content = EvaluateContent(cell, across, scope, page);
        int length = content switch
        {
            TextContent text => text.Value.Length,
            NumberContent number => CellStyle.Plain.Format(number.Value).Length,
            _ => 0,
        };
        if (length > (cell.Fits ?? int.MaxValue))
        {
            report(new DrawProblem(DrawProblemKind.DoesNotFit, sheet.Name, cell.At, cell.Bind ?? cell.Template ?? ""));
        }

        return content;
    }

    private CellContent EvaluateContent(CellLayout cell, int across, ItemScope? scope, PageContext page)
    {
        if (cell.Bind is string path)
        {
            return ToContent(cell, Resolve(cell, path, across, scope, page));
        }

        if (cell.Template is string template)
        {
            StringBuilder text = new();
            bool anyValue = false;
            foreach (TemplateText.Part part in TemplateText.Split(template)!)
            {
                string value = part.IsPath ? ToText(cell, Resolve(cell, part.Value, across, scope, page)) : part.Value;
                anyValue |= part.IsPath && value.Length > 0;
                text.Append(cell.Printed is not null && value.Length == 0 ? EmptyGap : value);
            }

            return cell.Printed is not null && !anyValue ? CellContent.Empty : Fit(cell, text.ToString());
        }

        return cell.Total is TotalLayout total ? Total(cell, total, across, page) : CellContent.Text(cell.Text ?? "");
    }

    private FormData Resolve(CellLayout cell, string path, int across, ItemScope? scope, PageContext page)
    {
        switch (path)
        {
            case "#page":
                return FormData.Number(page.Page + 1);
            case "#pages":
                return FormData.Number(page.Pages);
            case "#index" when scope is not null:
                return FormData.Number(scope.Index + 1);
        }

        bool fromRoot = scope is null || path.StartsWith('/');
        FormData start = fromRoot ? data : scope!.Item!;
        return Find(cell, start, path.TrimStart('/'), across);
    }

    /// <summary>Finds a path, with <c>*</c> standing for the column of a cell that is repeated across.</summary>
    private FormData Find(CellLayout cell, FormData start, string path, int across)
    {
        string[] steps = path.Split('.');
        int star = Array.IndexOf(steps, "*");
        if (star > 0 && start.Find(string.Join('.', steps[..star])) is FormList list)
        {
            if (list.Items.Count > cell.Across)
            {
                report(new DrawProblem(DrawProblemKind.TooManyItems, sheet.Name, cell.At, path));
            }

            if (across >= list.Items.Count)
            {
                return FormData.Blank;
            }

            steps[star] = across.ToString(CultureInfo.InvariantCulture);
        }

        if (start.Find(string.Join('.', steps)) is FormData found)
        {
            return found;
        }

        report(new DrawProblem(DrawProblemKind.MissingPath, sheet.Name, cell.At, path));
        return FormData.Blank;
    }

    private CellContent ToContent(CellLayout cell, FormData value) =>
        value is FormNumber number ? CellContent.Number(number.Value) : Fit(cell, ToText(cell, value));

    private CellContent Fit(CellLayout cell, string text)
    {
        string cut = SpreadsheetText.Cut(text);
        if (cut.Length < text.Length)
        {
            report(new DrawProblem(DrawProblemKind.TooLong, sheet.Name, cell.At, cell.Bind ?? cell.Template ?? ""));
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
                report(new DrawProblem(DrawProblemKind.WrongShape, sheet.Name, cell.At, cell.Bind ?? cell.Template ?? ""));
                return "";
        }
    }

    /// <summary>
    /// A total of values that are all blank is blank, because nothing was recorded. A total of no items is 0.
    /// </summary>
    private CellContent Total(CellLayout cell, TotalLayout total, int across, PageContext page)
    {
        int count = 0;
        int numbers = 0;
        decimal sum = 0;
        foreach (string name in total.Blocks)
        {
            int perPage = sheet.Blocks.First(block => block.Name == name).ItemsPerPage;
            int from = total.Scope == TotalScope.Page ? page.Page * perPage : 0;
            int to = total.Scope == TotalScope.All ? int.MaxValue : (page.Page + 1) * perPage;
            IReadOnlyList<FormData> all = items[name];
            for (int i = from; i < Math.Min(to, all.Count); i++)
            {
                count++;
                FormData value = total.Field is null ? FormData.Blank : Find(cell, all[i], total.Field, across);
                if (value is FormNumber number)
                {
                    numbers++;
                    sum += number.Value;
                }
                else if (value is not FormBlank)
                {
                    report(new DrawProblem(DrawProblemKind.NotANumber, sheet.Name, cell.At, total.Field!));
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
