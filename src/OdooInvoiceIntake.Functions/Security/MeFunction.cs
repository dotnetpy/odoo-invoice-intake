using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using OdooInvoiceIntake.Core.Library;

namespace OdooInvoiceIntake.Functions.Security;

/// <summary>Who the site's user is for the API: the name and the roles from the validated token.</summary>
public static class MeFunction
{
    [Function("Me")]
    public static IActionResult Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "me")] HttpRequest request) =>
        request.SignedIn() is { } caller
            ? new JsonResult(new CallerInfo(caller.Name, [.. caller.Roles.Order(StringComparer.Ordinal)]), ApiJsonContext.Default.Options)
            : new UnauthorizedResult();
}
