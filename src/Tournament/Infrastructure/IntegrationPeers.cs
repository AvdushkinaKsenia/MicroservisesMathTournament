using System.Security.Cryptography;
using MathTournament.TournamentService.Api;

namespace MathTournament.TournamentService.Infrastructure;

internal sealed record IntegrationPeer(string Destination, string Producer, Uri Endpoint,
    string OutgoingToken, byte[]? ReplyTokenHash, Uri? FixtureEndpoint)
{
    internal bool Accepts(string producer, string authorization)
    {
        if (ReplyTokenHash is null || producer != Producer ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            authorization.Length is < 39 or > 263)
            return false;

        return CryptographicOperations.FixedTimeEquals(ReplyTokenHash, TournamentIdentity.Hash(authorization[7..]));
    }
}

internal sealed class IntegrationPeers
{
    internal const string Scores = "scores";
    internal const string Forms = "forms";
    internal const string Results = "results";
    internal const string Simulator = "simulator";

    private readonly Dictionary<string, IntegrationPeer> peers = new(StringComparer.Ordinal);

    public IntegrationPeers(IConfiguration configuration)
    {
        var section = configuration.GetSection("TournamentIntegration:Peers");
        Add(Scores, requiresReply: true);
        Add(Forms, requiresReply: true);
        Add(Results, requiresReply: false);
        if (peers.TryGetValue(Forms, out var forms) && forms.Producer == Simulator)
        {
            if (!configuration.GetValue<bool>("Demo:Enabled"))
                throw new InvalidOperationException("The Simulator integration requires Demo mode.");
            peers.Add(Simulator, forms);
        }

        var replyCredentials = peers.Values.DistinctBy(peer => peer.Destination)
            .Where(peer => peer.ReplyTokenHash is not null)
            .Select(peer => Convert.ToHexString(peer.ReplyTokenHash!)).ToArray();
        if (replyCredentials.Distinct(StringComparer.Ordinal).Count() != replyCredentials.Length)
            throw new InvalidOperationException("Integration participants need distinct reply tokens.");

        void Add(string destination, bool requiresReply)
        {
            var peer = section.GetSection(destination);
            if (!peer.Exists()) return;
            var outgoing = peer["OutgoingToken"];
            var reply = peer["ReplyToken"];
            var producer = peer["Producer"] ?? destination;
            var acceptsReplies = requiresReply || reply is not null;
            var endpoint = ReadEndpoint(peer["Endpoint"]);
            var fixtureAddress = peer["FixtureEndpoint"];
            var fixtureEndpoint = ReadEndpoint(fixtureAddress);
            if (endpoint is null || !Domain.Rules.Id(producer) ||
                !ValidToken(outgoing) || acceptsReplies && !ValidToken(reply) ||
                fixtureAddress is not null && (fixtureEndpoint is null || destination != Forms || producer != Simulator))
                throw new InvalidOperationException($"Invalid Tournament integration configuration for {destination}.");

            peers.Add(destination, new IntegrationPeer(destination, producer, endpoint,
                outgoing!, acceptsReplies ? TournamentIdentity.Hash(reply!) : null, fixtureEndpoint));
        }
    }

    internal IntegrationPeer? Find(string destination) => peers.GetValueOrDefault(destination);
    internal IEnumerable<string> Destinations => peers.Keys;

    private static Uri? ReadEndpoint(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var endpoint) &&
        (endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) &&
        endpoint.UserInfo.Length == 0 ? endpoint : null;

    private static bool ValidToken(string? token) =>
        token is { Length: >= 32 and <= 256 } && !token.Any(char.IsWhiteSpace);
}