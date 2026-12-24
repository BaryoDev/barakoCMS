#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Forms;

/// <summary>A form drawn from a layout and data.</summary>
/// <param name="BoundCells">Every cell whose value came from the data, blank ones included.</param>
/// <param name="Problems">What the data did not have or did not fit. The cells concerned are left blank or cut short.</param>
public sealed record DrawnForm(
    FormLayout Layout,
    WorkbookModel Workbook,
    IReadOnlyList<BoundCell> BoundCells,
    IReadOnlyList<DrawProblem> Problems);

/// <summary>One filled cell.</summary>
/// <param name="Page">Counted from 1.</param>
/// <param name="At">The address in the layout, which is the address in an official blank laid out the same way.</param>
/// <param name="DrawnAt">The address in the drawn workbook, further down when the form has several pages.</param>
public sealed record BoundCell(string Sheet, int Page, CellAddress At, CellAddress DrawnAt, CellContent Content);

public enum DrawProblemKind
{
    /// <summary>The data has no such path.</summary>
    MissingPath,

    /// <summary>The path leads to an object or a list where a value was needed, or the reverse.</summary>
    WrongShape,

    /// <summary>A total met text or a date.</summary>
    NotANumber,

    /// <summary>A list is longer than the columns a cell is repeated across, so some items are not shown.</summary>
    TooManyItems,

    /// <summary>Text is longer than a cell holds, so its end is not shown.</summary>
    TooLong,

    /// <summary>The value is written, but the cell is too narrow to show all of it in print.</summary>
    DoesNotFit,

    /// <summary>Nothing is written, because there are too few boxes for the letters or no box to tick for the value.</summary>
    NoPlace,

    /// <summary>The data has a value the form has no box for, so the form does not say it. The problem has only the path.</summary>
    NoBox,
}

/// <summary>It names places and paths, never a value, so it is safe to log.</summary>
/// <param name="At">Where the value stands in the layout, so for a list the row of the item and not the first row.</param>
/// <param name="Copy">Which page or copy, counted from 1. Null when there is only one.</param>
public sealed record DrawProblem(DrawProblemKind Kind, string Sheet, string At, string Path, int? Copy = null);

public static class FormDrawer
{
    /// <summary>As <see cref="Draw"/>, and also reports each list that is longer than the form and each value the form has no box for.</summary>
    /// <exception cref="FormLayoutException">The layout itself has mistakes.</exception>
    public static DrawnForm DrawAndReportTheRest(FormLayout layout, FormData data)
    {
        DrawnForm form = Draw(layout, data);
        return form with { Problems = [.. form.Problems, .. ListsWithoutARow.Find(layout, data), .. ValuesWithoutABox.Find(ValuesWithoutABox.PathsOf(layout), data)] };
    }

    /// <exception cref="FormLayoutException">The layout itself has mistakes.</exception>
    public static DrawnForm Draw(FormLayout layout, FormData data)
    {
        layout.ThrowIfInvalid();
        List<BoundCell> bound = [];
        // A path missing from 40 items is one mistake in the layout, so a problem is reported once.
        HashSet<DrawProblem> seen = [];
        List<DrawProblem> problems = [];
        void Report(DrawProblem problem)
        {
            if (seen.Add(problem))
            {
                problems.Add(problem);
            }
        }

        List<SheetModel> sheets = [];
        foreach (SheetLayout sheet in layout.Sheets)
        {
            sheets.Add(new SheetDrawing(layout, sheet, data, bound, Report).Draw());
        }

        return new DrawnForm(layout, new WorkbookModel(sheets), bound, problems);
    }
}
