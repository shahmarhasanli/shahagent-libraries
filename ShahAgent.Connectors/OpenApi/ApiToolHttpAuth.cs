using System.Net.Http.Headers;
using System.Text;

namespace ShahAgent.Connectors;

public static class ApiToolHttpAuth
{
    public static void Apply(HttpRequestMessage request, string authType, string? headerName, string? authValue)
    {
        var normalizedAuthType = ApiToolAuthTypes.Normalize(authType);
        if (!ApiToolAuthTypes.RequiresStoredCredential(normalizedAuthType)
            || string.IsNullOrWhiteSpace(authValue))
        {
            return;
        }

        var trimmedValue = authValue.Trim();

        switch (normalizedAuthType)
        {
            case ApiToolAuthTypes.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedValue);
                break;

            case ApiToolAuthTypes.Basic:
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmedValue)));
                break;

            case ApiToolAuthTypes.ApiKey:
                var resolvedHeaderName = string.IsNullOrWhiteSpace(headerName)
                    ? "X-Api-Key"
                    : headerName.Trim();
                request.Headers.TryAddWithoutValidation(resolvedHeaderName, trimmedValue);
                break;
        }
    }

    public static Uri AppendQueryApiKey(Uri requestUri, string? keyName, string? keyValue)
    {
        if (string.IsNullOrWhiteSpace(keyName) || string.IsNullOrWhiteSpace(keyValue))
        {
            return requestUri;
        }

        var pair = $"{Uri.EscapeDataString(keyName.Trim())}={Uri.EscapeDataString(keyValue.Trim())}";
        var builder = new UriBuilder(requestUri);
        var existing = builder.Query.TrimStart('?');
        builder.Query = string.IsNullOrEmpty(existing) ? pair : $"{existing}&{pair}";
        return builder.Uri;
    }
}
