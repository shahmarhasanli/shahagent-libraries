using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class LibraryContractTests
{
    private static readonly string[] ForbiddenReferences =
        ["ShahAgent", "Microsoft.EntityFrameworkCore", "Microsoft.SemanticKernel", "Microsoft.AspNetCore", "Qdrant"];

    [Fact]
    public void Library_DoesNotReferenceTheAppOrItsFrameworks()
        => Assert.DoesNotContain(
            typeof(AiToolError).Assembly.GetReferencedAssemblies().Select(name => name.Name!),
            name => ForbiddenReferences.Any(forbidden => name == forbidden || name.StartsWith(forbidden + ".", StringComparison.Ordinal)));

    /// <summary>
    /// The file was recorded before this code became a library. A difference here means approvals that are already saved
    /// would no longer match their call, or the model would see another error format. Fix the code, not the file.
    /// </summary>
    [Fact]
    public void StoredArgumentsHashesAndErrors_KeepTheirFormat()
    {
        var actual = StoredFormatCases.Arguments()
            .Select(item => $"arguments {item.Name}: {AiToolCallArguments.ToJson(AiToolCallArguments.Normalize(item.Arguments))} {AiToolCallArguments.Hash(item.Arguments)}")
            .Concat(StoredFormatCases.Errors().Select(item => $"error {item.Name}: {item.Json}"));

        Assert.Equal(File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "StoredFormats.txt")), actual);
    }
}
