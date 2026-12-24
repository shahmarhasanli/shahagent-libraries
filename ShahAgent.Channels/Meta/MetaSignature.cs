using System.Security.Cryptography;
using System.Text;

namespace ShahAgent.Channels;

/// <summary>How Meta proves that a webhook call is from Meta: a hash of the body that only it and the app can make.</summary>
internal static class MetaSignature
{
    public const string Header = "X-Hub-Signature-256";

    private const string Prefix = "sha256=";

    public static bool IsValid(ReadOnlySpan<byte> body, string? signature, string appSecret)
    {
        Span<byte> given = stackalloc byte[SHA256.HashSizeInBytes];
        return signature is not null
            && signature.Length == Prefix.Length + (2 * SHA256.HashSizeInBytes)
            && signature.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            && Convert.FromHexString(signature.AsSpan(Prefix.Length), given, out _, out _) == System.Buffers.OperationStatus.Done
            && CryptographicOperations.FixedTimeEquals(given, HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body));
    }
}
