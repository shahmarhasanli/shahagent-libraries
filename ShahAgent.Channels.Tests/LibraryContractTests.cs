using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class LibraryContractTests
{
    /// <summary>An app that only sends messages should not install anything else.</summary>
    [Fact]
    public void Library_NeedsOnlyDotNet()
        => Assert.All(
            typeof(IChannel).Assembly.GetReferencedAssemblies(),
            name => Assert.StartsWith("System.", name.Name, StringComparison.Ordinal));
}
