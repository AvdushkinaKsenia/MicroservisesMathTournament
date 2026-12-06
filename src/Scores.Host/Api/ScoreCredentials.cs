using System.Security.Cryptography;
using System.Text;

namespace Scores.Host;

internal static class ScoreCredentials
{
    internal static string? Producer(HttpRequest request, ScoresOptions options)
    {
        foreach (var (producer, secret) in options.ProducerTokens)
            if (Matches(request, secret))
                return producer;
        return null;
    }

    internal static void RequireOperator(HttpRequest request, ScoresOptions options)
    {
        if (!Matches(request, options.OperatorToken))
            throw new ScoreRequestException(403, "operator_required");
    }

    internal static bool Matches(HttpRequest request, string token) =>
        request.Headers.Authorization.Count == 1 &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString()),
            Encoding.UTF8.GetBytes("Bearer " + token));
}
