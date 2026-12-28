using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using OdooInvoiceIntake.Web;
using OdooInvoiceIntake.Web.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var apiBase = new Uri(new Uri(builder.HostEnvironment.BaseAddress), builder.Configuration["Api:BaseUrl"] ?? "api/");
builder.Services.AddSingleton(new ApiSettings(apiBase));
// Sign-in steps are logged to the browser console only when localStorage "invoiceintake.log" is "debug".
// Debug level carries no tokens; the trace level, which would, stays off.
builder.Logging.AddFilter("Microsoft.AspNetCore.Components.WebAssembly.Authentication",
    level => level >= LogLevel.Warning || (SignInDiagnostics.Enabled && level >= LogLevel.Debug));
var auth = new SiteAuthSettings(builder.Configuration["Auth:Authority"], builder.Configuration["Auth:ClientId"], builder.Configuration["Auth:ApiScope"]);
builder.Services.AddSingleton(auth);
builder.Services.AddScoped<ApiToken>();
if (auth.Enabled)
{
    // Authorization code flow with PKCE; the token is added only to calls to the API.
    builder.Services.AddMsalAuthentication(options =>
    {
        options.ProviderOptions.Authentication.Authority = auth.Authority;
        options.ProviderOptions.Authentication.ClientId = auth.ClientId;
        options.ProviderOptions.Authentication.ValidateAuthority = false;
        options.ProviderOptions.DefaultAccessTokenScopes.Add(auth.ApiScope!);
        options.ProviderOptions.LoginMode = "redirect";
        options.ProviderOptions.Cache.CacheLocation = "sessionStorage";
    });
    builder.Services.AddScoped(provider => new AuthorizationMessageHandler(
            provider.GetRequiredService<IAccessTokenProvider>(),
            provider.GetRequiredService<NavigationManager>())
    { InnerHandler = new HttpClientHandler() }
        .ConfigureHandler([apiBase.AbsoluteUri], [auth.ApiScope!]));
    builder.Services.AddScoped(provider => new HttpClient(provider.GetRequiredService<AuthorizationMessageHandler>()) { BaseAddress = apiBase });
}
else
{
    builder.Services.AddAuthorizationCore();
    builder.Services.AddScoped<AuthenticationStateProvider, LocalAuthenticationState>();
    builder.Services.AddScoped(_ => new HttpClient { BaseAddress = apiBase });
}

builder.Services.AddScoped<LibraryApi>();
builder.Services.AddScoped<LibraryScript>();
builder.Services.AddScoped<UploadManager>();
builder.Services.AddScoped<LibraryState>();
builder.Services.AddScoped<OriginalFiles>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddFluentUIComponents();

var host = builder.Build();
SignInDiagnostics.Enabled = ((IJSInProcessRuntime)host.Services.GetRequiredService<IJSRuntime>())
    .Invoke<string?>("localStorage.getItem", "invoiceintake.log") == "debug";
await host.RunAsync();

internal static class SignInDiagnostics
{
    public static bool Enabled { get; set; }
}
