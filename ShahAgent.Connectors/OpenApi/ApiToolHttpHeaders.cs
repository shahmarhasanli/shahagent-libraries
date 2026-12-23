namespace ShahAgent.Connectors;

public static class ApiToolHttpHeaders
{
    /// <summary>Sets the headers of the connection; a header the tool sets itself wins.</summary>
    public static void Apply(
        HttpRequestMessage request,
        IReadOnlyList<ApiToolConnectionHeader> defaultHeaders,
        IReadOnlyList<(string Name, string Value)>? toolHeaders = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var overriddenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (toolHeaders is not null)
        {
            foreach (var (name, value) in toolHeaders)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                overriddenNames.Add(name.Trim());
            }
        }

        foreach (var header in defaultHeaders)
        {
            if (overriddenNames.Contains(header.Name))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(header.Name, header.Value);
        }

        if (toolHeaders is null)
        {
            return;
        }

        foreach (var (name, value) in toolHeaders)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var trimmedName = name.Trim();
            request.Headers.Remove(trimmedName);
            request.Headers.TryAddWithoutValidation(trimmedName, value.Trim());
        }
    }
}
