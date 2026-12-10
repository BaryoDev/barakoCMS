namespace barakoCMS.Modules;

/// <summary>
/// One entry of a closed list on a screen: a value the route sends or accepts and the label to show
/// for it.
/// </summary>
/// <param name="Value">
/// Text of 1 to 40 characters with no control, format, line separator or paragraph separator characters. It is the cell's JSON
/// text: the console compares <c>0</c> to <c>"0"</c>, <c>true</c> to <c>"true"</c> and a string to
/// itself, ordinal, and a cell with no match shows its raw value. On an <c>int</c> field a value must
/// be an integer written without a plus sign or leading zeros. Unique within the list.
/// </param>
/// <param name="Label">1 to 60 characters after trimming, plain text, never markup.</param>
/// <remarks>
/// At most 50 entries in one list and at most 200 in a screen (field options and parameter choices
/// together). A screen that breaks a rule is dropped with a warning.
/// </remarks>
public sealed record ModuleScreenOption(string Value, string Label);
