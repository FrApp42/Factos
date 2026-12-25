using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api;

/// How Laravel reads request input, where it differs from ASP.NET's binders.
public static class LaravelInput
{
    /// A query-string array: `key[]=a&key[]=b`, `key[0]=a`, or a bare `key=a` (which
    /// `(array)` turns into a one-element list). Empty strings become null, as
    /// ConvertEmptyStringsToNull does. Null when the key is absent.
    public static List<string?>? QueryArray(HttpRequest request, string key)
    {
        var values = request.Query
            .Where(q => q.Key == key || q.Key == key + "[]" ||
                        (q.Key.StartsWith(key + "[") && q.Key.EndsWith(']')))
            .SelectMany(q => q.Value)
            .Select(v => string.IsNullOrEmpty(v) ? null : v)
            .ToList();
        return values.Count == 0 && !request.Query.Keys.Any(k => k == key || k.StartsWith(key + "["))
            ? null
            : values;
    }

    public static bool Has(JsonElement? body, string key)
        => body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(key, out _);

    /// A scalar field as Laravel reads it: TrimStrings, then ConvertEmptyStringsToNull.
    /// Null for absent fields, arrays and objects.
    public static string? Text(JsonElement? body, string key)
    {
        if (!Has(body, key))
            return null;
        var value = body!.Value.GetProperty(key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object)
            return null;
        var text = PhpString(value).Trim();
        return text.Length == 0 ? null : text;
    }

    /// What `required` rejects after TrimStrings and ConvertEmptyStringsToNull.
    public static bool IsEmpty(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array or JsonValueKind.Object => !Entries(value).Any(),
        _ => false,
    };

    /// Laravel's `boolean` rule: true, false, 1, 0, "1", "0". Null when it fails.
    public static bool? Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.GetRawText() is "1" or "0" => value.GetRawText() == "1",
        JsonValueKind.String when value.GetString() is "1" or "0" => value.GetString() == "1",
        _ => null,
    };

    /// orderBy($column): the entity property mapped to that snake_case column. Null for a
    /// column the table does not have, which upstream sends to SQL and answers 500.
    public static IOrderedQueryable<T>? OrderByColumn<T>(IQueryable<T> query, DbContext db, string? column, bool descending)
        where T : class
    {
        var property = db.Model.FindEntityType(typeof(T))?.GetProperties().FirstOrDefault(p => p.GetColumnName() == column);
        if (property is null)
            return null;
        return descending
            ? query.OrderByDescending(e => EF.Property<object>(e, property.Name))
            : query.OrderBy(e => EF.Property<object>(e, property.Name));
    }

    /// The string Eloquent writes to a text column for a decoded JSON value.
    public static string PhpString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => "1",
        JsonValueKind.False => "",
        JsonValueKind.Number => value.TryGetInt64(out var i)
            ? i.ToString(CultureInfo.InvariantCulture)
            : value.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        // Upstream fails on these (null into a NOT NULL column, "Array to string
        // conversion"); stored as empty / raw JSON instead of answering 500.
        JsonValueKind.Null => "",
        _ => value.GetRawText(),
    };

    /// The keys PHP's array_keys() yields for a decoded JSON object or list.
    public static IEnumerable<(string Key, JsonElement Value)> Entries(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Select(p => (p.Name, p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Select((v, i) => (i.ToString(CultureInfo.InvariantCulture), v)),
        _ => [],
    };
}
