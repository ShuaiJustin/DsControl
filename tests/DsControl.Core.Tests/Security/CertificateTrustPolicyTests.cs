using DsControl.Core.Security;
using FluentAssertions;
using ContractCertificateTrustDecision = DsControl.Contracts.CertificateTrustDecision;

namespace DsControl.Core.Tests.Security;

public sealed class CertificateTrustPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Evaluate_requires_trust_when_no_fingerprint_is_stored(string? storedFingerprint)
    {
        CertificateTrustPolicy.Evaluate(storedFingerprint, "AA")
            .Should().Be(CertificateDecision.RequiresTrust);
    }

    [Theory]
    [InlineData("AA", "AA")]
    [InlineData("aAbB", "AaBb")]
    public void Evaluate_trusts_ordinal_case_insensitive_matches(
        string storedFingerprint,
        string observedFingerprint)
    {
        CertificateTrustPolicy.Evaluate(storedFingerprint, observedFingerprint)
            .Should().Be(CertificateDecision.Trusted);
    }

    [Theory]
    [InlineData("AA", "BB")]
    [InlineData(" AA", "AA")]
    [InlineData("AA", "AA ")]
    [InlineData(" ", "AA")]
    public void Evaluate_reports_changed_without_trimming_or_normalizing(
        string storedFingerprint,
        string observedFingerprint)
    {
        CertificateTrustPolicy.Evaluate(storedFingerprint, observedFingerprint)
            .Should().Be(CertificateDecision.Changed);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "")]
    [InlineData(null, "   ")]
    [InlineData("AA", null)]
    [InlineData("AA", "")]
    [InlineData("AA", "\t")]
    public void Evaluate_fails_closed_for_missing_or_blank_observed_fingerprints(
        string? storedFingerprint,
        string? observedFingerprint)
    {
        CertificateTrustPolicy.Evaluate(storedFingerprint, observedFingerprint)
            .Should().Be(CertificateDecision.Unknown);
    }

    [Fact]
    public void Certificate_trust_decisions_have_stable_fail_closed_values()
    {
        default(CertificateDecision).Should().Be(CertificateDecision.Unknown);
        ((int)CertificateDecision.Unknown).Should().Be(0);
        ((int)CertificateDecision.Trusted).Should().Be(1);
        ((int)CertificateDecision.RequiresTrust).Should().Be(2);
        ((int)CertificateDecision.Changed).Should().Be(3);
    }

    [Theory]
    [InlineData(CertificateDecision.Unknown, ContractCertificateTrustDecision.Unknown)]
    [InlineData(CertificateDecision.Trusted, ContractCertificateTrustDecision.Trusted)]
    [InlineData(CertificateDecision.RequiresTrust, ContractCertificateTrustDecision.RequiresTrust)]
    [InlineData(CertificateDecision.Changed, ContractCertificateTrustDecision.Changed)]
    public void Core_and_contract_certificate_decisions_have_explicit_test_side_mapping(
        CertificateDecision coreDecision,
        ContractCertificateTrustDecision contractDecision)
    {
        coreDecision.ToString().Should().Be(contractDecision.ToString());
        ((int)coreDecision).Should().Be((int)contractDecision);
    }
}
