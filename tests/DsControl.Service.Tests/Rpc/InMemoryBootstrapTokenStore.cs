using DsControl.Infrastructure.Security;

namespace DsControl.Service.Tests.Rpc;

/// <summary>
/// Bootstrap credential double: matches exactly the token the fixture was created with, so
/// tests exercise the same gate the service applies on a real installation.
/// </summary>
internal sealed class InMemoryBootstrapTokenStore(string token) : IBootstrapTokenStore
{
    private bool _trusted;

    public string TokenPath => "<memory>";

    public bool Deleted { get; private set; }

    public Task<bool> EnsureTrustedAsync(CancellationToken cancellationToken)
    {
        // First call behaves like the file store under a secured directory: the (simulated)
        // on-disk value is trusted and adopted without replacement on the first provisioning.
        if (!_trusted)
        {
            _trusted = true;
            return Task.FromResult(true);
        }

        return Task.FromResult(!Deleted);
    }

    public bool Matches(string? candidate) => !Deleted && candidate == token;

    public void Delete() => Deleted = true;
}
