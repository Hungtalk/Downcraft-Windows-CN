using System.Text.Json;
using DownCraft.Core.Install;

namespace DownCraft.Tests;

public class LauncherDetectorTests
{
    private static LauncherScanEnvironment CreateEnvironment(
        TempDirectory temp,
        IReadOnlyList<string>? extraSearchRoots = null,
        string? desktop = null,
        string? startMenuPrograms = null)
    {
        return new LauncherScanEnvironment
        {
            UserProfile = temp.Combine("UserProfile"),
            AppData = temp.Combine("AppData"),
            LocalAppData = temp.Combine("LocalAppData"),
            Documents = temp.Combine("Documents"),
            ProgramFiles = temp.Combine("ProgramFiles"),
            ProgramFilesX86 = temp.Combine("ProgramFilesX86"),
            ExeDirectory = temp.Combine("Exe"),
            Desktop = desktop,
            StartMenuPrograms = startMenuPrograms,
            ExtraSearchRoots = extraSearchRoots ?? [],
        };
    }

    private static Task<LauncherScanResult> DetectAsync(LauncherScanEnvironment environment) =>
        new LauncherDetector(environment).DetectAsync();

    private static string CreateDirectory(TempDirectory temp, params string[] parts)
    {
        var path = temp.Combine(parts);
        Directory.CreateDirectory(path);
        return path;
    }

    private static GameDirectorySuggestion FindSuggestion(LauncherScanResult result, string expectedPath) =>
        Assert.Single(result.GameDirectories, suggestion =>
            string.Equals(suggestion.Path, expectedPath, StringComparison.OrdinalIgnoreCase));

    private static void AssertContainsText(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.True(
            actual.Contains(expected, StringComparison.Ordinal),
            $"Expected '{actual}' to contain '{expected}'.");
    }

