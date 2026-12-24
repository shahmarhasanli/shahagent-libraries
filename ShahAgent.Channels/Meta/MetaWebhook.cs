using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>What the webhooks of WhatsApp, Messenger and Instagram have in common.</summary>
internal static partial class MetaWebhook
{
    public const string ProofHeader = "X-Hub-Signature-256";

    private const string ProofPrefix = "sha256=";

    /// <exception cref="ArgumentException">Something is missing or can't be right.</exception>
    public static void CheckOptions(Func<CancellationToken, ValueTask<string>> accessToken, string appSecret, string verifyToken, string version, Uri url)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        if (string.IsNullOrWhiteSpace(appSecret) || string.IsNullOrWhiteSpace(verifyToken))
        {
            throw new ArgumentException("The app secret and the verify token are needed.");
        }

        if (!VersionPattern().IsMatch(version ?? string.Empty))
        {
            throw new ArgumentException("The API version looks like v27.0.");
        }

        if (url is not { IsAbsoluteUri: true } || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
        {
            throw new ArgumentException("The address of the API must start with https.");
        }
    }

    public static string? AnswerVerification(string expectedToken, string? mode, string? verifyToken, string? challenge)
        => mode == "subscribe" && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(verifyToken ?? string.Empty), Encoding.UTF8.GetBytes(expectedToken))
                ? challenge
                : null;

    /// <summary>Checks the signature, a hash of the body that only Meta and the app can make, and reads the JSON.</summary>
    /// <param name="objectName">What the call must be about, for example <c>page</c>.</param>
    public static JsonElement Open(ReadOnlyMemory<byte> body, string? proof, string appSecret, string objectName)
    {
        if (!IsSigned(body.Span, proof, appSecret))
        {
            throw new ChannelException(ChannelFailure.NotFromPlatform, "The webhook call is not signed with the secret of this app.");
        }

        return Json.TryParse(body) is { } call && call.Text("object") == objectName
            ? call
            : throw new ChannelException(ChannelFailure.InvalidPayload, $"The webhook call is not about \"{objectName}\".");
    }

    private static bool IsSigned(ReadOnlySpan<byte> body, string? signature, string appSecret)
    {
        Span<byte> given = stackalloc byte[SHA256.HashSizeInBytes];
        return signature is not null
            && signature.Length == ProofPrefix.Length + (2 * SHA256.HashSizeInBytes)
            && signature.StartsWith(ProofPrefix, StringComparison.OrdinalIgnoreCase)
            && Convert.FromHexString(signature.AsSpan(ProofPrefix.Length), given, out _, out _) == OperationStatus.Done
            && CryptographicOperations.FixedTimeEquals(given, HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body));
    }

    [GeneratedRegex(@"^v[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
