using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OdooInvoiceIntake.Web.Layout;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class LayoutTests : IAsyncDisposable
{
    private BunitContext? _context;

    private (BunitContext Context, FakeApi Api, BunitAuthorizationContext Auth) Rig()
    {
        var api = SiteRig.Api();
        _context = SiteRig.Context(api);
        _context.Services.AddSingleton(new SiteAuthSettings("https://login.example/tenant", "site-client", "api://example/access"));
        var auth = _context.AddAuthorization();
        return (_context, api, auth);
    }

    private static IRenderedComponent<MainLayout> Render(BunitContext context) =>
        context.Render<MainLayout>(p => p.Add(l => l.Body, (RenderFragment)(b => b.AddContent(0, "Checking your session…"))));

    [Fact]
    public void While_a_sign_in_is_completing_the_layout_calls_no_api()
    {
        var (context, api, auth) = Rig();
        auth.SetAuthorizing();

        Render(context);

        Assert.Empty(api.Calls);
    }

    [Fact]
    public void Without_a_session_the_layout_calls_no_api()
    {
        var (context, api, _) = Rig();

        Render(context);

        Assert.Empty(api.Calls);
    }

    [Fact]
    public void Once_the_session_is_known_the_layout_loads_the_caller_counts_and_folders()
    {
        var (context, api, auth) = Rig();
        auth.SetAuthorized("Ana Sintética");

        var layout = Render(context);

        layout.WaitForAssertion(() =>
        {
            var calls = api.Calls.Select(c => c.Call).ToList();
            Assert.Contains(calls, c => c.StartsWith("GET /api/me", StringComparison.Ordinal));
            Assert.Contains(calls, c => c.StartsWith("GET /api/library/counts", StringComparison.Ordinal));
            Assert.Contains(calls, c => c.StartsWith("GET /api/folders", StringComparison.Ordinal));
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }
    }
}
