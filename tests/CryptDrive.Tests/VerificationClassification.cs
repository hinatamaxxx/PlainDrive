using Xunit.Abstractions;
using Xunit.Sdk;

namespace CryptDrive.Tests;

/// <summary>
/// Verification tier classifying every xUnit suite in PlainDrive's test project without deleting legacy tests.
/// </summary>
public enum VerificationTier
{
    Gate,
    DomainRegression,
    LegacyArchive,
    AssetGenerator
}

/// <summary>
/// Known test anti-patterns quarantined under <see cref="LegacyArchiveVerificationAttribute"/> so they stay runnable
/// while never masking meaningful behavioral/state-machine coverage in <c>CodeAtlas verify-audit</c>.
/// </summary>
public enum TestAntiPattern
{
    AP1_SrcTextReadOutsideZ5,
    AP2_MediaGeneratorInTests,
    AP3_SourceGrepAssertion,
    AP4_LegacyShim
}

/// <summary>
/// Marks a test class or method as meaningful behavioral, formal-vector, state-machine, or Z5 static-AST verification.
/// </summary>
[TraitDiscoverer("CryptDrive.Tests.VerificationTraitDiscoverer", "CryptDrive.Tests")]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class MeaningfulVerificationAttribute(
    VerificationTier tier = VerificationTier.DomainRegression,
    string? zone = null) : Attribute, ITraitAttribute
{
    public VerificationTier Tier { get; } = tier;
    public string? Zone { get; } = zone;
}

/// <summary>
/// Non-destructively quarantines a legacy anti-pattern test (such as non-Z5 raw <c>src/*.cs</c> text reads or media
/// asset generators) without deleting or skipping it.
/// </summary>
[TraitDiscoverer("CryptDrive.Tests.VerificationTraitDiscoverer", "CryptDrive.Tests")]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class LegacyArchiveVerificationAttribute(
    TestAntiPattern antiPattern,
    string reason) : Attribute, ITraitAttribute
{
    public TestAntiPattern AntiPattern { get; } = antiPattern;
    public string Reason { get; } = reason;
}

/// <summary>
/// Exposes <see cref="MeaningfulVerificationAttribute"/> and <see cref="LegacyArchiveVerificationAttribute"/> as xUnit
/// traits so <c>dotnet test --filter</c> can select or exclude tiers cleanly.
/// </summary>
public sealed class VerificationTraitDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        var args = traitAttribute.GetConstructorArguments().ToArray();
        if (args.Length > 0 && args[0] is VerificationTier tier)
        {
            yield return new KeyValuePair<string, string>("Verification", "Meaningful");
            yield return new KeyValuePair<string, string>("Tier", tier.ToString());
            if (args.Length > 1 && args[1] is string zone && !string.IsNullOrWhiteSpace(zone))
                yield return new KeyValuePair<string, string>("Zone", zone);
            yield break;
        }

        if (args.Length > 0 && args[0] is TestAntiPattern antiPattern)
        {
            var category = antiPattern == TestAntiPattern.AP2_MediaGeneratorInTests
                ? "AssetGenerator"
                : "AntiPatternArchive";
            yield return new KeyValuePair<string, string>("Verification", category);
            yield return new KeyValuePair<string, string>("AntiPattern", antiPattern.ToString());
        }
    }
}
