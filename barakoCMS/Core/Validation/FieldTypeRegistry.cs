using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace barakoCMS.Core.Validation;

/// <summary>
/// The single source of truth for content-type field types.
///
/// Two layers of validation used to live in three places that drifted apart
/// (the two <c>*ValidatorService</c>s and this namespace's static helpers): one
/// accepted <c>text</c>/<c>number</c>, another rejected them, and a doc comment
/// advertised <c>richtext</c>/<c>reference</c> that no validator accepted. Every
/// validator now reads from this registry, so the allowed set and the per-type
/// value check can never disagree. Adding a field type is one entry here.
///
/// Because all content shares one <c>Content</c> document with a JSONB
/// <c>Data</c> bag, most new types are "a string plus a format rule", validated
/// at the application layer, Contentful/Sanity style.
///
/// That includes <c>reference</c>. Real relational integrity, typed columns and
/// foreign keys, was considered and refused for 4.0: it would mean a migration
/// for every field added, and the content model here is defined at runtime by
/// whoever is clicking around the admin. The two cannot both be true.
/// </summary>
public static class FieldTypeRegistry
{
    /// <summary>What a field type is, for validation and for the admin editor.</summary>
    /// <param name="Name">Canonical lower-case name.</param>
    /// <param name="EditorHint">
    /// Hint the admin uses to pick an input control (e.g. <c>text</c>, <c>email</c>,
    /// <c>richtext</c>, <c>money</c>, <c>datetime</c>). Falls back to <c>text</c>.
    /// </param>
    /// <param name="IsValidValue">Does a supplied value conform to this type?</param>
    public sealed record FieldTypeSpec(string Name, string EditorHint, Func<object, bool> IsValidValue);

    // Compiled once. Email/slug are intentionally pragmatic, not RFC-exhaustive:
    // enough to catch obvious mistakes without rejecting legitimate values.
    //
    // An email value is a bare address. A display name form ("Ana <a@b.c>"), angle brackets,
    // quotes, the other characters that delimit an address in a mail header, and control or format
    // characters are refused, because the value is handed to mail headers and rendered as text, and
    // in either place those characters change what the value means. 254 is the longest address a
    // mail server accepts (RFC 5321), and the cap keeps the match short.
    private const int MaxEmailLength = 254;
    private static readonly Regex EmailRegex =
        new(@"^[^@\s<>()\[\]\\,;:""\p{C}]+@[^@\s<>()\[\]\\,;:""\p{C}]+\.[^@\s<>()\[\]\\,;:""\p{C}]+\z", RegexOptions.Compiled);
    private static readonly Regex SlugRegex =
        new(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.Compiled);

