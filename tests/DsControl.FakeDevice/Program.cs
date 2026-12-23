using DsControl.FakeDevice;

var state = new FakeDeviceState();
using var certificate = FakeDeviceApplication.CreateCertificate();
await using var app = FakeDeviceApplication.Build(args, state, certificate);
await app.RunAsync();
