using DsControl.Service.Composition;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "DsControl Service");
builder.Services.AddDsControl(builder.Configuration);

var host = builder.Build();
await host.RunAsync();
