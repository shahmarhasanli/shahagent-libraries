namespace ShahAgent.Connectors;

/// <summary>Something given to the library is not usable: a specification, an address, a path or an argument.</summary>
/// <param name="field">What is wrong, for example <c>specContent</c>, <c>baseUrl</c> or the name of an argument.</param>
/// <param name="message">Never contains a credential.</param>
public sealed class ConnectorException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}
