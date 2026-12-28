using InvoiceDrop.Functions.Processing;
using InvoiceDrop.Functions.Reading;
using InvoiceDrop.Functions.Security;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.UseMiddleware<AuthMiddleware>();
builder.Services.AddApiAuth(builder.Configuration);
builder.Services.AddReading(builder.Configuration);
builder.Services.AddProcessing(builder.Configuration);
builder.Build().Run();
