using DownCraft.Core.Java;
using DownCraft.Core.Meta;

namespace DownCraft.Tests;

public class JavaScannerTests
{
    private static readonly string ExecutableName = OperatingSystem.IsWindows() ? "java.exe" : "java";

    // ---------------------------------------------------------------- TryParseVersionOutput

    [Theory]
    [InlineData("openjdk version \"25.0.4\" 2026-01-20 LTS\nOpenJDK Runtime Environment (build 25.0.4+7-LTS)", 25, "25.0.4")]
    [InlineData("java version \"1.8.0_392\"\nJava(TM) SE Runtime Environment (build 1.8.0_392-b08)", 8, "1.8.0_392")]
    [InlineData("openjdk version \"17.0.9\" 2023-10-17\nOpenJDK 64-Bit Server VM (build 17.0.9+9, mixed mode)", 17, "17.0.9")]
    [InlineData("openjdk version \"11\" 2026-01-20", 11, "11")]
    [InlineData("openjdk 21.0.2 2024-01-16\nOpenJDK Runtime Environment", 21, "21.0.2")]
    public void TryParseVersionOutputReadsTheReleaseLine(string output, int expectedMajor, string expectedVersion)
    {
        Assert.True(JavaScanner.TryParseVersionOutput(output, out var versionText, out var major));
        Assert.Equal(expectedMajor, major);
        Assert.Equal(expectedVersion, versionText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("command not found")]
    [InlineData("Unable to locate a Java Runtime.")]
    [InlineData("错误：找不到指定的文件")]
    public void TryParseVersionOutputRejectsTextWithoutAVersion(string output)
    {
        Assert.False(JavaScanner.TryParseVersionOutput(output, out var versionText, out var major));
        Assert.Null(versionText);
        Assert.Equal(0, major);
    }

    // ---------------------------------------------------------------- RequiredMajor

    [Fact]
    public void RequiredMajorUsesTheJavaVersionOfTheProfile()
    {
        var meta = new VersionMeta { JavaVersion = new JavaVersionRef { MajorVersion = 17 } };

        Assert.Equal(17, JavaScanner.RequiredMajor(meta));
    }

    [Fact]
    public void RequiredMajorFallsBackToJava8WithoutAJavaVersionBlock()
    {
        Assert.Equal(8, JavaScanner.RequiredMajor(new VersionMeta()));
        Assert.Equal(8, JavaScanner.RequiredMajor(null));
    }

    [Fact]
    public void RequiredMajorFallsBackToJava8WhenTheMajorVersionIsMissing()
    {
        var meta = new VersionMeta { JavaVersion = new JavaVersionRef() };
        Assert.Equal(8, JavaScanner.RequiredMajor(meta));

        meta.JavaVersion.MajorVersion = 0;
        Assert.Equal(8, JavaScanner.RequiredMajor(meta));
    }

    // ---------------------------------------------------------------- SelectBest

    [Theory]
    [InlineData(17, 17)]
    [InlineData(21, 21)]
    public void SelectBestPrefersTheExactRequiredMajor(int requiredMajor, int expectedMajor)
    {
        var best = JavaScanner.SelectBest([Java(17), Java(21)], requiredMajor);

        Assert.NotNull(best);
        Assert.Equal(expectedMajor, best!.MajorVersion);
    }

    [Fact]
    public void SelectBestPrefersTheExactMajorOverANewerOne()
    {
        var best = JavaScanner.SelectBest([Java(21), Java(17)], 17);

        Assert.NotNull(best);
        Assert.Equal(17, best!.MajorVersion);
    }

    [Fact]
    public void SelectBestPicksTheSmallestMajorAboveTheRequirement()
    {
        var best = JavaScanner.SelectBest([Java(25), Java(21)], 17);

        Assert.NotNull(best);
        Assert.Equal(21, best!.MajorVersion);
    }

    [Fact]
    public void SelectBestReturnsNullWhenNothingSatisfiesTheRequirement()
    {
        Assert.Null(JavaScanner.SelectBest([Java(8), Java(17)], 21));
    }

    [Fact]
    public void SelectBestReturnsNullForAnEmptyList()
    {
        Assert.Null(JavaScanner.SelectBest([], 17));
    }

    [Fact]
    public void SelectBestPrefersTheNewestPatchOfTheExactMajor()
    {
        var best = JavaScanner.SelectBest([Java(17, "17.0.9"), Java(17, "17.0.10")], 17);

        Assert.NotNull(best);
        Assert.Equal("17.0.10", best!.VersionText);
    }

    [Fact]
    public void SelectBestPrefersTheNewestPatchAmongTheSmallestSatisfyingMajor()
    {
        var best = JavaScanner.SelectBest([Java(21, "21.0.1"), Java(25), Java(21, "21.0.10")], 17);

        Assert.NotNull(best);
        Assert.Equal(21, best!.MajorVersion);
        Assert.Equal("21.0.10", best.VersionText);
    }

    // ---------------------------------------------------------------- EnumerateCandidates

    [Fact]
    public void EnumerateCandidatesFindsTheJavaExecutableOfABundledRuntime()
    {
        using var temp = new TempDirectory();
        var bundledJava = CreateFakeJava(temp.Combine("runtime", "java-runtime-gamma", "windows-x64", "java-runtime-gamma", "bin"));

        var candidates = new JavaScanner(temp.Combine("runtime")).EnumerateCandidates();

        Assert.Contains(bundledJava, candidates);
        Assert.Equal(1, candidates.Count(candidate => PathsEqual(candidate, bundledJava)));
    }

    [Fact]
    public void EnumerateCandidatesIgnoresBundledExecutablesOutsideBinDirectories()
    {
        using var temp = new TempDirectory();
        var runtime = temp.Combine("runtime");
        var proper = CreateFakeJava(Path.Combine(runtime, "java-runtime-gamma", "bin"));
        var stray = CreateFakeJava(Path.Combine(runtime, "stray"));

        var candidates = new JavaScanner(runtime).EnumerateCandidates();

        Assert.Contains(proper, candidates);
        Assert.DoesNotContain(stray, candidates);
    }

    [Fact]
    public void EnumerateCandidatesToleratesAMissingBundledRuntimeDirectory()
    {
        using var temp = new TempDirectory();

        var candidates = new JavaScanner(temp.Combine("runtime", "missing")).EnumerateCandidates();

        Assert.DoesNotContain(candidates, candidate => candidate.StartsWith(temp.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EnumerateCandidatesIncludesExplicitAndExtraPathsAndDeduplicatesThem()
    {
        using var temp = new TempDirectory();
        var explicitJava = CreateFakeJava(temp.Combine("jdk-17", "bin"));
        var extraJava = CreateFakeJava(temp.Combine("jdk-21", "bin"));
        var missingJava = temp.Combine("jdk-8", "bin", ExecutableName);

        var candidates = new JavaScanner().EnumerateCandidates(explicitJava, [extraJava, explicitJava, missingJava]);

        Assert.Contains(explicitJava, candidates);
        Assert.Contains(extraJava, candidates);
        Assert.DoesNotContain(missingJava, candidates);
        Assert.Equal(1, candidates.Count(candidate => PathsEqual(candidate, explicitJava)));
    }

    [Fact]
    public void EnumerateCandidatesOnlyReturnsExistingFiles()
    {
        var candidates = new JavaScanner().EnumerateCandidates();

        Assert.All(candidates, candidate => Assert.True(File.Exists(candidate), $"候选路径不存在：{candidate}"));
    }

    // ---------------------------------------------------------------- ScanAsync

    [Fact]
    public async Task ScanAsyncHonorsAnAlreadyCancelledToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => new JavaScanner().ScanAsync(cancellationToken: cancellation.Token));
    }

    // ---------------------------------------------------------------- JavaInstallation

    [Fact]
    public void JavaInstallationKeepsItsPublicShapeAndDescription()
    {
        var installation = new JavaInstallation(@"C:\fake\jdk-17\bin\java.exe", 17, "17.0.9", IsBundled: true);

        Assert.Equal(@"C:\fake\jdk-17\bin\java.exe", installation.Path);
        Assert.Equal(17, installation.MajorVersion);
        Assert.Equal("17.0.9", installation.VersionText);
        Assert.True(installation.IsBundled);
        Assert.Equal(@"Java 17（内置）C:\fake\jdk-17\bin\java.exe", installation.ToString());
    }

    // ---------------------------------------------------------------- helpers

    private static JavaInstallation Java(int major, string? versionText = null) =>
        new($@"C:\fake\jdk-{major}-{versionText ?? "any"}\bin\{ExecutableName}", major, versionText, IsBundled: false);

    private static string CreateFakeJava(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ExecutableName);
        File.WriteAllText(path, "not a real java executable");
        return path;
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}
