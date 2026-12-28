using System.Collections.Frozen;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace OdooInvoiceIntake.Functions.Security;

/// <summary>The app roles, as defined on the API's app registration.</summary>
public static class Roles
{
    public const string Member = "Member";
    public const string Admin = "Admin";
}

/// <summary>What each HTTP function requires. A function that is not listed is refused.</summary>
public static class AccessPolicy
{
    /// <summary>No sign-in: only the health probe.</summary>
    public const string Anonymous = "";

    public static readonly FrozenDictionary<string, string> Required = new Dictionary<string, string>
    {
        ["Health"] = Anonymous,
        ["Me"] = Roles.Member,
        ["UploadInvoice"] = Roles.Member,
        ["ListInvoices"] = Roles.Member,
        ["GetInvoice"] = Roles.Member,
        ["GetInvoiceFile"] = Roles.Member,
        ["RenameInvoice"] = Roles.Member,
        ["InvoiceBatch"] = Roles.Member,
        ["LibraryCounts"] = Roles.Member,
        ["ListFolders"] = Roles.Member,
        ["CreateFolder"] = Roles.Member,
        ["UpdateFolder"] = Roles.Member,
        ["CorrectInvoice"] = Roles.Member,
        ["Dashboard"] = Roles.Member,
        ["DeleteFolder"] = Roles.Admin,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>An Admin may do everything a Member may.</summary>
    public static bool Allows(string required, IReadOnlyCollection<string> roles) =>
        required == Anonymous
        || roles.Contains(Roles.Admin)
        || (required == Roles.Member && roles.Contains(Roles.Member));
}

public enum AuthMode
{
    /// <summary>Access tokens from the Entra External ID tenant.</summary>
    Entra,

    /// <summary>
    /// A fixed local user, for running on this machine without a tenant. Refused at start-up
    /// whenever the app runs in Azure.
    /// </summary>
    Development,
}

/// <summary>
/// Sign-in settings. <see cref="Authority"/> is the tenant's authority, such as
/// <c>https://contoso.ciamlogin.com/{tenant id}/v2.0</c>; <see cref="Audience"/> is the API's
/// application (client) id. Both come from configuration; nothing here is secret.
/// </summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    public AuthMode Mode { get; set; } = AuthMode.Entra;

    public Uri? Authority { get; set; }

    public string? Audience { get; set; }

    /// <summary>The scope the site asks for; tokens without it are refused.</summary>
    public string Scope { get; set; } = "access";

    public string DevelopmentUser { get; set; } = "Utilizador local";

    public string DevelopmentRole { get; set; } = Roles.Admin;
}

public sealed class AuthOptionsValidator(Func<string, string?> environment) : IValidateOptions<AuthOptions>
{
    // Set by the platform on every Azure Functions instance.
    private static readonly string[] AzureMarkers = ["WEBSITE_SITE_NAME", "WEBSITE_INSTANCE_ID", "CONTAINER_NAME"];

    public AuthOptionsValidator()
        : this(Environment.GetEnvironmentVariable)
    {
    }

    public static bool RunningInAzure => InAzure(Environment.GetEnvironmentVariable);

    public static bool InAzure(Func<string, string?> environment) =>
        AzureMarkers.Any(name => !string.IsNullOrEmpty(environment(name)));

    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        if (options.Mode == AuthMode.Development)
        {
            return InAzure(environment)
                ? ValidateOptionsResult.Fail("Auth:Mode=Development is refused in Azure; use Entra.")
                : ValidateOptionsResult.Success;
        }

        if (options.Authority is not { IsAbsoluteUri: true, Scheme: "https" })
        {
            return ValidateOptionsResult.Fail("Auth:Authority must be the tenant's https authority.");
        }

        return string.IsNullOrWhiteSpace(options.Audience)
            ? ValidateOptionsResult.Fail("Auth:Audience must be the API's application (client) id.")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>Who is calling, once the token is accepted.</summary>
public sealed record Caller(string Id, string Name, IReadOnlyCollection<string> Roles)
{
    public const string ItemKey = "invoiceintake.caller";
}

/// <summary>Validates access tokens: signature, issuer and lifetime from the tenant's metadata, audience and scope.</summary>
public interface ITokenValidator
{
    Task<Caller?> ValidateAsync(string token, CancellationToken cancellationToken);
}

public sealed partial class EntraTokenValidator : ITokenValidator
{
    private readonly AuthOptions _options;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _metadata;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };
    private readonly ILogger<EntraTokenValidator> _logger;

