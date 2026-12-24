namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>
/// Both layouts as data for the forms engine. The core values part is left out: two sites disagree on its
/// rating words, and the official form has not been seen.
/// </summary>
internal static class ReportCardLayouts
{
    /// <summary>Cells whose text may go on to a second sheet, with the heading it gets there.</summary>
    public static IReadOnlyList<LongText> NumericalLongTexts { get; } =
        [new("A34", "Notes", "Notes: "), new("A35", "Adviser's comment", "Adviser's comment: ")];

    public static IReadOnlyList<LongText> DescriptiveLongTexts { get; } =
    [
        new("A25", "Notes", "Notes: "),
        new("A26", "Adviser's comment", "Adviser's comment: "),
        .. Enumerable.Range(9, ReportCards.MostRatingRows).Select(row => new LongText($"F{row}", null, "")),
    ];

    public const string Numerical = """
        {
          "id": "school-report-card-numerical",
          "title": "Report card (school layout, not the official SF9)",
          "source": { "instrument": "School layout. The official SF9 for three terms has not been seen", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "styles": {
            "title": { "bold": true, "fontSize": 13, "horizontal": "Centre", "vertical": "Centre" },
            "sub": { "horizontal": "Centre" },
            "bold": { "bold": true },
            "grid": { "border": "Thin", "vertical": "Centre" },
            "head": { "bold": true, "horizontal": "Centre", "vertical": "Centre", "wrap": true, "fill": "#E8EDF4" },
            "centre": { "horizontal": "Centre", "vertical": "Centre" },
            "wrap": { "wrap": true, "vertical": "Top" },
            "small": { "fontSize": 8 },
            "line": { "border": "Thin", "sides": "Bottom", "horizontal": "Centre" }
          },
          "sheets": [
            {
              "name": "Report card",
              "page": { "paper": "A4", "orientation": "Portrait", "margins": { "left": 0.5, "right": 0.5, "top": 0.4, "bottom": 0.4 }, "centreHorizontally": true },
              "defaultRowHeight": 14.5,
              "columns": [ { "columns": "A", "width": 32 }, { "columns": "B:E", "width": 9 }, { "columns": "F", "width": 17 }, { "columns": "G", "width": 14 } ],
              "rows": [ { "row": 1, "height": 22 }, { "row": 8, "height": 26 }, { "row": 9, "height": 16 }, { "row": 34, "height": 78 }, { "row": 35, "height": 44 }, { "row": 36, "height": 26 }, { "row": 37, "height": 24 }, { "row": 39, "height": 26 } ],
              "merges": [ "A1:G1", "A2:G2", "A3:G3", "A4:G4", "A5:D5", "A6:D6", "E5:G5", "E6:G6", "A33:G33", "A34:G34", "A35:G35", "A36:G36", "E37:G37", "E38:G38", "A39:G39", "A40:G40" ],
              "styledRanges": [
                { "range": "A8:G8", "style": "grid head" },
                { "range": "A25:G25", "style": "grid" },
                { "range": "A27:E27", "style": "grid head" },
                { "range": "A28:E28", "style": "grid" },
                { "range": "A29:E29", "style": "grid" },
                { "range": "A30:E30", "style": "grid" },
                { "range": "A31:E31", "style": "grid" }
              ],
              "cells": [
                { "at": "A1", "text": "Report card (school layout, not the official SF9)", "style": "title" },
                { "at": "A2", "bind": "reportName", "style": "sub bold" },
                { "at": "A3", "bind": "school", "style": "sub" },
                { "at": "A4", "template": "School year {schoolYear}, through Term {throughTerm}", "style": "sub" },
                { "at": "A5", "template": "Name: {learner}" },
                { "at": "A6", "template": "Grade and section: {gradeAndSection}" },
                { "at": "E5", "template": "LRN: {lrn}" },
                { "at": "E6", "template": "Sex: {sex}" },
                { "at": "A8", "bind": "areaHeading" },
                { "at": "B8", "text": "Term 1" },
                { "at": "C8", "text": "Term 2" },
                { "at": "D8", "text": "Term 3" },
                { "at": "E8", "text": "Final grade" },
                { "at": "F8", "bind": "descriptorHeading" },
                { "at": "G8", "text": "Remark" },
                { "at": "A25", "text": "General average", "style": "bold" },
                { "at": "E25", "bind": "generalAverage", "style": "centre bold" },
                { "at": "A27", "text": "Attendance" },
                { "at": "B27", "text": "Term 1" },
                { "at": "C27", "text": "Term 2" },
                { "at": "D27", "text": "Term 3" },
                { "at": "E27", "text": "Year" },
                { "at": "A28", "text": "Class days" },
                { "at": "B28", "bind": "attendance.classDays.*", "across": 4, "style": "centre" },
                { "at": "A29", "text": "Days present" },
                { "at": "B29", "bind": "attendance.present.*", "across": 4, "style": "centre" },
                { "at": "A30", "text": "Days absent" },
                { "at": "B30", "bind": "attendance.absent.*", "across": 4, "style": "centre" },
                { "at": "A31", "text": "Times late" },
                { "at": "B31", "bind": "attendance.late.*", "across": 4, "style": "centre" },
                { "at": "A33", "template": "Remark: {remark}", "style": "bold" },
                { "at": "A34", "template": "Notes: {notes}", "style": "wrap small" },
                { "at": "A35", "template": "Adviser's comment: {comment}", "style": "wrap small" },
                { "at": "A36", "template": "{legend}", "style": "wrap small" },
                { "at": "A37", "bind": "adviser", "style": "line" },
                { "at": "E37", "bind": "schoolHead", "style": "line" },
                { "at": "A38", "text": "Class adviser", "style": "sub small" },
                { "at": "E38", "text": "School head", "style": "sub small" },
                { "at": "A39", "text": "Parent or guardian:  Term 1 ____________________   Term 2 ____________________   Term 3 ____________________" },
                { "at": "A40", "text": "This layout was made by the school system. DepEd has not approved it.", "style": "sub small" }
              ],
              "blocks": [
                {
                  "name": "areas", "list": "rows", "firstRow": 9, "itemsPerPage": 16, "keepEmptyRows": false,
                  "styledRanges": [ { "range": "A9:G9", "style": "grid" } ],
                  "cells": [
                    { "at": "A9", "bind": "area" },
                    { "at": "B9", "bind": "terms.*", "across": 3, "style": "centre" },
                    { "at": "E9", "bind": "final", "style": "centre bold" },
                    { "at": "F9", "bind": "descriptor", "style": "centre" },
                    { "at": "G9", "bind": "remark", "style": "centre" }
                  ]
                }
              ]
            }
          ]
        }
        """;

