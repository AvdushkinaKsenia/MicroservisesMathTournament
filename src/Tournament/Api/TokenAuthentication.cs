using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace MathTournament.TournamentService.Api;

internal sealed class TournamentIdentity
{
    internal const string Organizer = "Organizer";
    internal const string Captain = "Captain";
    internal const string Operator = "Operator";
    internal string Id { get; }
    internal string Role { get; }
    internal byte[] TokenHash { get; }

    private TournamentIdentity(string id, string role, string token) =>
        (Id, Role, TokenHash) = (id, role, Hash(token));

    internal static TournamentIdentity[] Read(IConfiguration configuration)
    {
        var identities = configuration.GetSection("TournamentAuth:Actors").GetChildren()
            .Select(section => Create(section.Key, section["Role"], section["Token"])).ToArray();
        if (!identities.Any(identity => identity.Role == Organizer) ||
            identities.DistinctBy(identity => Convert.ToHexString(identity.TokenHash)).Count() != identities.Length ||
            identities.DistinctBy(identity => identity.Id).Count() != identities.Length)
            throw new InvalidOperationException("Configure at least one organizer and unique actor IDs and tokens.");
        return identities;
    }

    internal static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static TournamentIdentity Create(string id, string? role, string? token)
    {
        if (!Domain.Rules.Id(id) || role is not (Organizer or Captain or Operator) ||
            token is not { Length: >= 32 and <= 256 } || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("TournamentAuth actors need an ID, a supported role and a token of 32–256 characters.");
        return new TournamentIdentity(id, role, token);
    }
}

internal sealed class TokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    TournamentIdentity[] identities)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string Name = "TournamentBearer";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.Length == 0)
            return Task.FromResult(AuthenticateResult.NoResult());
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            authorization.Length is < 39 or > 263)
            return Task.FromResult(AuthenticateResult.Fail("Invalid bearer token."));

        var hash = TournamentIdentity.Hash(authorization[7..]);
        var actor = identities.SingleOrDefault(identity =>
            CryptographicOperations.FixedTimeEquals(identity.TokenHash, hash));
        if (actor is null)
            return Task.FromResult(AuthenticateResult.Fail("Invalid bearer token."));

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, actor.Id), new Claim(ClaimTypes.Role, actor.Role)], Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
    }
}