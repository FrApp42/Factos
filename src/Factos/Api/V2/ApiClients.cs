using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Factos.Api.Auth;
using Factos.Data;
using Factos.Data.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Factos.Api.V2;

/// Factos-only /api/v2 clients (OAuth 2 client_credentials, RFC 6749 §4.4). Access tokens
/// are short-lived and opaque (Data Protection, nothing stored): every request reloads the
/// client, so revoking it, rotating its secret or narrowing its scopes takes effect at once.
public static class ApiClients
{
    public const string Scheme = "FactosApiClient";

    /// Claim carrying the company the client is bound to (CompanyContext reads it instead of the header).
    public const string CompanyClaim = "factos_client_company";

    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);

    /// Claim carrying the client's row id (audit log, idempotency keys).
    public const string ClientClaim = "factos_client_id";

    /// The only abilities a client may hold: reads, then the writes /api/v2 implements.
    public static readonly string[] ReadScopes =
    [
        "view-customer", "view-item", "view-invoice", "view-estimate", "view-payment", "view-custom-field",
        "view-supplier", "view-bill", "view-supplier-payment", "view-supplier-credit", "view-supplier-refund",
        "view-expense", "view-recurring-invoice", "view-tax-type",
    ];

    public static readonly string[] WriteScopes =
        [
            "create-customer", "edit-customer", "delete-customer", "create-item", "edit-item", "delete-item",
            "create-expense", "edit-expense", "delete-expense", "create-payment", "edit-payment", "delete-payment",
            "create-invoice", "edit-invoice", "delete-invoice", "create-estimate", "edit-estimate", "delete-estimate",
            "send-invoice", "send-estimate", "send-payment",
            "create-recurring-invoice", "edit-recurring-invoice", "delete-recurring-invoice",
            "create-supplier", "edit-supplier", "delete-supplier", "create-bill", "edit-bill", "delete-bill",
            "create-supplier-payment", "edit-supplier-payment", "delete-supplier-payment",
            "create-supplier-credit", "edit-supplier-credit", "delete-supplier-credit",
            "create-supplier-refund", "delete-supplier-refund",
        ];

    public static readonly string[] Scopes = [.. ReadScopes, .. WriteScopes];

    private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// A new client; the plaintext secret is returned once and never stored.
    public static (ApiClient Client, string Secret) Create(int companyId, int userId, string name, IEnumerable<string> scopes, DateTime? expiresAt)
    {
        var granted = scopes.Where(Scopes.Contains).Distinct().ToArray();
        if (granted.Length == 0)
            throw new ArgumentException("At least one scope is required.", nameof(scopes));
        var secret = RandomNumberGenerator.GetString(Alphabet, 48);
        var now = Timestamp.Now();
        return (new ApiClient
        {
            CompanyId = companyId, UserId = userId, Name = name.Trim(),
            ClientId = "fac_" + RandomNumberGenerator.GetString(Alphabet, 24),
            SecretHash = PersonalAccessToken.Hash(secret),
            Scopes = string.Join(' ', granted), ExpiresAt = expiresAt, CreatedAt = now, UpdatedAt = now,
        }, secret);
    }

    /// Rotating the secret also invalidates every access token issued with the old one.
    public static string RotateSecret(ApiClient client)
    {
        var secret = RandomNumberGenerator.GetString(Alphabet, 48);
        client.SecretHash = PersonalAccessToken.Hash(secret);
        client.UpdatedAt = Timestamp.Now();
        return secret;
    }

    public static bool Usable(ApiClient client)
        => client.RevokedAt is null && (client.ExpiresAt is not { } e || e > DateTime.UtcNow);

    public static bool SecretMatches(ApiClient? client, string secret)
    {
        // Hash even for an unknown client: same work either way.
        var hash = Encoding.ASCII.GetBytes(PersonalAccessToken.Hash(secret));
        return client is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(client.SecretHash), hash);
    }

    public static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider)
        => provider.CreateProtector("Factos.ApiV2.AccessToken").ToTimeLimitedDataProtector();

    /// "{client row id} {secret stamp} {scopes…}": the stamp ties the token to the current secret.
    public static string IssueToken(IDataProtectionProvider provider, ApiClient client, IEnumerable<string> scopes)
        => Protector(provider).Protect($"{client.Id} {Stamp(client)} {string.Join(' ', scopes)}", TokenLifetime);

    private static string Stamp(ApiClient client) => client.SecretHash[..16];

    public static string[] ScopeList(string scopes) => scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// Bearer access token of an /api/v2 client. Sanctum tokens are not accepted here, and
    /// these tokens are not accepted by /api/v1 (different scheme, unknown to its handler).
    public class Handler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
        ApplicationDbContext db, IDataProtectionProvider protection)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return AuthenticateResult.NoResult();

            string payload;
            try { payload = Protector(protection).Unprotect(header["Bearer ".Length..].Trim()); }
            catch (CryptographicException) { return AuthenticateResult.Fail("Invalid token."); }

            var parts = payload.Split(' ');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var id))
                return AuthenticateResult.Fail("Invalid token.");
            var client = await db.ApiClients.SingleOrDefaultAsync(c => c.Id == id);
            if (client is null || !Usable(client) || Stamp(client) != parts[1])
                return AuthenticateResult.Fail("Invalid token.");
            // The user may have left the company since the client was created.
            if (!await db.UserCompanies.AnyAsync(uc => uc.UserId == client.UserId && uc.CompanyId == client.CompanyId))
                return AuthenticateResult.Fail("Invalid token.");

            client.LastUsedAt = Timestamp.Now();
            await db.SaveChangesAsync();

            // Scopes narrowed since the token was issued apply immediately.
            var current = ScopeList(client.Scopes);
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, client.UserId.ToString()),
                new Claim(CompanyClaim, client.CompanyId.ToString()),
                new Claim(ClientClaim, client.Id.ToString()),
                .. parts[2..].Where(current.Contains).Select(s => new Claim(SanctumTokenHandler.AbilityClaim, s)),
            ], ApiClients.Scheme);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), ApiClients.Scheme));
        }

        protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
            await Response.WriteAsJsonAsync(new { message = LaravelResponse.Unauthenticated });
        }
    }
}