    public const string Descriptive = """
        {
          "id": "school-report-card-descriptive",
          "title": "Report card (school layout, not the official SF9)",
          "source": { "instrument": "School layout. The official SF9 for three terms has not been seen", "paragraph": null, "effectiveFrom": null, "status": "Assumption" },
          "styles": {
            "title": { "bold": true, "fontSize": 13, "horizontal": "Centre", "vertical": "Centre" },
            "sub": { "horizontal": "Centre" },
            "bold": { "bold": true },
            "grid": { "border": "Thin", "vertical": "Centre" },
            "head": { "bold": true, "horizontal": "Centre", "vertical": "Centre", "wrap": true, "fill": "#E8EDF4" },
            "centre": { "horizontal": "Centre", "vertical": "Centre" },
            "wrap": { "wrap": true, "vertical": "Top" },
            "small": { "fontSize": 8 },
            "line": { "border": "Thin", "sides": "Bottom", "horizontal": "Centre" }
          },
          "sheets": [
            {
              "name": "Report card",
              "page": { "paper": "A4", "orientation": "Portrait", "margins": { "left": 0.5, "right": 0.5, "top": 0.4, "bottom": 0.4 }, "centreHorizontally": true },
              "defaultRowHeight": 14.5,
              "columns": [ { "columns": "A", "width": 26 }, { "columns": "B:D", "width": 7 }, { "columns": "E", "width": 9 }, { "columns": "F", "width": 46 } ],
              "rows": [ { "row": 1, "height": 22 }, { "row": 8, "height": 26 }, { "row": 9, "height": 35 }, { "row": 25, "height": 66 }, { "row": 26, "height": 44 }, { "row": 27, "height": 26 }, { "row": 28, "height": 24 }, { "row": 30, "height": 26 } ],
              "merges": [ "A1:F1", "A2:F2", "A3:F3", "A4:F4", "A5:E5", "A6:E6", "A25:F25", "A26:F26", "A27:F27", "A30:F30", "A31:F31" ],
              "styledRanges": [
                { "range": "A8:F8", "style": "grid head" },
                { "range": "A19:E19", "style": "grid head" },
                { "range": "A20:E20", "style": "grid" },
                { "range": "A21:E21", "style": "grid" },
                { "range": "A22:E22", "style": "grid" },
                { "range": "A23:E23", "style": "grid" }
              ],
              "cells": [
                { "at": "A1", "text": "Report card (school layout, not the official SF9)", "style": "title" },
                { "at": "A2", "bind": "reportName", "style": "sub bold" },
                { "at": "A3", "bind": "school", "style": "sub" },
                { "at": "A4", "template": "School year {schoolYear}, through Term {throughTerm}", "style": "sub" },
                { "at": "A5", "template": "Name: {learner}" },
                { "at": "A6", "template": "Grade and section: {gradeAndSection}" },
                { "at": "F5", "template": "LRN: {lrn}" },
                { "at": "F6", "template": "Sex: {sex}" },
                { "at": "A8", "bind": "areaHeading" },
                { "at": "B8", "text": "Term 1" },
                { "at": "C8", "text": "Term 2" },
                { "at": "D8", "text": "Term 3" },
                { "at": "E8", "text": "Year end" },
                { "at": "F8", "text": "Strengths, emerging skills and next steps" },
                { "at": "A19", "text": "Attendance" },
                { "at": "B19", "text": "Term 1" },
                { "at": "C19", "text": "Term 2" },
                { "at": "D19", "text": "Term 3" },
                { "at": "E19", "text": "Year" },
                { "at": "A20", "text": "Class days" },
                { "at": "B20", "bind": "attendance.classDays.*", "across": 4, "style": "centre" },
                { "at": "A21", "text": "Days present" },
                { "at": "B21", "bind": "attendance.present.*", "across": 4, "style": "centre" },
                { "at": "A22", "text": "Days absent" },
                { "at": "B22", "bind": "attendance.absent.*", "across": 4, "style": "centre" },
                { "at": "A23", "text": "Times late" },
                { "at": "B23", "bind": "attendance.late.*", "across": 4, "style": "centre" },
                { "at": "A25", "template": "Notes: {notes}", "style": "wrap small" },
                { "at": "A26", "template": "Adviser's comment: {comment}", "style": "wrap small" },
                { "at": "A27", "template": "{legend}", "style": "wrap small" },
                { "at": "A28", "bind": "adviser", "style": "line" },
                { "at": "F28", "bind": "schoolHead", "style": "line" },
                { "at": "A29", "text": "Class adviser", "style": "sub small" },
                { "at": "F29", "text": "School head", "style": "sub small" },
                { "at": "A30", "text": "Parent or guardian:  Term 1 ____________________   Term 2 ____________________   Term 3 ____________________" },
                { "at": "A31", "text": "This layout was made by the school system. DepEd has not approved it.", "style": "sub small" }
              ],
              "blocks": [
                {
                  "name": "areas", "list": "rows", "firstRow": 9, "itemsPerPage": 9, "keepEmptyRows": false,
                  "styledRanges": [ { "range": "A9:F9", "style": "grid" } ],
                  "cells": [
                    { "at": "A9", "bind": "area" },
                    { "at": "B9", "bind": "terms.*", "across": 3, "style": "centre" },
                    { "at": "E9", "bind": "final", "style": "centre bold" },
                    { "at": "F9", "bind": "remark", "style": "wrap small" }
                  ]
                }
              ]
            }
          ]
        }
        """;
}
