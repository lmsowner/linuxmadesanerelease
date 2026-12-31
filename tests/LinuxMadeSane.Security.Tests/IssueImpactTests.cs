// Copyright (c) 2026 LMS Developer. See LICENSE.
using LinuxMadeSane.Web.Services;

public class IssueImpactTests
{
    [Theory]
    [InlineData("The flaw allows an attacker to crash the application or corrupt memory.", IssueImpact.Stop)]
    [InlineData("An input error could result in a denial-of-service.", IssueImpact.Stop)]
    [InlineData("A kernel panic can occur.", IssueImpact.Stop)]
    [InlineData("A missing check allows privilege escalation.", IssueImpact.Permissions)]
    [InlineData("May cause information disclosure.", IssueImpact.Read)]
    [InlineData("Allows someone to bypass authentication.", IssueImpact.SignIn)]
    [InlineData("Could allow users to modify arbitrary files.", IssueImpact.Change)]
    [InlineData("This could allow remote code execution.", IssueImpact.Run)]
    [InlineData("This does NOT allow remote code execution.", IssueImpact.Unknown)]
    [InlineData("Information disclosure was ruled out.", IssueImpact.Unknown)]
    [InlineData("Type confusion in a shared field.", IssueImpact.Unknown)]
    [InlineData("A memory error in a package.", IssueImpact.Unknown)]
    [InlineData(null, IssueImpact.Unknown)]
    public void SameEffectUsesSameWords(string? report,string expected) =>
        Assert.Equal(expected, IssueImpact.Describe(report));

    [Fact]
    public void MultipleEffectsHaveStableOrderWithoutDuplicates()
    {
        Assert.Equal(IssueImpact.Read + " " + IssueImpact.Stop,
            IssueImpact.Describe("A denial of service or information disclosure may occur. This may cause a crash."));
    }
}
