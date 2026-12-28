using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OdooInvoiceIntake.Functions.Security;

namespace OdooInvoiceIntake.Tests;

public sealed class AuthTests
{
    private const string Issuer = "https://00000000-0000-0000-0000-000000000001.ciamlogin.com/00000000-0000-0000-0000-000000000001/v2.0";
    private const string Audience = "11111111-1111-1111-1111-111111111111";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "k1" };
    private static readonly RsaSecurityKey OtherKey = new(RSA.Create(2048)) { KeyId = "k1" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static EntraTokenValidator Validator()
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
        configuration.SigningKeys.Add(SigningKey);
        return new EntraTokenValidator(
            new AuthOptions { Authority = new Uri(Issuer), Audience = Audience },
            new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration),
            NullLogger<EntraTokenValidator>.Instance);
    }

    private static string Sign(
        string[]? roles = null,
        string issuer = Issuer,
        string audience = Audience,
        string scope = "access",
        DateTime? expires = null,
        SecurityKey? key = null)
    {
        var claims = new Dictionary<string, object> { ["oid"] = "u1", ["name"] = "Ana Sintética", ["scp"] = scope };
        if (roles is not null)
        {
            claims["roles"] = roles;
        }

        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            NotBefore = (expires ?? now.AddHours(1)).AddHours(-2),
            IssuedAt = (expires ?? now.AddHours(1)).AddHours(-2),
            Expires = expires ?? now.AddHours(1),
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    [Fact]
    public async Task A_valid_token_gives_the_caller_with_their_roles()
    {
        var caller = await Validator().ValidateAsync(Sign([Roles.Member]), Token);

        Assert.NotNull(caller);
        Assert.Equal(("u1", "Ana Sintética"), (caller.Id, caller.Name));
        Assert.Equal([Roles.Member], caller.Roles);
    }

    public static TheoryData<string, string> BadTokens => new()
    {
        { "expired", Sign([Roles.Member], expires: DateTime.UtcNow.AddMinutes(-10)) },
        { "another issuer", Sign([Roles.Member], issuer: "https://login.example.test/other/v2.0") },
        { "another audience", Sign([Roles.Member], audience: "22222222-2222-2222-2222-222222222222") },
        { "another key", Sign([Roles.Member], key: OtherKey) },
        { "missing scope", Sign([Roles.Member], scope: "other") },
        { "not a token", "abc.def.ghi" },
        { "unsigned", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Issuer = Issuer, Audience = Audience, Claims = new Dictionary<string, object> { ["scp"] = "access", ["roles"] = new[] { Roles.Admin } } }) },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task Bad_tokens_are_refused(string why, string token)
    {
        Assert.Null(await Validator().ValidateAsync(token, Token));
        Assert.NotEmpty(why);
    }

    [Fact]
    public async Task A_token_without_roles_signs_in_but_is_allowed_nothing()
    {
        var caller = await Validator().ValidateAsync(Sign(), Token);

        Assert.NotNull(caller);
        Assert.All(AccessPolicy.Required.Values.Where(r => r != AccessPolicy.Anonymous), required => Assert.False(AccessPolicy.Allows(required, caller.Roles)));
    }

    [Theory]
    [InlineData(Roles.Member, new[] { Roles.Member }, true)]
    [InlineData(Roles.Member, new[] { Roles.Admin }, true)]
    [InlineData(Roles.Admin, new[] { Roles.Admin }, true)]
    [InlineData(Roles.Admin, new[] { Roles.Member }, false)]
    [InlineData(Roles.Member, new string[0], false)]
    [InlineData(Roles.Member, new[] { "Reader" }, false)]
    public void Roles_allow_by_rank(string required, string[] roles, bool allowed) =>
        Assert.Equal(allowed, AccessPolicy.Allows(required, roles));

    [Fact]
    public void Every_http_function_has_a_rule_and_only_the_health_probe_is_anonymous()
    {
        var http = typeof(AuthMiddleware).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetParameters().Any(p => p.GetCustomAttribute<HttpTriggerAttribute>() is not null))
            .Select(m => m.GetCustomAttribute<FunctionAttribute>()!.Name)
            .Order()
            .ToList();

        Assert.Equal(http, AccessPolicy.Required.Keys.Order());
        Assert.Equal(["Health"], AccessPolicy.Required.Where(r => r.Value == AccessPolicy.Anonymous).Select(r => r.Key));
    }

    [Fact]
    public void Http_functions_rely_on_the_token_not_on_function_keys()
    {
        var levels = typeof(AuthMiddleware).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .SelectMany(m => m.GetParameters())
            .Select(p => p.GetCustomAttribute<HttpTriggerAttribute>())
            .OfType<HttpTriggerAttribute>()
            .Select(a => a.AuthLevel)
            .Distinct();

        Assert.Equal([AuthorizationLevel.Anonymous], levels);
    }

    [Theory]
    [InlineData("WEBSITE_SITE_NAME")]
    [InlineData("WEBSITE_INSTANCE_ID")]
    [InlineData("CONTAINER_NAME")]
    public void Local_access_is_refused_in_azure(string marker)
    {
        var validator = new AuthOptionsValidator(name => name == marker ? "invoice-intake-func" : null);

        var result = validator.Validate(null, new AuthOptions { Mode = AuthMode.Development });

        Assert.True(result.Failed);
    }

    [Fact]
    public void Local_access_works_only_on_this_machine_and_entra_needs_its_settings()
    {
        var local = new AuthOptionsValidator(_ => null);

        Assert.True(local.Validate(null, new AuthOptions { Mode = AuthMode.Development }).Succeeded);
        Assert.True(local.Validate(null, new AuthOptions()).Failed);
        Assert.True(local.Validate(null, new AuthOptions { Authority = new Uri("http://insecure.test/"), Audience = Audience }).Failed);
        Assert.True(local.Validate(null, new AuthOptions { Authority = new Uri(Issuer), Audience = Audience }).Succeeded);
    }
}
