using PhSchool.Rules.Forms;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>An invented form of two blocks and an invented school. It is not any DepEd form.</summary>
internal static class SampleForm
{
    public const string Json = """
        {
          "id": "sample-register",
          "title": "Sample register",
          "source": { "instrument": "Invented for tests", "paragraph": null, "effectiveFrom": "2027-06-01", "status": "Assumption" },
          "styles": {
            "title": { "bold": true, "fontSize": 14, "horizontal": "Centre" },
            "grid": { "border": "Thin" },
            "centre": { "horizontal": "Centre", "vertical": "Centre", "wrap": true },
            "tall": { "verticalText": true },
            "shade": { "fill": "#D9E1F2" },
            "money": { "decimals": 2, "thousands": true }
          },
          "sheets": [
            {
              "name": "Register",
              "page": { "paper": "Folio", "orientation": "Landscape", "margins": { "left": 0.25, "right": 0.25 } },
              "columns": [ { "columns": "A", "width": 5 }, { "columns": "B:C", "width": 24.5 }, { "columns": "D:F", "width": 4 } ],
              "rows": [ { "row": 1, "height": 24 }, { "row": 5, "height": 18 } ],
              "merges": [ "A1:F1" ],
              "styledRanges": [ { "range": "A4:F4", "style": "grid shade" } ],
              "cells": [
                { "at": "A1", "text": "SAMPLE REGISTER", "style": "title", "on": "First" },
                { "at": "A1", "text": "SAMPLE REGISTER (continued)", "style": "title", "on": "Continued" },
                { "at": "A2", "template": "School: {school.name}, page {#page} of {#pages}" },
                { "at": "F2", "bind": "asOf", "dateFormat": "MM/dd/yyyy" },
                { "at": "A4", "text": "No." },
                { "at": "B4", "text": "LRN", "style": "centre" },
                { "at": "C4", "text": "Name", "style": "centre" },
                { "at": "D4", "bind": "days.*", "across": 3, "style": "tall" },
                { "at": "A8", "text": "Page total" },
                { "at": "B8", "total": { "blocks": [ "boys" ], "scope": "Page" } },
                { "at": "C8", "total": { "blocks": [ "boys" ], "field": "fee", "scope": "ToThisPage" }, "style": "money" },
                { "at": "D8", "total": { "blocks": [ "boys" ], "field": "marks.*" }, "across": 3 },
                { "at": "A9", "text": "Grand total", "on": "Last" },
                { "at": "C9", "total": { "blocks": [ "boys" ], "field": "fee", "scope": "All" }, "style": "money", "on": "Last" }
              ],
              "blocks": [
                {
                  "name": "boys", "list": "learners", "firstRow": 5, "itemsPerPage": 3,
                  "styledRanges": [ { "range": "A5:F5", "style": "grid" } ],
                  "cells": [
                    { "at": "A5", "bind": "#index" },
                    { "at": "B5", "bind": "lrn" },
                    { "at": "C5", "bind": "name" },
                    { "at": "D5", "bind": "marks.*", "across": 3 }
                  ]
                }
              ]
            }
          ]
        }
        """;

    public static FormLayout Layout => FormLayout.Parse(Json);

    public static FormObject Learner(int number, decimal fee = 100.10m) => FormData.Object(
        ("lrn", FormData.Text($"99990000{number:0000}")),
        ("name", FormData.Text($"Invented Learner {number}")),
        ("fee", FormData.Number(fee)),
        ("marks", FormData.List([FormData.Number(1), FormData.Blank, FormData.Number(number)])));

    public static FormObject Data(int learners, params (string Name, FormData Value)[] replace)
    {
        Dictionary<string, FormData> fields = new()
        {
            ["school"] = FormData.Object(("name", FormData.Text("Paaralang Kathang-isip"))),
            ["asOf"] = FormData.Date(new DateOnly(2027, 7, 5)),
            ["days"] = FormData.List([FormData.Text("M"), FormData.Text("T"), FormData.Text("W")]),
            ["learners"] = FormData.List(Enumerable.Range(1, learners).Select(number => Learner(number))),
        };
        foreach ((string name, FormData value) in replace)
        {
            fields[name] = value;
        }

        return new FormObject(fields);
    }

    public static CellModel Cell(this SheetModel sheet, string address)
    {
        CellAddress at = CellAddress.Parse(address);
        return sheet.Rows.Single(row => row.Number == at.Row).Cells.Single(cell => cell.At == at);
    }

    /// <summary>A minimal layout of one sheet around some cells.</summary>
    public static FormLayout With(SheetLayout sheet, params (string Name, CellStyle Style)[] styles) => new(
        "test",
        "Test",
        new RuleSource("Invented for tests", null, null, RuleStatus.Assumption),
        [sheet],
        styles.ToDictionary(style => style.Name, style => style.Style));

    public static PageSetup A4 { get; } = new(PaperSize.A4, PageOrientation.Portrait);
}
