using SpokaPilote.Server.Fleet;

namespace SpokaPilote.Server.Tests;

/// <summary>Objet « managedDriverPolicy » des rapports 4.2 (Intune, WSUS, GPO) : lu avec tolérance, facultatif.</summary>
public class ManagedDriverPolicyReportTests
{
    private const string Base = """{ "system": { "computerName": "PC-GERE-01" }, "devices": [] """;

    [Fact]
    public void Report_without_managed_driver_policy_is_unchanged()
    {
        var r = ReportParser.Parse(Base + "}");
        Assert.Null(r.ManagedDriverPolicy);
    }

    [Fact]
    public void Managed_driver_policy_is_read_with_its_counters()
    {
        var r = ReportParser.Parse(Base + """
            , "managedDriverPolicy": { "mode": "Mdm", "respect": true, "summary": "Les pilotes de ce poste sont gérés par Intune.",
              "managers": [ "Intune", "GPO" ], "suppressedCandidates": 4, "restrictedDevices": 1, "unknownField": { "x": 1 } },
              "candidates": [ { "title": "Intel - Display", "blockedReason": "gérés par Intune", "blockedByManagement": true } ] }
            """);
        var m = Assert.IsType<ManagedDriverInfo>(r.ManagedDriverPolicy);
        Assert.Equal("Mdm", m.Mode);
        Assert.True(m.Respect);
        Assert.Equal(new[] { "Intune", "GPO" }, m.Managers);
        Assert.Equal(4, m.SuppressedCandidates);
        Assert.Equal(1, m.RestrictedDevices);
        // Une proposition laissée à la gestion de l'entreprise compte comme bloquée (jamais « à installer »).
        Assert.Equal(1, r.Blocked);
        Assert.Equal(0, r.Proposed);
    }

    [Theory]
    [InlineData("\"texte\"")]
    [InlineData("[1, 2]")]
    [InlineData("null")]
    [InlineData("42")]
    public void Unexpected_shape_is_ignored(string value)
    {
        var r = ReportParser.Parse(Base + $", \"managedDriverPolicy\": {value} }}");
        Assert.Null(r.ManagedDriverPolicy);
    }

    [Fact]
    public void Odd_values_are_bounded_or_ignored()
    {
        var r = ReportParser.Parse(Base + """
            , "managedDriverPolicy": { "mode": 3, "respect": "oui", "summary": null, "managers": "Intune", "suppressedCandidates": -5, "restrictedDevices": 1e12 } }
            """);
        var m = Assert.IsType<ManagedDriverInfo>(r.ManagedDriverPolicy);
        Assert.Null(m.Respect);
        Assert.Equal(0, m.SuppressedCandidates);
        Assert.Equal(10_000, m.RestrictedDevices);
    }
}
