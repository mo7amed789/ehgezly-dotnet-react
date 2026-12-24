namespace EhGezly.Api.Services;

/// <summary>CSV cell escaping for admin exports.</summary>
public static class CsvExport
{
    /// <summary>
    /// RFC 4180 quoting plus spreadsheet formula-injection guard: a text field
    /// whose first non-space character is one of = + - @ (or a leading tab/CR)
    /// is prefixed with a single quote so Excel/Sheets render it as text,
    /// never as a formula. Numeric cells are formatted separately by callers
    /// and never pass through here.
    /// </summary>
    public static string TextField(string? value)
    {
        var field = value ?? "";
        var trimmed = field.TrimStart(' ', '\t');
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\r' or '\n')
            field = "'" + field;
        if (field.Contains(',') || field.Contains('"') ||
            field.Contains('\n') || field.Contains('\r'))
            field = "\"" + field.Replace("\"", "\"\"") + "\"";
        return field;
    }
}
