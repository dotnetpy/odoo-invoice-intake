using Microsoft.AspNetCore.Components.WebAssembly.Authentication;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>
/// Sign-in settings of the site: the External ID authority, the site's client id and the API scope.
/// None of them is secret. Without a client id the site runs without sign-in, for local work
/// against an API in local mode; an API in Azure refuses such calls.
/// </summary>
public sealed record SiteAuthSettings(string? Authority, string? ClientId, string? ApiScope)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(ApiScope);
}

/// <summary>Gives the access token for calls the HttpClient does not make (uploads with progress).</summary>
public sealed class ApiToken(SiteAuthSettings settings, IServiceProvider services)
{
    public async Task<string?> GetAsync()
    {
        if (!settings.Enabled)
        {
            return null;
        }

        var provider = services.GetRequiredService<IAccessTokenProvider>();
        var result = await provider.RequestAccessToken(new AccessTokenRequestOptions { Scopes = [settings.ApiScope!] });
        if (result.TryGetToken(out var token))
        {
            return token.Value;
        }

        throw new AccessTokenNotAvailableException(services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>(), result, [settings.ApiScope!]);
    }
}
