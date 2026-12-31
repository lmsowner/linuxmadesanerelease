// Copyright (c) 2026 LMS Developer. See LICENSE.
using LinuxMadeSane.Application.Contracts.Updates;
using LinuxMadeSane.Core.Models.Vulnerabilities;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Infrastructure.Services.Vulnerabilities;

public class PackageGuidanceTests
{
    static readonly HostOsReleaseInfo Ubuntu = new("Ubuntu 25.10", "ubuntu", "25.10", "questing");
    static readonly VulnerabilityRemediation Row = new("pkg","1","2","",3,1,"")
        { CoveredAdvisories = ["CVE-2025-0001"] };
    static readonly HostUpgradeablePackage Offer = new("pkg","1","2","",true);

    [Fact]
    public void CoverageRequiresMatchingVersionsAndFreshChecks()
    {
        PackageGuidance Describe(HostUpgradeablePackage? offer, bool fresh = true) =>
            PackageGuidance.Describe(Row,null,null,offer,fresh,false);
        var partial = Describe(Offer);
        Assert.Equal("Partial fix available",partial.Patch);
        Assert.True(partial.Covers("CVE-2025-0001"));
        Assert.False(partial.Covers("CVE-2025-0002"));
        Assert.Null(Describe(Offer with { CurrentVersion = "0" }).Fix);
        Assert.Null(Describe(Offer with { CandidateVersion = "3" }).Fix);
        Assert.Null(Describe(Offer,false).Fix);
        Assert.Null(Describe(null).Fix);
        Assert.Equal("Use wasn’t checked",partial.Use);
        Assert.Equal("Patch available",PackageGuidance.Describe(Row with { CoveredByCandidate=3 },null,null,Offer,true,false).Patch);
        Assert.Null(PackageGuidance.Describe(Row with { CoveredByCandidate=0 },null,null,Offer,true,false).Fix);
    }

    [Fact]
    public void RuntimeUseDoesNotChangePatchCoverage()
    {
        var usage = new PackageUsageEvidence("pkg",[],["lib.so"],[],true);
        var snapshot = new PackageUsageSnapshot(DateTimeOffset.UtcNow,true,false,[usage]);
        var active = PackageGuidance.Describe(Row,snapshot,usage,null,true,true);
        Assert.Equal("In use during the scan",active.Use);
        Assert.Contains("replaced",active.Evidence);
        Assert.Contains("Server Upgrades",active.Next);
        Assert.Equal("No use seen during the scan",PackageGuidance.Describe(Row,snapshot,null,Offer,true,false).Use);
        Assert.Equal("Only some programs were checked",PackageGuidance.Describe(Row,snapshot with { ProcessCoverageComplete=false },null,Offer,true,false).Use);
    }

    [Fact]
    public void SupportRequiresExactReleaseAndDistinguishesExtendedCoverage()
    {
        string[] rows = ["25.10,Questing Quokka,questing,2025-04-17,2025-10-09,2026-07-09",
            "24.04 LTS,Noble Numbat,noble,2023-10-12,2024-04-25,2029-05-31"];
        Assert.Equal(new ReleaseSupport(new(2026,7,9),false),ReleaseSupport.Parse(Ubuntu,rows));
        Assert.Null(ReleaseSupport.Parse(Ubuntu with { Codename = "noble" },rows));
        Assert.True(ReleaseSupport.Parse(Ubuntu with { Codename = "noble", VersionId = "24.04" },rows)!.Extended);
        Assert.Null(ReleaseSupport.Parse(Ubuntu,["25.10,Unknown,questing,,,"]));
    }

