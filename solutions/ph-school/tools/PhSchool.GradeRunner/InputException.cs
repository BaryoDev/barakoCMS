namespace PhSchool.GradeRunner;

/// <summary>The input cannot be used, or no rule covers it. The message goes into the result.</summary>
public sealed class InputException(string message) : Exception(message);
