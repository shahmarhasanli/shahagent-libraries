using System.Text.Json;

namespace ShahAgent.Agents.Tests;

/// <summary>Inputs whose stored form must never change: saved approvals are compared by these hashes.</summary>
internal static class StoredFormatCases
{
    private enum Size
    {
        Large,
    }

    public static IEnumerable<(string Name, Dictionary<string, object?> Arguments)> Arguments()
    {
        yield return ("empty", []);
        yield return ("text", new() { ["orderId"] = "42" });
        yield return ("letters", new() { ["note"] = "Əlaqə: İş günü \"çərşənbə\" & <b>şöbə</b> + 😀\n'x'" });
        yield return ("names", new() { ["Zeta"] = "z", [" padded "] = " kept ", ["alpha"] = "a", [" "] = "dropped", ["İd"] = "i" });
        yield return ("numbers", new() { ["int"] = 7, ["long"] = -9_000_000_000L, ["double"] = 0.1, ["big"] = 1e21, ["decimal"] = 12.50m, ["float"] = 1.5f });
        yield return ("flags", new() { ["yes"] = true, ["no"] = false });
        yield return ("nothing", new() { ["null"] = null, ["empty"] = "", ["token"] = CancellationToken.None });
        yield return ("dates", new()
        {
            ["utc"] = new DateTime(2026, 3, 1, 9, 30, 0, DateTimeKind.Utc),
            ["offset"] = new DateTimeOffset(2026, 3, 1, 9, 30, 0, TimeSpan.FromHours(4)),
            ["day"] = new DateOnly(2026, 3, 1),
            ["span"] = TimeSpan.FromMinutes(90),
        });
        yield return ("ids", new() { ["id"] = Guid.Parse("0F8FAD5B-D9CB-469F-A165-70867728950E"), ["char"] = 'x', ["enum"] = Size.Large });
        yield return ("json", new()
        {
            ["text"] = Json("\"şəkər\""),
            ["number"] = Json("12.50"),
            ["flag"] = Json("true"),
            ["null"] = Json("null"),
            ["undefined"] = default(JsonElement),
            ["object"] = Json("{ \"b\": 1,  \"a\": [ 1, 2 ] }"),
        });
        yield return ("objects", new() { ["list"] = new[] { "a", "ə" }, ["map"] = new Dictionary<string, object?> { ["Key"] = 1, ["none"] = null }, ["anonymous"] = new { Sku = "A", Count = 2 } });
    }

    public static IEnumerable<(string Name, string Json)> Errors()
    {
        yield return ("short", AiToolError.Serialize(AiToolErrorCategory.Validation, "Bad id"));
        yield return ("full", AiToolError.Serialize(
            AiToolErrorCategory.Transient, "Provider \"X\" <down> & müvəqqəti", isRetryable: true, customerMessage: "Bir az sonra yoxlayın", reasonCode: "x.down",
            extra: new Dictionary<string, object?> { ["created"] = false, ["message"] = "can't overwrite", ["Amount"] = 12.50m, ["items"] = new[] { new { Sku = "A" } } }));
        foreach (var status in new[] { 400, 401, 402, 403, 404, 408, 409, 422, 429, 500, 503 })
        {
            yield return ($"status {status}", AiToolError.CategorizeStatus(status).ToString());
        }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
}
