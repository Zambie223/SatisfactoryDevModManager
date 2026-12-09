using Sdmm.Core.Discovery;
using Sdmm.Core.GitHub;
using Sdmm.Core.Installs;
using Sdmm.Core.Modpacks;
using Sdmm.Core.Packaging;
using Sdmm.Core.Smr;
using Sdmm.Core.Versioning;

namespace Sdmm.Core.Tests;

public class ModpackVersionsTests
{
    private static ModBuild B(string version, string repo = "me/M", bool pre = false, ModTarget target = ModTarget.Windows)
    {
        var parts = repo.Split('/');
        return new ModBuild("M", parts[0], parts[1], "v" + version, SemVersion.Parse(version), pre, null, null, null,
            new Dictionary<ModTarget, GitHubAsset> { [target] = new() { Id = 1, Name = $"M-{target}.zip" } });
    }

    private static ModpackMod Entry(string? version, string? constraint = null) =>
        new() { ModReference = "M", Version = version, Constraint = constraint, Source = ModpackSource.GitHub, Repo = "me/M" };

    private static readonly DiscoveredMod Mod = new("M",
    [
        B("2.0.0-beta.1", pre: true), B("1.2.0"), B("1.1.0"), B("1.0.0"),
        B("9.0.0", repo: "someone/M"),                      // a fork with the same mod reference
        B("3.0.0", target: ModTarget.LinuxServer),          // no Windows build
    ]);

    [Fact]
    public void CandidatesComeFromThePacksRepoAndPlatform()
    {
        var c = ModpackVersions.Candidates(Mod, Entry("1.0.0"), ModTarget.Windows);
        Assert.Equal(["2.0.0-beta.1", "1.2.0", "1.1.0", "1.0.0"], c.Select(b => b.Version!.ToString()));
        Assert.Empty(ModpackVersions.Candidates(null, Entry("1.0.0"), ModTarget.Windows));
    }

    [Fact]
    public void NewerFollowsThePreReleaseSetting()
    {
        var c = ModpackVersions.Candidates(Mod, Entry("1.0.0"), ModTarget.Windows);
        Assert.Equal("1.2.0", ModpackVersions.Newer(c, Entry("1.0.0"), includePrereleases: false)!.Newest.ToString());
        Assert.Equal("2.0.0-beta.1", ModpackVersions.Newer(c, Entry("1.0.0"), includePrereleases: true)!.Newest.ToString());
        Assert.Null(ModpackVersions.Newer(c, Entry("1.2.0"), includePrereleases: false));      // already the newest release
        Assert.Null(ModpackVersions.Newer(c, Entry(null, ">=1.0.0"), includePrereleases: true)); // ranges always get the newest
        // A pack that saved a pre-release is offered the next one even with pre-releases switched off.
        var pre = new[] { B("1.1.0-dev.2", pre: true), B("1.1.0-dev.1", pre: true) };
        Assert.Equal("1.1.0-dev.2", ModpackVersions.Newer(pre, Entry("1.1.0-dev.1"), includePrereleases: false)!.Newest.ToString());
    }

    [Fact]
    public void NewerStaysInsideTheVersionRange()
    {
        var c = ModpackVersions.Candidates(Mod, Entry("1.0.0", "<1.2.0"), ModTarget.Windows);
        Assert.Equal("1.1.0", ModpackVersions.Newer(c, Entry("1.0.0", "<1.2.0"), includePrereleases: false)!.Newest.ToString());
    }

    [Fact]
    public void PickUsesTheExactVersionOrTheNewest()
    {
        var c = ModpackVersions.Candidates(Mod, Entry("1.1.0"), ModTarget.Windows);
        Assert.Equal("1.1.0", ModpackVersions.Pick(c, Entry("1.1.0"), SemVersion.Parse("1.1.0"), false)!.Version!.ToString());
        Assert.Null(ModpackVersions.Pick(c, Entry("1.5.0"), SemVersion.Parse("1.5.0"), false));
        Assert.Equal("1.2.0", ModpackVersions.Pick(c, Entry(null), null, includePrereleases: false)!.Version!.ToString());
        // Only pre-releases: still installable (like a dependency would be).
        Assert.Equal("1.1.0-dev.1", ModpackVersions.Pick([B("1.1.0-dev.1", pre: true)], Entry(null), null, false)!.Version!.ToString());
    }

    [Fact]
    public void NotFoundSaysWhyTheBuildIsMissing()
    {
        var sources = new SourceConfig { Users = ["me"], Repos = ["friend/Other"] };
        // In the sources and read, but no such release.
        Assert.Equal("M 1.5.0: no Windows build in me/M's releases", ModpackVersions.NotFoundReason(Entry("1.5.0"), ModTarget.Windows, ["me/M"], sources));
        // In the sources (through the user) but not read: private, or the token can't see it.
        Assert.Contains("couldn't be read", ModpackVersions.NotFoundReason(Entry("1.0.0"), ModTarget.Windows, [], sources));
        // Not in the sources at all.
        var stranger = new ModpackMod { ModReference = "M", Version = "1.0.0", Source = ModpackSource.GitHub, Repo = "stranger/M" };
        Assert.Equal("M: from stranger/M, which isn't in your sources", ModpackVersions.NotFoundReason(stranger, ModTarget.Windows, [], sources));
        var zip = new ModpackMod { ModReference = "M", Version = "1.0.0", Source = ModpackSource.Imported };
        Assert.Equal("M 1.0.0: no LinuxServer build among your imported zips", ModpackVersions.NotFoundReason(zip, ModTarget.LinuxServer, [], sources));
    }