    [Fact]
    public async Task NotesDoNotResolveAnAdvisory()
    {
        const string text = "example (1) unstable; urgency=medium\n  * CVE-2025-1234: change\n  * Backport CVE-2025-5678\n  * Revert fix for CVE-2025-8765\n";
        var entries = PackageNotes.Parse(text,"example","1");
        Assert.Empty(PackageNotes.Parse(text,"example","2"));
        Assert.Empty(PackageNotes.Parse(text,"other","1"));
        Assert.Null((await PackageNotes.CheckAsync("../etc",default)).Installed);
        Assert.Contains("earlier version", entries["CVE-2025-5678"]);
        Assert.Contains("mention this issue",entries["CVE-2025-8765"]);
        var check = new PackageCheck(new("1","example","1","",[]),entries);
        var info = PackageGuidance.Describe(Row,null,null,Offer,true,false);
        var f = new VulnerabilityFinding("CVE-2025-1234","pkg","1","2","MEDIUM","","","ubuntu",VulnerabilityAssessment.PotentiallyAffected);
        Assert.Contains("can’t confirm",check.Assess(f,info,"ubuntu").Advice);
        Assert.Contains("Install the update",check.Assess(f with { Id="CVE-2025-0001" },info,"ubuntu").Advice);
        Assert.DoesNotContain("Install the update",check.Assess(f,info,"ubuntu").Advice);
        Assert.DoesNotContain("new enough",check.Assess(f with { FixedVersion="1" },info,"debian").Advice);
        Assert.Contains("new enough",check.Assess(f with { FixedVersion="1" },info,"ubuntu").Advice);
        Assert.Contains("couldn’t verify",check.Assess(f with { FixedVersion="", Id="CVE-2025-9999" },info,"ubuntu").Advice);
        Assert.Equal("Update available",check.Assess(f with { Id="CVE-2025-0001" },info,"ubuntu").Status);
        Assert.Equal("Fix unconfirmed",check.Assess(f,info,"ubuntu").Status);
        Assert.Equal("Meets the listed fix version",check.Assess(f with { FixedVersion="1" },info,"ubuntu").Status);
        Assert.Equal("Fix unconfirmed",check.Assess(f with { FixedVersion="1" },info,"other").Status);
        Assert.Equal("Version changed",check.Assess(f with { InstalledVersion="0" },info,"ubuntu").Status);
        Assert.Equal("Fix unconfirmed",check.Assess(f with { Id="CVE-2025-0001",FixedVersion="3" },info,"ubuntu").Status);
        Assert.Contains("no longer",new PackageCheck(new(null,"","","",[]),[]).Change("1"));
        Assert.Contains("now have",check.Change("0"));
    }

    [Theory]
    [InlineData("0:1.0","1.0-0",0)]
    [InlineData("1:1.0","9.0",1)]
    [InlineData("1.02-1","1.2-01",0)]
    [InlineData("1.0~rc2","1.0",-1)]
    [InlineData("1.0-1ubuntu2","1.0-1ubuntu10",-1)]
    [InlineData("1.0-1ubuntu0.24.04.3","1.0-1ubuntu0.24.04.2",1)]
    [InlineData("1-2-3","1-2-4",-1)]
    [InlineData("2.0+deb12u1","2.0",1)]
    [InlineData("3.0","3.0~",1)]
    public void DebianVersions(string a,string b,int expected)
    {
        Assert.Equal(expected,PackageVersion.Compare(a,b));
        Assert.Equal(-expected,PackageVersion.Compare(b,a));
        Assert.Null(PackageVersion.Compare(a,"not a version"));
    }

    [Fact]
    public void MetadataSeparatesDependentsAlternativesAndRemovedPackages()
    {
        const string status = """
Package: tool
Status: install ok installed
Version: 2
Depends: base, helper:any (>= 1)

Package: choice
Status: install ok installed
Version: 3
Depends: helper | alternate

Package: removed
Status: deinstall ok config-files
Depends: helper

Package: helper
Status: hold ok installed
Section: libs
Source: parent (1.4)
Version: 1.4+b1
Description: helper library
 Converts drawings into printable documents.
""";
        var p = InstalledPackage.Parse("helper",new StringReader(status));
        Assert.Equal("1.4+b1",p.Version);
        Assert.Equal("1.4",p.SourceVersion);
        Assert.Contains("Converts drawings",p.Description);
        Assert.Equal(["tool"],p.Dependents);
        Assert.Null(InstalledPackage.Parse("removed",new StringReader(status)).Version);
        Assert.True(InstalledPackage.Parse("helper",new StringReader(status+"\n\nPackage: helper\nStatus: install ok installed\nVersion: 2\n")).Ambiguous);
    }

    [Fact]
    public void DisplayUsesSystemDescriptionsAndRejectsAmbiguousCommands()
    {
        var labels = new Dictionary<string,string>();
        ProgramLabels.Add(labels,["[Unit]","Description=Print queue","[Service]","ExecStart=/usr/sbin/printd"],true);
        ProgramLabels.Add(labels,["[Desktop Entry]","Name=Image editor","Exec=paint %F"],false);
        ProgramLabels.Add(labels,["[Desktop Entry]","Name=Custom","Exec=python3 script.py"],false);
        string[] raw = ["system:/usr/sbin/printd","user:/usr/bin/paint","user:/usr/bin/paint","program:/usr/bin/python3"];
        var display = PackageUsers.Describe(DateTimeOffset.UtcNow, raw.Select(x=>ProgramLabels.Display(x,labels)).ToArray());
        Assert.Equal(["System services · Print queue (printd)","Apps and background programs · Image editor (paint)","Other programs · python3"],display.Groups);
        ProgramLabels.Add(labels,["[Desktop Entry]","Name=Other","Exec=paint"],false);
        Assert.Equal("user:paint",ProgramLabels.Display(raw[1],labels));
        Assert.Contains("couldn’t check", PackageUsers.Describe(default,null).Groups.Single());
        Assert.Contains("couldn’t identify", PackageUsers.Describe(default,[]).Groups.Single());
    }
}
