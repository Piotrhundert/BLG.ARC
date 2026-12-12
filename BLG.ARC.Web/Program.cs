using BLG.ARC.Web.Components;
using BLG.ARC.Web.Services;
using System.Net;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddSingleton<ArcStorageService>();
builder.Services.AddSingleton<ImportFolderService>();
builder.Services.AddSingleton<VendorImportPipeline>();
builder.Services.AddSingleton<ArcDatabaseService>();
builder.Services.AddSingleton<VendorReportImporter>();
builder.Services.AddSingleton<DatabaseExplorerService>();
builder.Services.AddSingleton<DataNormalizationService>();
builder.Services.AddSingleton<BusinessDeduplicationService>();
builder.Services.AddSingleton<QuantityControlService>();
builder.Services.AddSingleton<VendorProfileService>();
builder.Services.AddSingleton<ReturnRegisterService>();
builder.Services.AddSingleton<MaterialCatalogService>();
builder.Services.AddSingleton<BlgReturnImportService>();
builder.Services.AddSingleton<VendorComparisonService>();
builder.Services.AddSingleton<WarehouseReceiptService>();
builder.Services.AddSingleton<OperationalCaseService>();
builder.Services.AddSingleton<BlgOperationalRegisterService>();
builder.Services.AddSingleton<OperationalVendorLinkService>();
builder.Services.AddSingleton<OperationalWorkflowService>();
builder.Services.AddSingleton<ArcLocalBackup>();
builder.Services.AddSingleton<ArcPipelineHistory>();
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

var app = builder.Build();
// Resolve before serving requests: apply pending paths while no import can run.
_ = app.Services.GetRequiredService<ArcStorageService>();

// ARC is a local development prototype without authentication.
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context);
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();
app.Run();
