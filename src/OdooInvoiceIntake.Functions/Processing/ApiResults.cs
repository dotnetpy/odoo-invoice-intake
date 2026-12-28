using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OdooInvoiceIntake.Core.Library;

namespace OdooInvoiceIntake.Functions.Processing;

/// <summary>JSON answers and request bodies of the API, through the generated serializer.</summary>
internal static class ApiResults
{
    public static JsonResult Json(object value, int status = StatusCodes.Status200OK) =>
        new(value, ApiJsonContext.Default.Options) { StatusCode = status };

    public static JsonResult Error(int status, string code) => Json(new ApiError(code), status);

    public static IActionResult From(LibraryResult result) => result switch
    {
        LibraryResult.Done => new NoContentResult(),
        LibraryResult.NotFound => Error(StatusCodes.Status404NotFound, "not_found"),
        LibraryResult.NotAllowed => Error(StatusCodes.Status409Conflict, "not_allowed"),
        LibraryResult.Conflict => Error(StatusCodes.Status409Conflict, "changed"),
        _ => Error(StatusCodes.Status400BadRequest, "invalid"),
    };

    /// <summary>The request body, or null when it is not valid JSON of the expected shape.</summary>
    public static async Task<T?> ReadAsync<T>(HttpRequest request, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(request.Body, type, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
