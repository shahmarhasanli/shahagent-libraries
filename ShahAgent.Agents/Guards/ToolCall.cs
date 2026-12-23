using System.Globalization;

namespace ShahAgent.Agents;

/// <summary>One call the model asked for, as the rules see it.</summary>
/// <param name="ToolId">Your id for the tool, or null when the call can't be tied to a known tool.</param>
/// <param name="Name">Name of the function the model called.</param>
/// <param name="Group">Optional group of tools the function belongs to.</param>
/// <param name="IsWrite">The tool can change something.</param>
/// <param name="Arguments">What the model sent. Never trust it: anything in a message or document can influence it.</param>
public sealed record ToolCall(
    string? ToolId,
    string Name,
    string? Group,
    bool IsWrite,
    IReadOnlyDictionary<string, object?> Arguments)
{
    private readonly List<string> _notes = [];

    /// <summary>Who the run acts for and anything else your rules need. Set it from server-side data, never from the model.</summary>
    public object? Context { get; init; }

    /// <summary>Set only when a person approved exactly this call and the server repeats it.</summary>
    public AiApprovedToolCall? Approval { get; init; }

    /// <summary>What rules want in the log about a call they let through.</summary>
    public IReadOnlyList<string> Notes => _notes;

    public void AddNote(string note) => _notes.Add(note);

    /// <summary>The argument as text, whatever the casing of its name. False when it is missing or empty.</summary>
    public bool TryGetArgument(string name, out string? value)
    {
        foreach (var (key, argument) in Arguments)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = Convert.ToString(argument, CultureInfo.InvariantCulture)?.Trim();
                return !string.IsNullOrEmpty(value);
            }
        }

        value = null;
        return false;
    }
}