    // Canonical spec per distinct type. Aliases are wired up in the lookup below so
    // both a spec's canonical name and its aliases resolve to the same behaviour.
    private static readonly FieldTypeSpec[] Specs =
    {
        // --- Existing primitives (behaviour preserved) ------------------------
        new("string",   "text",     IsString),
        new("text",     "textarea", IsString),
        new("int",      "number",   IsInteger),
        new("bool",     "checkbox", IsBoolean),
        new("datetime", "datetime", IsDateTime),
        new("date",     "date",     IsDateTime),
        new("decimal",  "number",   IsDecimal),
        new("array",    "tags",     IsArray),
        new("object",   "json",     IsObject),

        // --- F.1 validation-shaped types --------------------------------------
        // Mostly a string plus a format check, so they read as their own type in
        // the admin and reject malformed values at the API instead of silently
        // storing junk in the JSON bag.
        new("email",    "email",    v => AsString(v) is { Length: <= MaxEmailLength } s && EmailRegex.IsMatch(s)),
        new("url",      "url",      v => AsString(v) is { } s && IsAbsoluteUrl(s)),
        new("slug",     "slug",     v => AsString(v) is { } s && SlugRegex.IsMatch(s)),
        new("uuid",     "text",     v => AsString(v) is { } s && Guid.TryParse(s, out _)),
        // Neither of these is sanitised. Both store and return whatever string was saved, so the
        // author of an entry decides what a consumer renders.
        //
        // That is survivable for markdown, because a renderer that drops raw HTML is the ordinary
        // way to render it and makes an untrusted body harmless. It is not survivable for richtext,
        // whose only use is to be rendered as HTML, so anyone who can edit content can put script on
        // every page that shows it. The shipped blueprints therefore offer markdown; richtext stays
        // valid for a deployment that sanitises on its own side and knows it is doing so. See #669.
        new("richtext", "richtext", IsString),
        new("markdown", "markdown", IsString),
        new("time",     "time",     v => AsString(v) is { } s && IsTime(s)),
        new("json",     "json",     IsJson),
        // A number, like decimal. A field that declares a currency is also held to that currency's
        // decimal places, which needs the definition, so ContentValidatorService checks it through
        // MoneyFields.
        new("money",    "money",    IsDecimal),

        // A pointer to another content item, Contentful and Sanity style rather than a real foreign
        // key. Real relational integrity would mean typed columns and a migration for every new
        // field, which cannot work when the content model is defined at runtime through the admin.
        //
        // Only the shape is checked here, because this registry is a pure function of the value and
        // cannot reach the database. That the target exists, and is of the declared type, is checked
        // by ContentValidatorService, which has a session.
        new("reference", "reference", v => AsString(v) is { } s && Guid.TryParse(s, out _)),

        // A coordinate pair, { "lat": number, "lng": number }, checked as a real position rather
        // than free text. Delivery filters on it in SQL (see DeliveryQuery), which is why the shape
        // is fixed to numbers under those two keys: the query casts them and a string would not
        // cast. A string, an array, a missing key or a value outside the range is refused.
        new("geopoint", "geopoint", v => TryReadGeoPoint(v, out _, out _)),

        // One value, or a list of values, from options the field declares. Only the shape is checked
        // here, a string or a list of strings, because this is a pure function of the value. Whether
        // each value is a declared option, and whether the field takes one or several, needs the
        // definition, so ContentValidatorService checks it.
        new("choice", "choice", v => TryReadChoice(v, out _, out _)),

        // A random string the server generates when the entry is created. A caller never supplies
        // one, so no write path asks whether a sent value is valid: the value is dropped and the
        // stored or generated one is used. See TokenFields.
        new("token", "token", IsString),

        // The id of one stored file. Only the shape is checked here. Whether the file exists and
        // the caller may use it needs the file store and the caller, so ContentValidatorService
        // checks it through FileFields.
        new(FileFields.TypeName, "file", v => FileFields.TryReadId(v, out _)),

        // A list of blocks, each an object naming its type. Only the shape is checked here. Whether
        // each block and property is one the tenant's renderer registered needs the tenant's block
        // schema, so ContentValidatorService checks it through BlockFields.
        new(BlockFields.TypeName, BlockFields.TypeName, BlockFields.IsShape),

        // A small image carried in the entry as a data URI, checked in full here because the check
        // needs nothing but the value. See InlineImageFields.
        new(InlineImageFields.TypeName, InlineImageFields.TypeName, InlineImageFields.IsValid),
    };

