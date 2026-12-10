namespace barakoCMS.Modules;

internal sealed partial class ModuleCatalogue
{
    /// <summary>
    /// The rules on <see cref="ModuleScreenParameter.ChoicesRoute"/>: a string or int parameter, no fixed
    /// choices beside it, and a plain GET path of the module with no placeholder.
    /// </summary>
    private static string? ChoicesRouteProblem(ModuleScreenParameter parameter, string? prefix)
    {
        if (parameter.ChoicesRoute is null)
        {
            return null;
        }

        var name = parameter.Name;
        if (parameter.Type is not (ModuleScreenParameterType.String or ModuleScreenParameterType.Int))
        {
            return $"parameter '{name}' has a choices route but its type {parameter.Type} is not string or int";
        }

        if ((parameter.Choices?.Count ?? 0) > 0)
        {
            return $"parameter '{name}' has both choices and a choices route";
        }

        if (parameter.ChoicesRoute.Contains('{'))
        {
            return $"the choices route of parameter '{name}' can not hold a {{placeholder}}: there is no row to fill it from";
        }

        return PathProblem(parameter.ChoicesRoute, prefix, $"the choices route of parameter '{name}'");
    }
}
