using SmtpRelay;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "SmtpRelay");
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