    // Alias -> canonical spec. Aliases are the historical synonyms both live
    // validators already accepted; keeping them here means no existing content
    // type breaks and there is still exactly one place that defines the set.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["integer"] = "int",
        ["number"]  = "int",
        ["boolean"] = "bool",
    };

    private static readonly Dictionary<string, FieldTypeSpec> Lookup = BuildLookup();

    private static Dictionary<string, FieldTypeSpec> BuildLookup()
    {
        var map = new Dictionary<string, FieldTypeSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in Specs)
            map[spec.Name] = spec;
        foreach (var (alias, canonical) in Aliases)
            map[alias] = map[canonical];
        return map;
    }

    /// <summary>Every accepted type name, aliases included, sorted for stable error messages.</summary>
    public static IReadOnlyList<string> AllowedTypeNames { get; } =
        Lookup.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>Every canonical type, in the order declared above. An alias is not an entry of its own.</summary>
    internal static IReadOnlyList<FieldTypeSpec> Types => Specs;

    /// <summary>The other names a canonical type is accepted under, sorted. Empty for most.</summary>
    internal static IReadOnlyList<string> AliasesOf(string canonical) =>
        Aliases
            .Where(alias => string.Equals(alias.Value, canonical, StringComparison.OrdinalIgnoreCase))
            .Select(alias => alias.Key)
            .OrderBy(alias => alias, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Is <paramref name="type"/> a known field type (case-insensitive)?</summary>
    public static bool IsKnownType(string? type) =>
        !string.IsNullOrWhiteSpace(type) && Lookup.ContainsKey(type);

    /// <summary>
    /// The canonical spelling of a known field type, with an alias or a different case resolved
    /// (<c>Integer</c> gives <c>int</c>), or null when the type is not known.
    /// </summary>
    internal static string? CanonicalName(string? type) =>
        IsKnownType(type) ? Lookup[type!].Name : null;

    /// <summary>
    /// Does <paramref name="value"/> conform to <paramref name="type"/>? Returns
    /// false for an unknown type. Null handling (required vs optional) is the
    /// caller's concern — this only judges a present value.
    /// </summary>
    public static bool IsValidValue(string type, object value) =>
        Lookup.TryGetValue(type, out var spec) && spec.IsValidValue(value);

    /// <summary>
    /// Canonical names whose values are stored as JSON numbers rather than JSON strings.
    /// </summary>
    /// <remarks>
    /// jsonb compares by type before value, so a stored number never equals a string carrying the
    /// same digits. Anything comparing a caller's text against stored content has to know which of
    /// the two it is looking at, and the schema is the only thing that does.
    /// </remarks>
    private static readonly HashSet<string> NumericCanonical =
        new(StringComparer.OrdinalIgnoreCase) { "int", "decimal", "money" };

    /// <summary>Is a value of this type stored as a JSON number? Unknown types are not.</summary>
    public static bool IsNumericType(string? type) =>
        type is not null
        && Lookup.TryGetValue(type, out var spec)
        && NumericCanonical.Contains(spec.Name);

    /// <summary>
    /// Reads plain decimal text as the amount of a money field that declares a currency, for a
    /// writer that only has text, such as a spreadsheet import. False for any other field, and for
    /// text that is not an optional sign, digits and at most one point.
    /// </summary>
    /// <remarks>
    /// The entry validator refuses text in such a field, so a module whose input is text converts
    /// with this first and stores a number. Whether the amount fits the currency's decimal places
    /// is still the validator's to say.
    /// </remarks>
    public static bool TryReadAmountText(barakoCMS.Models.FieldDefinition field, object? value, out decimal amount) =>
        MoneyFields.TryReadAmountText(field, value, out amount);

    /// <summary>
    /// The currency a money field's amounts are in and the decimal places an entry write holds them
    /// to, or false for a field that declares none. The scale is the field's own when it declares
    /// one and the currency's minor unit otherwise, so a caller needs no currency table.
    /// </summary>
    public static bool TryGetCurrency(barakoCMS.Models.FieldDefinition field, out string currency, out int scale) =>
        MoneyFields.TryResolve(field, out currency, out scale);

    /// <summary>
    /// Whether the server generates this field's value, so a write never takes one from a caller
    /// and an export has nothing an import could use. True for a <c>token</c> field.
    /// </summary>
    public static bool IsServerGenerated(barakoCMS.Models.FieldDefinition field) =>
        TokenFields.IsToken(field.Type);

    /// <summary>
    /// Sets what a field's type decides when a definition leaves it out, before the definition is
    /// checked and stored. A <c>token</c> field declared Public, which is what a definition that
    /// states no sensitivity holds, becomes Hidden. Nothing else is changed.
    /// </summary>
    /// <remarks>
    /// For a module that stores definitions, as the create, add field and blueprint routes do.
    /// The type validator refuses a Public token, so a route that skips this refuses the
    /// definition instead of storing it.
    /// </remarks>
    public static void ApplyTypeDefaults(IEnumerable<barakoCMS.Models.FieldDefinition?>? fields) =>
        TokenFields.ApplyDefaults(fields);

    /// <summary>The admin editor hint for a type, or <c>text</c> if unknown.</summary>
    public static string EditorHintFor(string type) =>
        Lookup.TryGetValue(type, out var spec) ? spec.EditorHint : "text";

    // --- JSON-aware primitive checks (shared by every validator) --------------
    // These preserve the exact acceptance the live ContentValidatorService had,
    // so moving to the registry changes no behaviour for existing types.

    private static string? AsString(object value) => value switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        _ => null,
    };

    private static bool IsString(object value) => AsString(value) is not null;

    // An int field holds any 64-bit integer (#706). A request body reaches this as a long, from
    // ObjectJsonConverter, and a raw JsonElement or numeric text reaches it from a module or a
    // stored value, so all three take the same range. A fraction, or a number past Int64, is refused.
    private static bool IsInteger(object value)
    {
        if (value is int or long or short or byte or sbyte or ushort or uint) return true;
        if (value is JsonElement { ValueKind: JsonValueKind.Number } je) return je.TryGetInt64(out _);
        if (value is string s) return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        return false;
    }

    private static bool IsBoolean(object value)
    {
        if (value is bool) return true;
        if (value is JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False }) return true;
        if (value is string s) return bool.TryParse(s, out _);
        return false;
    }

    private static bool IsDateTime(object value) => TryReadDateTime(value, out _);

    /// <summary>
    /// A value of a <c>date</c> or <c>datetime</c> field as the instant it names, in UTC, read the way
    /// the field's type check accepts it: a DateTime or DateTimeOffset, ISO 8601 text in a JsonElement,
    /// or text <see cref="DateTime.TryParse(string?, out DateTime)"/> reads in the current culture. Text
    /// with no offset is read as UTC. False exactly when the type check refuses the value.
    /// </summary>
    internal static bool TryReadDateTime(object? value, out DateTime utc)
    {
        DateTime read;
        switch (value)
        {
            case DateTimeOffset moment:
                utc = moment.UtcDateTime;
                return true;
            case DateTime time:
                read = time;
                break;
            case JsonElement { ValueKind: JsonValueKind.String } je when je.TryGetDateTime(out var fromJson):
                read = fromJson;
                break;
            case string s when DateTime.TryParse(s, out var parsed):
                read = parsed;
                break;
            default:
                utc = default;
                return false;
        }

        utc = read.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(read, DateTimeKind.Utc) : read.ToUniversalTime();
        return true;
    }

    private static bool IsDecimal(object value)
    {
        // A double past decimal's range can be Infinity (1e400 reads as one), and JSON cannot
        // write it back, so it would pass here and throw when the document is stored.
        if (value is double d) return double.IsFinite(d);
        if (value is float f) return float.IsFinite(f);
        if (value is decimal or int or long) return true;
        if (value is JsonElement { ValueKind: JsonValueKind.Number } je) return je.TryGetDecimal(out _);
        if (value is string s) return decimal.TryParse(s, out _);
        return false;
    }

    private static bool IsArray(object value)
    {
        if (value is string) return false;
        if (value is System.Collections.IDictionary) return false;
        if (value is System.Collections.IEnumerable) return true;
        return value is JsonElement { ValueKind: JsonValueKind.Array };
    }

    private static bool IsObject(object value)
    {
        if (value is string or int or bool or DateTime or decimal) return false;
        if (IsArray(value)) return false;
        if (value is IDictionary<string, object>) return true;
        if (value is JsonElement { ValueKind: JsonValueKind.Object }) return true;
        return value.GetType().IsClass;
    }

    /// <summary>
    /// Reads a choice value as the strings it holds, and whether it arrived as a list, or returns
    /// false when it is neither a string nor a list of strings.
    /// </summary>
    /// <remarks>
    /// A list arrives as a <see cref="JsonElement"/> from a raw request and as a
    /// <c>List&lt;object&gt;</c> after <c>ObjectJsonConverter</c> has read a body or a stored document.
    /// A list holding anything but strings is refused as a whole rather than read in part.
    /// </remarks>
    public static bool TryReadChoice(object? value, out List<string> values, out bool isList)
    {
        values = new List<string>();
        isList = false;

        if (value is null) return false;

        if (AsString(value) is { } single)
        {
            values.Add(single);
            return true;
        }

        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Array } je:
                foreach (var item in je.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return false;
                    values.Add(item.GetString()!);
                }
                break;
            case System.Collections.IDictionary:
            case JsonElement:
                return false;
            case System.Collections.IEnumerable list:
                foreach (var item in list)
                {
                    if (item is null || AsString(item) is not { } s) return false;
                    values.Add(s);
                }
                break;
            default:
                return false;
        }

        isList = true;
        return true;
    }

    // A json field holds an arbitrary structured value: an object or an array.
    private static bool IsJson(object value) => IsObject(value) || IsArray(value);

    /// <summary>
    /// Reads a geopoint value, whatever the object shape it arrived in, or returns false.
    /// </summary>
    /// <remarks>
    /// Three shapes reach this: a <see cref="JsonElement"/> from a raw request, a
    /// <c>Dictionary&lt;string, object&gt;</c> with <c>long</c>/<c>decimal</c> values after
    /// <c>ObjectJsonConverter</c> has read a body or a stored document, and a dictionary a test built
    /// with doubles. Keys are exactly <c>lat</c> and <c>lng</c>, so the SQL that reads them back can
    /// address them with a plain <c>-&gt;</c>. A number outside the range is refused rather than
    /// wrapped: a longitude of 200 is a mistake, not a position.
    /// </remarks>
    public static bool TryReadGeoPoint(object? value, out double lat, out double lng)
    {
        lat = 0;
        lng = 0;

        double? latRaw = null, lngRaw = null;
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } je:
                if (je.TryGetProperty("lat", out var jl) && jl.ValueKind == JsonValueKind.Number && jl.TryGetDouble(out var a))
                    latRaw = a;
                if (je.TryGetProperty("lng", out var jn) && jn.ValueKind == JsonValueKind.Number && jn.TryGetDouble(out var b))
                    lngRaw = b;
                break;
            case IDictionary<string, object> dict:
                if (dict.TryGetValue("lat", out var dl)) latRaw = AsDouble(dl);
                if (dict.TryGetValue("lng", out var dn)) lngRaw = AsDouble(dn);
                break;
            default:
                return false;
        }

        if (latRaw is not { } la || lngRaw is not { } ln) return false;
        if (double.IsNaN(la) || double.IsInfinity(la) || double.IsNaN(ln) || double.IsInfinity(ln)) return false;
        if (la < -90 || la > 90 || ln < -180 || ln > 180) return false;

        lat = la;
        lng = ln;
        return true;
    }

    // Numbers only, whichever CLR type the deserializer chose. A numeric string is not a number
    // here: the SQL casts the stored jsonb number and would not cast a string.
    private static double? AsDouble(object? value) => value switch
    {
        double d => d,
        float f => f,
        decimal m => (double)m,
        int i => i,
        long l => l,
        short sh => sh,
        byte by => by,
        JsonElement { ValueKind: JsonValueKind.Number } je when je.TryGetDouble(out var d) => d,
        _ => null,
    };

    private static bool IsAbsoluteUrl(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsTime(string s) =>
        TimeOnly.TryParse(s, out _) || TimeSpan.TryParse(s, out _);
}
