namespace DsControl.Core.Security;

public enum CertificateDecision
{
    Unknown = 0,
    Trusted = 1,
    RequiresTrust = 2,
    Changed = 3,
}

public static class CertificateTrustPolicy
{
    public static CertificateDecision Evaluate(
        string? storedFingerprint,
        string? observedFingerprint)
    {
        if (string.IsNullOrWhiteSpace(observedFingerprint))
        {
            return CertificateDecision.Unknown;
        }

        if (string.IsNullOrEmpty(storedFingerprint))
        {
            return CertificateDecision.RequiresTrust;
        }

        return string.Equals(
            storedFingerprint,
            observedFingerprint,
            StringComparison.OrdinalIgnoreCase)
            ? CertificateDecision.Trusted
            : CertificateDecision.Changed;
    }
}
