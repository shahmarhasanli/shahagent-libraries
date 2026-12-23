namespace ShahAgent.Connectors;

/// <summary>How to reach an API.</summary>
public sealed record ApiConnection
{
    /// <summary>
    /// Where requests, and the credential, are sent. Leave it out to use the address in the specification; set it when the
    /// specification comes from someone else.
    /// </summary>
    public string? BaseUrl { get; init; }

    /// <summary>Called for every request, so a changed key is used at once. Neither the model nor a trace sees it.</summary>
    public Func<CancellationToken, ValueTask<ApiCredential?>>? Credential { get; init; }

    /// <summary>Sent with every request. Use <see cref="Credential"/> for secrets.</summary>
    public IReadOnlyList<ApiToolConnectionHeader> Headers { get; init; } = [];

    /// <summary>See <see cref="OutboundUrlPolicy"/>. Needed only for an API inside your own network.</summary>
    public IReadOnlyList<string> InternalHosts { get; init; } = [];

    /// <summary>Optional name shared by the tools of this API, for rules and for choosing among many tools.</summary>
    public string? Group { get; init; }

    /// <summary>For the whole answer, not only its start.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A longer answer is cut.</summary>
    public int MaxResponseBytes { get; init; } = 262_144;
}
