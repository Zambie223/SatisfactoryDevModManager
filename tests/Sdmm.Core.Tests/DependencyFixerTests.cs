using Sdmm.Core.Discovery;
using Sdmm.Core.Installing;
using Sdmm.Core.Installs;
using Sdmm.Core.Packaging;
using Sdmm.Core.Smr;
using Sdmm.Core.Versioning;

namespace Sdmm.Core.Tests;

public class DependencyFixerTests
{
    private static InstalledMod Mod(string modRef, string version, ModOwner owner = ModOwner.Sdmm, params (string Name, string Range)[] deps) =>
        new(modRef, $"FactoryGame/Mods/{modRef}", false, owner,
            UPluginDescriptor.Parse(modRef, $$"""{ "SemVersion": "{{version}}", "Plugins": [{{string.Join(",", deps.Select(d => $$"""{ "Name": "{{d.Name}}", "SemVersion": "{{d.Range}}" }"""))}}] }"""),
            null, null);

    private static ModBuild Build(string modRef, string version, bool prerelease = false, params ModTarget[] targets) =>
        new(modRef, "me", modRef, "v" + version, SemVersion.Parse(version), prerelease, null, null, null,
            (targets.Length == 0 ? [ModTarget.Windows] : targets).ToDictionary(t => t, t => new GitHub.GitHubAsset { Id = 1, Name = $"{modRef}-{t}.zip", Size = 1 }));

    [Fact]
    public void FindsMissingAndTooOldDependenciesWithEveryRequirementOnThem()
    {
        var installed = new[]
        {
            Mod("SML", "3.11.0", ModOwner.Smm),
            Mod("ModA", "1.0.0", deps: [("SML", "^3.12.0"), ("Lib", "^1.0.0")]),
            Mod("ModB", "1.0.0", deps: [("SML", ">=3.0.0")]),
        };

        var needs = DependencyFixer.FindUnmet(installed);

        Assert.Equal(["Lib", "SML"], needs.Select(n => n.ModReference));
        var sml = needs.Single(n => n.ModReference == "SML");
        // ModB's requirement is met, but it's still listed so the fix doesn't break ModB.
        Assert.Equal(["ModA", "ModB"], sml.Requirements.Select(r => r.NeededBy).Order());
        Assert.NotNull(sml.Installed);
        Assert.Null(needs.Single(n => n.ModReference == "Lib").Installed);
    }

    [Fact]
    public void OnlyCountsTheModsAskedAbout()
    {
        var installed = new[] { Mod("Other", "1.0.0", ModOwner.Smm, ("Lib", "^1.0.0")), Mod("ModA", "1.0.0") };
        Assert.Empty(DependencyFixer.FindUnmet(installed, ["ModA"]));
        Assert.Single(DependencyFixer.FindUnmet(installed));
    }

    [Fact]
    public void PicksTheNewestFittingBuildFromYourSourcesElseExplains()
    {
        var needs = DependencyFixer.FindUnmet([
            Mod("ModA", "1.0.0", deps: [("Lib", "^1.0.0"), ("SML", "^3.12.0"), ("Old", "^2.0.0")]),
        ]);
        var sources = new List<DiscoveredMod>
        {
            new("Lib", [Build("Lib", "2.0.0"), Build("Lib", "1.3.0-dev.1", prerelease: true), Build("Lib", "1.2.0"), Build("Lib", "1.1.0")]),
            new("Old", [Build("Old", "1.0.0")]),
        };

        var standard = DependencyFixer.Plan(needs, sources, ModTarget.Windows, includePrereleases: false);
        Assert.Equal("v1.2.0", standard.Single(f => f.Need.ModReference == "Lib").Build?.Tag); // not 2.0.0 (out of range), not the prerelease
        Assert.False(standard.Single(f => f.Need.ModReference == "SML").CanFix);
        Assert.Contains("SMM", standard.Single(f => f.Need.ModReference == "SML").WhyNot);
        Assert.False(standard.Single(f => f.Need.ModReference == "Old").CanFix);

        var withPre = DependencyFixer.Plan(needs, sources, ModTarget.Windows, includePrereleases: true);
        Assert.Equal("v1.3.0-dev.1", withPre.Single(f => f.Need.ModReference == "Lib").Build?.Tag);
    }

    [Fact]
    public void ABuildWithoutThisPlatformDoesNotCount()
    {
        var needs = DependencyFixer.FindUnmet([Mod("ModA", "1.0.0", deps: [("Lib", "^1.0.0")])]);
        var sources = new List<DiscoveredMod> { new("Lib", [Build("Lib", "1.0.0", false, ModTarget.Windows)]) };
        Assert.False(DependencyFixer.Plan(needs, sources, ModTarget.LinuxServer, false).Single().CanFix);
    }

    [Fact]
    public void AnotherToolsCopyIsNotReplaced()
    {
        var needs = DependencyFixer.FindUnmet([Mod("SML", "3.11.0", ModOwner.Smm), Mod("ModA", "1.0.0", deps: [("SML", "^3.12.0")])]);
        var sources = new List<DiscoveredMod> { new("SML", [Build("SML", "3.12.0")]) };

        var fix = DependencyFixer.Plan(needs, sources, ModTarget.Windows, false).Single();
        Assert.False(fix.CanFix);
        Assert.Contains("SMM", fix.WhyNot);
    }

    [Fact]
    public void DependentsWarningNamesModsThatNeedARemovedOne()
    {
        var installed = new[]
        {
            Mod("Lib", "1.0.0"),
            Mod("ModA", "1.0.0", deps: [("Lib", "^1.0.0")]),
            Mod("ModB", "1.0.0", deps: [("Lib", "^1.0.0")]),
        };
        Assert.Equal("Warning: ModA needs Lib; ModB needs Lib. The game won't load those mods without it.",
            InstallChecks.DependentsWarning(installed, ["Lib"]));
        // Removed together: nothing left behind needs it.
        Assert.Null(InstallChecks.DependentsWarning(installed, ["Lib", "ModA", "ModB"]));
        Assert.Null(InstallChecks.DependentsWarning(installed, []));
    }

    [Fact]
    public void DiskSpaceWarningOnlyWhenADriveIsShort()
    {
        var here = Path.GetTempPath();
        Assert.Null(InstallChecks.DiskSpaceWarning([here, null], 1));
        Assert.StartsWith("Low disk space: ", InstallChecks.DiskSpaceWarning([here], long.MaxValue / 4));
    }

}
