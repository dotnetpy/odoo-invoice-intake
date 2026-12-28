using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>Without sign-in configured (local work): a local user, so the pages render. The API decides access.</summary>
public sealed class LocalAuthenticationState : AuthenticationStateProvider
{
    private static readonly Task<AuthenticationState> Signed = Task.FromResult(
        new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "Utilizador local")], "local", "name", "roles"))));

    public override Task<AuthenticationState> GetAuthenticationStateAsync() => Signed;
}