    [Fact]
    public void SourcesCoverListedReposAndTheirOwners()
    {
        var sources = new SourceConfig { Users = ["me"], Orgs = ["team"], Repos = ["friend/Other"] };
        Assert.True(sources.Covers("ME/anything"));
        Assert.True(sources.Covers("team/x"));
        Assert.True(sources.Covers("friend/other"));
        Assert.False(sources.Covers("friend/Else"));
    }

    [Fact]
    public void SaveNewerVersionsOnlyForModsNowAtThem()
    {
        var pack = new Modpack { Name = "P", Mods = [Entry("1.0.0"), new() { ModReference = "N", Version = "2.0.0", Source = ModpackSource.GitHub, Repo = "me/N" }] };
        var targets = new Dictionary<string, SemVersion>(StringComparer.OrdinalIgnoreCase) { ["M"] = SemVersion.Parse("1.2.0"), ["N"] = SemVersion.Parse("2.1.0") };

        // N's install failed (not in the list), so only M is saved at its newer version.
        Assert.Equal(["M"], ModpackVersions.SaveNewerVersions(pack, targets, ["m", "Other"]));
        Assert.Equal(["1.2.0", "2.0.0"], pack.Mods.Select(m => m.Version));
        Assert.Empty(ModpackVersions.SaveNewerVersions(pack, targets, ["M"])); // already saved
    }
}

public class GameBranchTests
{
    private const string Manifest = """
        "AppState"
        {
            "appid"		"526870"
            "name"		"Satisfactory"
            "installdir"		"Satisfactory"
            "UserConfig"
            {
                "language"		"english"
                "BetaKey"		"{0}"
            }
            "MountedConfig"
            {
                "language"		"english"
                "BetaKey"		"{1}"
            }
        }
        """;

    private static string Acf(string user, string mounted) => Manifest.Replace("{0}", user).Replace("{1}", mounted);

    [Theory]
    [InlineData("public", "public", GameBranch.EarlyAccess)]
    [InlineData("experimental", "experimental", GameBranch.Experimental)]
    [InlineData("experimental", "public", GameBranch.EarlyAccess)]   // picked but not downloaded yet: still the old branch
    public void ReadsTheInstalledSteamBranch(string user, string mounted, GameBranch expected) =>
        Assert.Equal(expected, GameBranchDetector.FromSteamManifest(Acf(user, mounted)));

    [Fact]
    public void FindsTheManifestNextToTheSteamLibrary()
    {
        using var tmp = new TempDir();
        var game = tmp.Combine("steamapps", "common", "Satisfactory");
        Directory.CreateDirectory(game);
        File.WriteAllText(tmp.Combine("steamapps", "appmanifest_526870.acf"), Acf("experimental", "experimental"));
        Assert.Equal(GameBranch.Experimental, GameBranchDetector.Detect(game));
        Assert.Equal(GameBranch.Unknown, GameBranchDetector.Detect(tmp.Combine("elsewhere")));

        var epic = tmp.Combine("Epic", "SatisfactoryExperimental");
        Assert.Equal(GameBranch.Experimental, GameBranchDetector.Detect(epic, [new FoundGame(epic, GameStore.Epic, "Experimental")]));
        Assert.Equal(GameBranch.EarlyAccess, GameBranchDetector.Detect(epic, [new FoundGame(epic, GameStore.Epic)]));
    }
}

public class SmrReportTests
{
    private static SmrMod Mod(SmrCompatibility? ea, SmrCompatibility? exp) =>
        new("id", "M", "M", null, null, null, null, 0, 0, [], [], "1.0.0", null, null, null, ea, exp);

    [Fact]
    public void ReportsBrokenAndDamagedForTheInstallsBranch()
    {
        var mod = Mod(new("Broken", "Broken by Satisfactory v1.2"), new("Damaged", null));
        var ea = SmrReport.For(mod, GameBranch.EarlyAccess)!;
        Assert.Equal(SmrReportLevel.Broken, ea.Level);
        Assert.Contains("Broken by Satisfactory v1.2", ea.Message);
        Assert.Equal(SmrReportLevel.Damaged, SmrReport.For(mod, GameBranch.Experimental)!.Level);
        var unknown = SmrReport.For(mod, GameBranch.Unknown)!;
        Assert.Equal(SmrReportLevel.Broken, unknown.Level);          // unknown branch: the Early Access report
        Assert.Contains("isn't known", unknown.Message);
    }

    [Fact]
    public void WorkingOrUnreportedModsHaveNoReport()
    {
        Assert.Null(SmrReport.For(Mod(new("Works", null), new("Works", null)), GameBranch.EarlyAccess));
        Assert.Null(SmrReport.For(Mod(null, null), GameBranch.Experimental));
    }

}
