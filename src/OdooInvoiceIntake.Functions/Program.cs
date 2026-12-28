using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;
using OdooInvoiceIntake.Functions.Processing;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Functions.Security;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.UseMiddleware<AuthMiddleware>();
builder.Services.AddApiAuth(builder.Configuration);
builder.Services.AddReading(builder.Configuration);
builder.Services.AddProcessing(builder.Configuration);
builder.Build().Run();
