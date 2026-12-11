using System.Reflection;
using System.Text.Json;
using barakoCMS.Infrastructure.Http;
using FastEndpoints;
using FluentAssertions;
using FluentValidation.Results;

namespace BarakoCMS.Tests.Infrastructure;

/// <summary>
/// What the binder's share of <see cref="JsonFaultAnswer"/> answers is what FastEndpoints answers by itself, so a body
/// that is not JSON keeps its answer.
/// </summary>
public class JsonFaultAnswerTests
{
    private static Func<JsonException, ValidationFailure> FastEndpointsOwn()
    {
        var getter = typeof(BindingOptions).GetProperty("JsonExceptionTransformer")!.GetGetMethod(nonPublic: true)!;
        return (Func<JsonException, ValidationFailure>)getter.Invoke(new BindingOptions(), null)!;
    }

    private static List<JsonException> Exceptions() =>
    [
        new JsonException("outer", "$", 0, 4, new JsonException("inner of the root")),
        new JsonException("outer", "$.document", 0, 4, new JsonException("inner of a field")),
        new JsonException("outer", "$.document.items[2].name", 3, 9, new JsonException("inner of a nested one")),
        new JsonException("outer", "$[0]", 0, 1, new JsonException("inner of an array")),
        new JsonException("no path and no inner"),
        new JsonException("outer", "$.age", 0, 2),
        new JsonBindException("age", "Value [x] is not valid for a [int] property!", new JsonException("outer", "$.age", 0, 2)),
        new JsonBindException("age", "Value [x] is not valid for a [int] property!", new JsonException("outer")),
    ];

    [Fact]
    public void The_answer_for_the_binder_is_what_FastEndpoints_gives_by_itself()
    {
        var fastEndpoints = FastEndpointsOwn();
        var exceptions = Exceptions();
        exceptions.Should().NotBeEmpty();

        foreach (var ex in exceptions)
        {
            var own = fastEndpoints(ex);
            var ours = JsonFaultAnswer.ReadingTheRequest(ex);

            ours.PropertyName.Should().Be(own.PropertyName, ex.Message);
            ours.ErrorMessage.Should().Be(own.ErrorMessage, ex.Message);

            // Outside a request there is nothing to say the exception came from server code.
            var outside = JsonFaultAnswer.Transform(ex);
            outside.PropertyName.Should().Be(own.PropertyName, ex.Message);
            outside.ErrorMessage.Should().Be(own.ErrorMessage, ex.Message);
        }
    }

    [Fact]
    public void The_exceptions_cover_a_root_path_a_field_path_an_array_path_and_a_binder_exception()
    {
        var names = Exceptions().Select(e => FastEndpointsOwn()(e).PropertyName).ToList();

        names.Should().Contain("SerializerErrors");
        names.Should().Contain("document");
        names.Should().Contain("document.items[2].name");
        names.Should().Contain("age");
    }

    [Fact]
    public void The_sentence_is_one_sentence_with_no_detail_of_an_exception()
    {
        JsonFaultAnswer.Sentence.Should().Be("The server could not read data it holds to answer this request.");
        JsonFaultAnswer.Sentence.Should().EndWith(".").And.NotContain("Path").And.NotContain("Line").And.NotContain("Exception");
    }
}
