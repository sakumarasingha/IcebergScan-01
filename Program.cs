using IcebergOrders.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
    {
        services.AddSingleton<AlpacaService>();
        services.AddSingleton<IcebergAnalyzer>();
        services.AddSingleton<EmailService>();
    })
    .Build();

await host.RunAsync();
