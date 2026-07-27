using OfficeConverter.Worker;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = builder.Configuration["Worker:ServiceName"]
        ?? "OfficeConverterWorker";
});
builder.Services.AddSingleton<ConversionWorkerService>();
builder.Services.AddHostedService(provider =>
    provider.GetRequiredService<ConversionWorkerService>());

await builder.Build().RunAsync();