    public EntraTokenValidator(IOptions<AuthOptions> options, ILogger<EntraTokenValidator> logger)
        : this(options.Value, Metadata(options.Value), logger)
    {
    }

    public EntraTokenValidator(AuthOptions options, IConfigurationManager<OpenIdConnectConfiguration> metadata, ILogger<EntraTokenValidator> logger)
    {
        _options = options;
        _metadata = metadata;
        _logger = logger;
    }

    public async Task<Caller?> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        var configuration = await _metadata.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = configuration.Issuer,
            ValidAudiences = [_options.Audience, $"api://{_options.Audience}"],
            IssuerSigningKeys = configuration.SigningKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        };
        var result = await _handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
        if (!result.IsValid)
        {
            var reason = result.Exception is { } error ? error.GetType().Name : "invalid";
            LogRefused(reason);

            return null;
        }

        var claims = result.ClaimsIdentity;
        var scopes = (claims.FindFirst("scp")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains(_options.Scope, StringComparer.Ordinal))
        {
            LogRefused("scope");
            return null;
        }

        var id = claims.FindFirst("oid")?.Value ?? claims.FindFirst("sub")?.Value ?? "";
        var name = claims.FindFirst("name")?.Value ?? claims.FindFirst("preferred_username")?.Value ?? id;
        var roles = claims.FindAll("roles").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        return new Caller(id, name, roles);
    }

    private static ConfigurationManager<OpenIdConnectConfiguration> Metadata(AuthOptions options) =>
        new(
            $"{options.Authority!.AbsoluteUri.TrimEnd('/')}/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true });

    [LoggerMessage(Level = LogLevel.Information, Message = "Access token refused ({Reason})")]
    private partial void LogRefused(string reason);
}

/// <summary>
/// Checks every HTTP call before its function runs: a valid token, and the role the function
/// requires (<see cref="AccessPolicy"/>). Queue functions are not HTTP and pass through.
/// </summary>
public sealed class AuthMiddleware(IOptions<AuthOptions> options, IServiceProvider services) : IFunctionsWorkerMiddleware
{
    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        if (context.GetHttpContext() is not { } http)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Browsers ask before cross-origin calls; the platform's CORS answers those.
        if (HttpMethods.IsOptions(http.Request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!AccessPolicy.Required.TryGetValue(context.FunctionDefinition.Name, out var required))
        {
            await RefuseAsync(http, StatusCodes.Status403Forbidden, "forbidden").ConfigureAwait(false);
            return;
        }

        if (required != AccessPolicy.Anonymous)
        {
            var caller = await CallerAsync(http, context.CancellationToken).ConfigureAwait(false);
            if (caller is null)
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                await RefuseAsync(http, StatusCodes.Status401Unauthorized, "unauthorized").ConfigureAwait(false);
                return;
            }

            if (!AccessPolicy.Allows(required, caller.Roles))
            {
                await RefuseAsync(http, StatusCodes.Status403Forbidden, "forbidden").ConfigureAwait(false);
                return;
            }

            http.Items[Caller.ItemKey] = caller;
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("name", caller.Name), new Claim("oid", caller.Id), .. caller.Roles.Select(r => new Claim("roles", r))],
                "Bearer",
                "name",
                "roles"));
        }

        await next(context).ConfigureAwait(false);
    }

    private async Task<Caller?> CallerAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (settings.Mode == AuthMode.Development && !AuthOptionsValidator.RunningInAzure)
        {
            return new Caller("local", settings.DevelopmentUser, [settings.DevelopmentRole]);
        }

        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.Length <= 7)
        {
            return null;
        }

        var validator = (ITokenValidator)services.GetService(typeof(ITokenValidator))!;
        try
        {
            return await validator.ValidateAsync(header[7..].Trim(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SecurityTokenException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Task RefuseAsync(HttpContext http, int status, string code)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        return http.Response.WriteAsync($$"""{"error":"{{code}}"}""");
    }
}

public static class CallerExtensions
{
    /// <summary>The signed-in caller's name, for the records; null for anonymous functions.</summary>
    public static string? CallerName(this HttpRequest request) => request.SignedIn()?.Name;

    public static Caller? SignedIn(this HttpRequest request) =>
        request.HttpContext.Items.TryGetValue(Caller.ItemKey, out var value) ? value as Caller : null;
}
