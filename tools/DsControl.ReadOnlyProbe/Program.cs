using DsControl.ReadOnlyProbe;

var application = new ReadOnlyProbeApplication(
    Environment.GetEnvironmentVariable,
    Console.Out,
    Console.Error);

try
{
    return await application.RunAsync(args, CancellationToken.None);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Read-only probe canceled.");
    return 130;
}
