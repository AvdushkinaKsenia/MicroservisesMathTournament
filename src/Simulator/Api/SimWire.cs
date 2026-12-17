using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathTournament.Contracts;

namespace MathTournament.Simulation;

internal sealed class SimRejection(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
}

internal static class SimWire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    internal static bool Key(string? value) => value is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal static void Require(bool condition, string code, int status = 400)
    {
        if (!condition)
            throw new SimRejection(status, code);
    }

    internal static void Authorize(HttpRequest request, string token) =>
        Require(CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes("Bearer " + token),
            Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString())), "tournament_credentials_required", 401);

    internal static async Task<T> ReadAsync<T>(HttpRequest request, CancellationToken ct)
    {
        Require(request.HasJsonContentType(), "json_required", 415);
        using var doc = await JsonDocument.ParseAsync(request.Body,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, ct);
        return doc.RootElement.Deserialize<T>(Json) ?? throw new JsonException();
    }

    internal static T Body<T>(EventEnvelope<JsonElement> item) =>
        item.Data.Deserialize<T>(Json) ?? throw new JsonException();

    internal static bool Set(IEnumerable<string> a, IEnumerable<string> b) => a.ToHashSet(StringComparer.Ordinal).SetEquals(b);

    internal static bool Keys(IReadOnlyList<string>? keys, int min, int max) =>
        keys is not null && keys.Count >= min && keys.Count <= max && keys.All(Key) &&
        keys.Distinct(StringComparer.Ordinal).Count() == keys.Count;
}
