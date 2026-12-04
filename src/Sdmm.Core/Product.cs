namespace Sdmm.Core;

/// <summary>The program's names and where its releases come from, kept in one place.</summary>
public static class Product
{
    public const string Name = "Satisfactory Dev Mod Manager";
    public const string Short = "SDMM";
    /// <summary>The settings folder under %LOCALAPPDATA%, the web User-Agent and the single-instance lock.</summary>
    public const string Id = "SatisfactoryDevModManager";
    /// <summary>The GitHub repo the app updates itself from (see AppInfo in the app).</summary>
    public const string GitHubOwner = "Zambie223";
    public const string GitHubRepo = "SatisfactoryDevModManager";
    public const string ExeName = "SatisfactoryDevModManager.exe";
    /// <summary>The command line tool's exe, updated together with the app when it sits next to it.</summary>
    public const string? CliExeName = "SatisfactoryDevModManager-cli.exe";
    /// <summary>The settings file in the settings folder.</summary>
    public const string ConfigFileName = "sdmm.config.json";
    /// <summary>The detailed log in the settings folder.</summary>
    public const string LogFileName = "sdmm.log";
}
