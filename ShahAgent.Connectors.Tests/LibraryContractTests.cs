using Xunit;

namespace ShahAgent.Connectors.Tests;

public sealed class LibraryContractTests
{
    private static readonly string[] ForbiddenReferences =
        ["ShahAgent", "Microsoft.EntityFrameworkCore", "Microsoft.SemanticKernel", "Microsoft.AspNetCore", "Qdrant"];

    [Fact]
    public void Library_DoesNotReferenceTheAppOrItsFrameworks()
        => Assert.DoesNotContain(
            typeof(OpenApiConnector).Assembly.GetReferencedAssemblies().Select(name => name.Name!),
            name => name != "ShahAgent.Agents"
                && ForbiddenReferences.Any(forbidden => name == forbidden || name.StartsWith(forbidden + ".", StringComparison.Ordinal)));
}
