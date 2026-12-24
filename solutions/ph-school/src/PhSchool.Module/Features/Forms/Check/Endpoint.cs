using PhSchool.Module.Features.Forms.Available;
using PhSchool.Module.Forms;

namespace PhSchool.Module.Features.Forms.Check;

/// <summary>
/// POST /api/schools/forms/{form}/check with the same query as fill. Says what filling this blank would leave
/// out or cut, without returning the form.
/// </summary>
internal sealed class Endpoint(FormFilling filling) : FormEndpoint<Response>(filling)
{
    public override void Configure() => Take("/api/schools/forms/{form}/check");

    public override async Task HandleAsync(FormRequest req, CancellationToken ct)
    {
        if (await FillAsync(req, ct) is { } done)
        {
            await Send.OkAsync(
                new Response(
                    done.Form.Id,
                    done.Filled.IsTheMappedBlank,
                    done.Filled.Copies.Count,
                    [.. done.Filled.Problems.Select(p => new Problem(p.Kind.ToString(), p.Sheet, p.At, p.Path))],
                    done.Notes,
                    done.LeftBlank,
                    OpenPart.Of(done.Form.Map)),
                ct);
        }
    }
}