    [Fact]
    public async Task OfficialLauncherIsDetectedFromLauncherAccounts()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var minecraftDirectory = CreateDirectory(temp, "AppData", ".minecraft");
        temp.CreateFile("AppData/.minecraft/launcher_accounts.json", """{"accounts":{}}""");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Official);
        Assert.Equal("官方启动器", launcher.DisplayName);
        Assert.Equal(minecraftDirectory, launcher.DataDirectory);
        AssertContainsText("launcher_accounts.json", launcher.Evidence);
        AssertContainsText("官方启动器账户数据", launcher.Evidence);

        var suggestion = FindSuggestion(result, minecraftDirectory);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        Assert.Equal(LauncherKind.Official, suggestion.Kind);
        AssertContainsText("官方启动器", suggestion.LauncherName);
        AssertContainsText("通用目录", suggestion.LauncherName);
    }

    [Fact]
    public async Task OfficialLauncherInstallDirectoryIsDetected()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        CreateDirectory(temp, "ProgramFilesX86", "Minecraft Launcher");
        temp.CreateFile("ProgramFilesX86/Minecraft Launcher/MinecraftLauncher.exe", string.Empty);

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Official);
        Assert.Equal(
            temp.Combine("ProgramFilesX86", "Minecraft Launcher", "MinecraftLauncher.exe"),
            launcher.ExecutablePath);
        Assert.Null(launcher.DataDirectory);
        AssertContainsText("Minecraft Launcher", launcher.Evidence);

        var suggestion = FindSuggestion(result, temp.Combine("AppData", ".minecraft"));
        Assert.False(suggestion.Exists);
        Assert.True(suggestion.Recommended);
    }

    [Fact]
    public async Task AppDataMinecraftIsAlwaysSuggested()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);

        var result = await DetectAsync(environment);

        var suggestion = Assert.Single(result.GameDirectories);
        Assert.Equal(temp.Combine("AppData", ".minecraft"), suggestion.Path);
        Assert.False(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        Assert.Equal(LauncherKind.Generic, suggestion.Kind);
        AssertContainsText("通用目录", suggestion.LauncherName);
        AssertContainsText("官方启动器、PCL2、HMCL", suggestion.Note);
        Assert.True(result.ScannedLocations > 0);
    }

    [Fact]
    public async Task Pcl2SetupIniResolvesDollarMinecraftFromLauncherDirectory()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var pclDirectory = CreateDirectory(temp, "AppData", "PCL");
        var minecraftDirectory = CreateDirectory(temp, "AppData", "PCL", ".minecraft");
        temp.CreateFile("AppData/PCL/Setup.ini", "LaunchFolderSelect:$.minecraft\\");

        var javaBinDirectory = CreateDirectory(temp, "AppData", "PCL", "java", "bin");
        var javaPath = temp.Combine("AppData", "PCL", "java", "bin", "java.exe");
        File.WriteAllText(javaPath, string.Empty);
        temp.CreateFile(
            "AppData/PCL/config.json",
            $$"""{"JavaList":[{"Folder":{{JsonSerializer.Serialize(javaBinDirectory)}}}]}""");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Pcl2);
        Assert.Null(launcher.ExecutablePath);
        Assert.Equal(pclDirectory, launcher.DataDirectory);
        AssertContainsText("PCL", launcher.Evidence);
        Assert.Contains(javaPath, result.JavaPaths);

        var suggestion = FindSuggestion(result, minecraftDirectory);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        Assert.Equal(LauncherKind.Pcl2, suggestion.Kind);
        AssertContainsText("PCL2", suggestion.LauncherName);
        AssertContainsText("PCL2 设置中指定的启动文件夹", suggestion.Note);
    }

    [Fact]
    public async Task HmclUserGameDirectoriesAreSuggested()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var gameDirectory = CreateDirectory(temp, "Games", "HMCL-Game");
        var javaPath = temp.Combine("Javas", "jdk-17", "bin", "java.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(javaPath)!);
        File.WriteAllText(javaPath, string.Empty);
        CreateDirectory(temp, "AppData", ".hmcl", "config");
        temp.CreateFile(
            "AppData/.hmcl/config/user-game-directories.json",
            $$"""
            {
              "directories": [
                { "id": "game-directory:1", "path": {{JsonSerializer.Serialize(gameDirectory)}} }
              ]
            }
            """);
        temp.CreateFile(
            "AppData/.hmcl/javaCache.json",
            $$"""{"caches":[{"path":{{JsonSerializer.Serialize(javaPath)}}}]}""");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Hmcl);
        Assert.Equal(temp.Combine("AppData", ".hmcl"), launcher.DataDirectory);
        Assert.Contains(javaPath, result.JavaPaths);

        var suggestion = FindSuggestion(result, gameDirectory);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        Assert.Equal(LauncherKind.Hmcl, suggestion.Kind);
        AssertContainsText("HMCL 配置的游戏目录", suggestion.Note);
    }

    [Fact]
    public async Task HmclLegacyDataRootConfigGameDirIsSuggested()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var gameDirectory = CreateDirectory(temp, "Games", "HMCL-Legacy");
        CreateDirectory(temp, "AppData", ".hmcl");
        temp.CreateFile(
            "AppData/.hmcl/hmcl.json",
            $$"""{"gameDir":{{JsonSerializer.Serialize(gameDirectory)}}}""");

        var result = await DetectAsync(environment);

        Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Hmcl);
        var suggestion = FindSuggestion(result, gameDirectory);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        AssertContainsText("HMCL 旧版配置中的游戏目录", suggestion.Note);
    }

    [Fact]
    public async Task HmclGameSideConfigGameDirIsSuggested()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var gameDirectory = CreateDirectory(temp, "Games", "HMCL-GameSide");
        var oldGameDirectory = CreateDirectory(temp, "AppData", ".minecraft");
        temp.CreateFile(
            "AppData/.minecraft/hmcl.json",
            $$"""{"gameDir":{{JsonSerializer.Serialize(gameDirectory)}}}""");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Hmcl);
        Assert.Null(launcher.DataDirectory);
        AssertContainsText("hmcl.json", launcher.Evidence);

        var suggestion = FindSuggestion(result, gameDirectory);
        Assert.True(suggestion.Recommended);
        AssertContainsText("HMCL 旧版配置中的游戏目录", suggestion.Note);
        Assert.True(FindSuggestion(result, oldGameDirectory).Exists);
    }

    [Fact]
    public async Task PrismInstanceMinecraftDirectoriesAreListedButNotRecommended()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var instanceMinecraft = CreateDirectory(temp, "AppData", "PrismLauncher", "instances", "1.20.1", "minecraft");
        temp.CreateFile("AppData/PrismLauncher/prismlauncher.cfg", "InstanceDir=instances\n");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.PrismLauncher);
        Assert.Equal(temp.Combine("AppData", "PrismLauncher"), launcher.DataDirectory);

        var suggestion = FindSuggestion(result, instanceMinecraft);
        Assert.True(suggestion.Exists);
        Assert.False(suggestion.Recommended);
        Assert.Equal(LauncherKind.PrismLauncher, suggestion.Kind);
        AssertContainsText("PrismLauncher", suggestion.LauncherName);
        AssertContainsText("PrismLauncher 使用自己的实例格式", suggestion.Note);
    }

    [Fact]
    public async Task PrismCustomInstanceDirectoryIsHonored()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var customInstances = temp.Combine("Elsewhere", "prism-instances");
        var instanceMinecraft = Path.Combine(customInstances, "Custom", "minecraft");
        Directory.CreateDirectory(instanceMinecraft);
        CreateDirectory(temp, "AppData", "PrismLauncher");
        temp.CreateFile("AppData/PrismLauncher/prismlauncher.cfg", "InstanceDir=" + customInstances + "\n");

        var result = await DetectAsync(environment);

        var suggestion = FindSuggestion(result, instanceMinecraft);
        Assert.True(suggestion.Exists);
        Assert.False(suggestion.Recommended);
    }

    [Fact]
    public async Task MultiMcInstanceMinecraftDirectoriesAreListedButNotRecommended()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var instanceMinecraft = CreateDirectory(temp, "AppData", "MultiMC", "instances", "Fabulously Optimized", "minecraft");
        temp.CreateFile("AppData/MultiMC/multimc.cfg", "InstanceDir=instances\n");

        var result = await DetectAsync(environment);

        Assert.Single(result.Launchers, item => item.Kind == LauncherKind.MultiMC);
        var suggestion = FindSuggestion(result, instanceMinecraft);
        Assert.True(suggestion.Exists);
        Assert.False(suggestion.Recommended);
        AssertContainsText("MultiMC 使用自己的实例格式", suggestion.Note);
    }

    [Fact]
    public async Task SamePathFromMultipleLaunchersIsMergedIntoSingleSuggestion()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var minecraftDirectory = CreateDirectory(temp, "AppData", ".minecraft");
        temp.CreateFile("AppData/.minecraft/PCL.ini", "Version:1.20.1\n");
        CreateDirectory(temp, "AppData", ".hmcl", "config");
        temp.CreateFile(
            "AppData/.hmcl/config/user-game-directories.json",
            $$"""
            {
              "directories": [
                { "path": {{JsonSerializer.Serialize(minecraftDirectory)}} }
              ]
            }
            """);

        var result = await DetectAsync(environment);

        var matching = result.GameDirectories
            .Where(suggestion => string.Equals(suggestion.Path, minecraftDirectory, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var suggestion = Assert.Single(matching);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        Assert.Null(suggestion.Kind);
        AssertContainsText("PCL2", suggestion.LauncherName);
        AssertContainsText("HMCL", suggestion.LauncherName);
        AssertContainsText("通用目录", suggestion.LauncherName);
        AssertContainsText("PCL.ini", suggestion.Note);
        AssertContainsText("HMCL 配置的游戏目录", suggestion.Note);
    }

    [Fact]
    public async Task CorruptLauncherConfigsDoNotThrowAndAreReported()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        CreateDirectory(temp, "AppData", "PCL");
        temp.CreateFile("AppData/PCL/config.json", "{ this is not valid json");
        CreateDirectory(temp, "AppData", ".hmcl", "config");
        temp.CreateFile("AppData/.hmcl/config/user-game-directories.json", "[[[");
        CreateDirectory(temp, "AppData", "ModrinthApp", "profiles", "broken");
        temp.CreateFile("AppData/ModrinthApp/profiles/broken/profile.json", """{"game_dir":}""");

        var result = await DetectAsync(environment);

        Assert.NotEmpty(result.Notes);
        Assert.Contains(result.Notes, note => note.Contains("PCL2 配置", StringComparison.Ordinal));
        Assert.Contains(result.Notes, note => note.Contains("HMCL 游戏目录配置", StringComparison.Ordinal));
        Assert.Contains(result.Notes, note => note.Contains("Modrinth App 配置", StringComparison.Ordinal));
        Assert.Contains(
            result.GameDirectories,
            suggestion => string.Equals(
                suggestion.Path,
                temp.Combine("AppData", ".minecraft"),
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExtraSearchRootsAreShallowScanned()
    {
        using var temp = new TempDirectory();
        var root = CreateDirectory(temp, "Portable");
        var minecraftDirectory = CreateDirectory(temp, "Portable", ".minecraft");
        CreateDirectory(temp, "Portable", "PCL");
        temp.CreateFile("Portable/PCL/Setup.ini", "LaunchFolderSelect:$.minecraft\\");
        var environment = CreateEnvironment(temp, extraSearchRoots: [root]);

        var result = await DetectAsync(environment);

        Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Pcl2);
        var suggestion = FindSuggestion(result, minecraftDirectory);
        Assert.True(suggestion.Exists);
        Assert.True(suggestion.Recommended);
        AssertContainsText("PCL2", suggestion.LauncherName);
        AssertContainsText("通用目录", suggestion.LauncherName);
    }

    [Fact]
    public async Task MissingExtraSearchRootIsReportedAsANote()
    {
        using var temp = new TempDirectory();
        var missingRoot = temp.Combine("DoesNotExist");
        var environment = CreateEnvironment(temp, extraSearchRoots: [missingRoot]);

        var result = await DetectAsync(environment);

        Assert.Contains(result.Notes, note => note.Contains("额外搜索目录不存在", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModrinthProfileGameDirIsSuggestedAsNotRecommended()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var gameDirectory = CreateDirectory(temp, "Games", "Modrinth");
        CreateDirectory(temp, "AppData", "ModrinthApp", "profiles", "profile-1");
        temp.CreateFile(
            "AppData/ModrinthApp/profiles/profile-1/profile.json",
            $$"""{"game_dir":{{JsonSerializer.Serialize(gameDirectory)}}}""");

        var result = await DetectAsync(environment);

        Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Modrinth);
        var suggestion = FindSuggestion(result, gameDirectory);
        Assert.True(suggestion.Exists);
        Assert.False(suggestion.Recommended);
        AssertContainsText("Modrinth App", suggestion.LauncherName);
        AssertContainsText("Modrinth App 使用自己的实例格式", suggestion.Note);
    }

    [Fact]
    public async Task CurseForgeInstanceMinecraftDirectoryIsListedButNotRecommended()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var instanceMinecraft = CreateDirectory(
            temp,
            "UserProfile",
            "curseforge",
            "minecraft",
            "Instances",
            "All the Mods",
            "minecraft");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.CurseForge);
        Assert.Equal(temp.Combine("UserProfile", "curseforge"), launcher.DataDirectory);
        var suggestion = FindSuggestion(result, instanceMinecraft);
        Assert.True(suggestion.Exists);
        Assert.False(suggestion.Recommended);
        AssertContainsText("CurseForge", suggestion.LauncherName);
        AssertContainsText("CurseForge 使用自己的实例格式", suggestion.Note);
    }

    [Fact]
    public async Task BakaXlInstallationIsDetected()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var dataDirectory = CreateDirectory(temp, "AppData", "BakaXL");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.BakaXl);
        Assert.Equal(dataDirectory, launcher.DataDirectory);
        AssertContainsText("BakaXL", launcher.Evidence);
    }

    [Fact]
    public async Task OfficialMicrosoftStorePackageIsDetected()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        CreateDirectory(temp, "LocalAppData", "Packages", "Microsoft.MinecraftLauncher_8wekyb3d8bbwe");

        var result = await DetectAsync(environment);

        var launcher = Assert.Single(result.Launchers, item => item.Kind == LauncherKind.Official);
        AssertContainsText("Microsoft.MinecraftLauncher", launcher.Evidence);
        AssertContainsText("Microsoft Store", launcher.Evidence);
    }

    [Fact]
    public async Task DocumentsAndExeDirectoryMinecraftAreSuggested()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        var documentsMinecraft = CreateDirectory(temp, "Documents", ".minecraft");
        var exeMinecraft = CreateDirectory(temp, "Exe", ".minecraft");

        var result = await DetectAsync(environment);

        foreach (var expectedPath in new[] { documentsMinecraft, exeMinecraft })
        {
            var suggestion = FindSuggestion(result, expectedPath);
            Assert.True(suggestion.Exists);
            Assert.True(suggestion.Recommended);
            Assert.Equal(LauncherKind.Generic, suggestion.Kind);
            AssertContainsText("通用目录", suggestion.LauncherName);
        }
    }

    [Fact]
    public async Task JavaPathsOnlyContainExistingExecutables()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        CreateDirectory(temp, "AppData", "PCL");
        temp.CreateFile(
            "AppData/PCL/config.json",
            $$"""{"JavaList":[{"Folder":{{JsonSerializer.Serialize(temp.Combine("Missing", "java"))}}}]}""");
        CreateDirectory(temp, "AppData", ".hmcl");
        temp.CreateFile(
            "AppData/.hmcl/javaCache.json",
            $$"""{"caches":[{"path":{{JsonSerializer.Serialize(temp.Combine("Missing", "java.exe"))}}}]}""");

        var result = await DetectAsync(environment);

        Assert.Empty(result.JavaPaths);
    }

    [Fact]
    public async Task UnresolvableLauncherShortcutIsIgnored()
    {
        using var temp = new TempDirectory();
        var startMenu = CreateDirectory(temp, "StartMenu");
        temp.CreateFile("StartMenu/Plain Craft Launcher 2.lnk", "this is not a real shortcut");
        var environment = CreateEnvironment(temp, startMenuPrograms: startMenu);

        var result = await DetectAsync(environment);

        Assert.DoesNotContain(result.Launchers, item => item.Kind == LauncherKind.Pcl2);
    }

    [Fact]
    public async Task DetectAsyncPropagatesCancellation()
    {
        using var temp = new TempDirectory();
        var environment = CreateEnvironment(temp);
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LauncherDetector(environment).DetectAsync(source.Token));
    }
}
