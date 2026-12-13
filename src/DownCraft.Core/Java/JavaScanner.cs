using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DownCraft.Core.Diagnostics;
using DownCraft.Core.Meta;
using DownCraft.Core.Util;
using Microsoft.Win32;

namespace DownCraft.Core.Java;

/// <summary>A usable JVM installation.</summary>
public sealed record JavaInstallation(string Path, int MajorVersion, string? VersionText, bool IsBundled)
{
    public override string ToString() => $"Java {MajorVersion}（{(IsBundled ? "内置" : "系统")}）{Path}";
}

/// <summary>
/// Discovers the JVMs installed on this machine and interprets <c>java -version</c>. Scanning is kept
/// out of <see cref="JavaRuntimeManager"/> so the version parsing and the "best Java for this
/// Minecraft version" rules can be unit tested without a real JVM.
/// </summary>
public sealed partial class JavaScanner
{
    /// <summary>Timeout for one <c>java -version</c> probe.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How deep the registry walk goes below a known vendor key (for example <c>JDK\17.0.9</c>).</summary>
    private const int RegistryDepth = 2;

    /// <summary>Registry keys (under <c>HKLM/HKCU\SOFTWARE</c>) that vendors use to publish a Java home.</summary>
    private static readonly string[] RegistryRoots =
    [
        @"JavaSoft\JDK",
        @"JavaSoft\JRE",
        @"JavaSoft\Java Development Kit",
        @"JavaSoft\Java Runtime Environment",
        @"Eclipse Adoptium\JDK",
        @"Eclipse Adoptium\JRE",
        @"Eclipse Foundation\JDK",
        @"Eclipse Foundation\JRE",
        @"Azul Systems\Zulu",
        @"BellSoft\LibericaJDK",
        @"BellSoft\LibericaJRE",
        @"Microsoft\JDK",
        @"Microsoft\JRE",
    ];

    /// <summary>Value names that vendors use for the installation root (or its <c>bin</c> directory).</summary>
    private static readonly string[] RegistryValueNames = ["JavaHome", "Home", "InstallationPath", "Path"];

    /// <summary>Folders below Program Files / LocalAppData that commonly contain a JDK/JRE.</summary>
    private static readonly string[] InstallRootNames =
    [
        "Java",
        "Eclipse Adoptium",
        "Eclipse Foundation",
        "Microsoft",
        "Zulu",
        "BellSoft",
        "Amazon Corretto",
        "Semeru",
    ];

    private readonly string? _bundledRuntimeDir;
    private readonly string _executableName = OperatingSystem.IsWindows() ? "java.exe" : "java";

    /// <param name="bundledRuntimeDir">
    /// The game folder's <c>runtime</c> directory (Mojang Java runtimes are provisioned below it), or
    /// <c>null</c> when no bundled runtime can exist.
    /// </param>
    public JavaScanner(string? bundledRuntimeDir = null)
    {
        _bundledRuntimeDir = string.IsNullOrWhiteSpace(bundledRuntimeDir) ? null : bundledRuntimeDir;
    }

    /// <summary>
    /// Enumerates candidate <c>java.exe</c> paths: the explicit path, bundled runtimes below
    /// <c>bundledRuntimeDir</c>, <c>JAVA_HOME</c>, <c>PATH</c>, the usual Windows install roots, the
    /// JavaSoft/vendor registry keys and finally any extra paths. Only existing files are returned
    /// and duplicates (case-insensitive, full path) are removed.
    /// </summary>
    public IReadOnlyList<string> EnumerateCandidates(string? explicitJavaPath = null, IEnumerable<string>? extraJavaPaths = null)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddCandidate(candidates, seen, explicitJavaPath);

        if (_bundledRuntimeDir is not null)
        {
            foreach (var bundled in EnumerateBundledRuntimes())
            {
                AddCandidate(candidates, seen, bundled);
            }
        }

        AddCandidate(candidates, seen, JavaHomeExecutable());

        foreach (var onPath in EnumerateOnPath())
        {
            AddCandidate(candidates, seen, onPath);
        }

        foreach (var installed in EnumerateInstalledRoots())
        {
            AddCandidate(candidates, seen, installed);
        }

        foreach (var registryValue in EnumerateRegistryJavaHomes())
        {
            AddRegistryCandidate(candidates, seen, registryValue);
        }

        if (extraJavaPaths is not null)
        {
            foreach (var extra in extraJavaPaths)
            {
                AddCandidate(candidates, seen, extra);
            }
        }

        return candidates;
    }

    /// <summary>
    /// Probes every candidate with <c>java -version</c> and returns the installations whose major
    /// version is at least <paramref name="minimumMajor"/>. Unusable candidates (missing file,
    /// launch failure, unparsable output, timeout) are skipped and only logged at debug level.
    /// </summary>
    public async Task<IReadOnlyList<JavaInstallation>> ScanAsync(
        int minimumMajor = 8,
        string? explicitJavaPath = null,
        IEnumerable<string>? extraJavaPaths = null,
        IReporter? reporter = null,
        CancellationToken cancellationToken = default)
    {
        reporter ??= NullReporter.Instance;
        cancellationToken.ThrowIfCancellationRequested();

        var found = new List<JavaInstallation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in EnumerateCandidates(explicitJavaPath, extraJavaPaths))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var installation = await ProbeAsync(candidate, reporter, cancellationToken).ConfigureAwait(false);
            if (installation is null)
            {
                continue;
            }

            if (installation.MajorVersion < minimumMajor)
            {
                reporter.Debug($"跳过 Java {installation.MajorVersion}（需要 {minimumMajor}+）：{candidate}", "java");
                continue;
            }

            if (seen.Add(installation.Path))
            {
                found.Add(installation);
            }
        }

        return found;
    }

    /// <summary>
    /// Selects the best Java for a version that requires <paramref name="requiredMajor"/>. A JVM
    /// whose major version is exactly the requirement wins (the newest patch of that major), then the
    /// smallest major above it is used, so Java 8 is not forced to run on Java 25. Returns
    /// <c>null</c> when nothing satisfies the requirement.
    /// </summary>
    public static JavaInstallation? SelectBest(IReadOnlyList<JavaInstallation> installations, int requiredMajor)
    {
        if (installations is null || installations.Count == 0)
        {
            return null;
        }

        JavaInstallation? exact = null;
        JavaInstallation? above = null;
        foreach (var installation in installations)
        {
            if (installation is null)
            {
                continue;
            }

            if (installation.MajorVersion == requiredMajor)
            {
                if (exact is null || CompareVersionTexts(installation.VersionText, exact.VersionText) > 0)
                {
                    exact = installation;
                }
            }
            else if (installation.MajorVersion > requiredMajor)
            {
                if (above is null)
                {
                    above = installation;
                    continue;
                }

                var majorComparison = installation.MajorVersion.CompareTo(above.MajorVersion);
                if (majorComparison < 0 || (majorComparison == 0 && CompareVersionTexts(installation.VersionText, above.VersionText) > 0))
                {
                    above = installation;
                }
            }
        }

        return exact ?? above;
    }

    /// <summary>
    /// The Java major version required by a version JSON. Profiles without a <c>javaVersion</c> block
    /// (old/original releases) need Java 8, the lowest version modern launchers support.
    /// </summary>
    public static int RequiredMajor(VersionMeta? meta)
    {
        var majorVersion = meta?.JavaVersion?.MajorVersion;
        return majorVersion is > 0 ? majorVersion.Value : 8;
    }

    /// <summary>
    /// Parses the <c>version "..."</c> fragment of <c>java -version</c> output. Legacy version strings
    /// such as <c>1.8.0_392</c> are reported as Java 8.
    /// </summary>
    public static bool TryParseVersionOutput(string text, out string? versionText, out int major)
    {
        versionText = null;
        major = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var quoted = QuotedVersionRegex().Match(text);
        var candidate = quoted.Success ? quoted.Groups["Version"].Value.Trim() : null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            // Some builds (and `java -version` reimplementations) omit the quotes.
            var token = VersionTokenRegex().Match(text);
            if (token.Success)
            {
                candidate = token.Value;
            }
            else
            {
                var bareMajor = BareMajorTokenRegex().Match(text);
                if (!bareMajor.Success)
                {
                    return false;
                }

                candidate = bareMajor.Value;
            }
        }

        if (!TryParseMajor(candidate, out major))
        {
            return false;
        }

        versionText = candidate;
        return true;
    }

    private async Task<JavaInstallation?> ProbeAsync(string javaPath, IReporter reporter, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner
            .CaptureAsync(javaPath, ["-version"], ProbeTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success)
        {
            reporter.Debug($"跳过 Java 候选（启动失败或超时）：{javaPath}", "java");
            return null;
        }

        if (!TryParseVersionOutput(result.Combined, out var versionText, out var major))
        {
            reporter.Debug($"跳过 Java 候选（无法解析版本输出）：{javaPath}", "java");
            return null;
        }

        return new JavaInstallation(javaPath, major, versionText, IsBundledPath(javaPath));
    }

    private bool IsBundledPath(string javaPath)
    {
        if (_bundledRuntimeDir is null)
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(_bundledRuntimeDir);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
            {
                root += Path.DirectorySeparatorChar;
            }

            return Path.GetFullPath(javaPath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private string? JavaHomeExecutable()
    {
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (string.IsNullOrWhiteSpace(javaHome))
        {
            return null;
        }

        try
        {
            return Path.Combine(javaHome.Trim().Trim('"'), "bin", _executableName);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private IEnumerable<string> EnumerateBundledRuntimes()
    {
        if (_bundledRuntimeDir is null)
        {
            yield break;
        }

        foreach (var path in FindExecutables(_bundledRuntimeDir, _executableName))
        {
            if (IsInsideBinDirectory(path))
            {
                yield return path;
            }
        }
    }

    private IEnumerable<string> EnumerateOnPath()
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            yield break;
        }

        foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmed = directory.Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            string candidate;
            try
            {
                candidate = Path.Combine(trimmed, _executableName);
            }
            catch (ArgumentException)
            {
                continue;
            }

            yield return candidate;
        }
    }

    private IEnumerable<string> EnumerateInstalledRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        string[] baseDirectories =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ];

        var roots = new List<string>();
        foreach (var baseDirectory in baseDirectories)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                continue;
            }

            foreach (var name in InstallRootNames)
            {
                roots.Add(Path.Combine(baseDirectory, name));
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(Path.Combine(localAppData, "Programs", "Eclipse Adoptium"));
            roots.Add(Path.Combine(localAppData, "Programs", "Eclipse Foundation"));
            roots.Add(Path.Combine(localAppData, "Programs", "Java"));
        }

        // IntelliJ IDEA and friends download JDKs into the user profile.
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            roots.Add(Path.Combine(userProfile, ".jdks"));
        }

        foreach (var root in roots)
        {
            foreach (var candidate in FindExecutables(root, _executableName))
            {
                if (IsInsideBinDirectory(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static IReadOnlyList<string> EnumerateRegistryJavaHomes()
    {
        var homes = new List<string>();
        CollectRegistryJavaHomes(homes);
        return homes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectRegistryJavaHomes(List<string> homes)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RegistryHive[] hives = [RegistryHive.LocalMachine, RegistryHive.CurrentUser];
        RegistryView[] views = [RegistryView.Registry64, RegistryView.Registry32];
        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                RegistryKey? baseKey = null;
                try
                {
                    baseKey = RegistryKey.OpenBaseKey(hive, view);
                }
                catch
                {
                    // Missing hive or an unsupported registry view (32-bit Windows) is not fatal.
                }

                if (baseKey is null)
                {
                    continue;
                }

                using (baseKey)
                {
                    foreach (var root in RegistryRoots)
                    {
                        try
                        {
                            using var key = baseKey.OpenSubKey(root);
                            if (key is not null)
                            {
                                CollectRegistryJavaHomeValues(key, homes, depth: 0);
                            }
                        }
                        catch
                        {
                            // Best effort: one unreadable key must not abort detection.
                        }
                    }
                }
            }
        }
    }

    private static void CollectRegistryJavaHomeValues(RegistryKey key, List<string> homes, int depth)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var valueName in RegistryValueNames)
        {
            try
            {
                if (key.GetValue(valueName) is string { Length: > 0 } value)
                {
                    homes.Add(value);
                }
            }
            catch
            {
                // Ignore unreadable or malformed values.
            }
        }

        if (depth >= RegistryDepth)
        {
            return;
        }

        string[] subKeyNames;
        try
        {
            subKeyNames = key.GetSubKeyNames();
        }
        catch
        {
            return;
        }

        foreach (var name in subKeyNames)
        {
            try
            {
                using var subKey = key.OpenSubKey(name);
                if (subKey is not null)
                {
                    CollectRegistryJavaHomeValues(subKey, homes, depth + 1);
                }
            }
            catch
            {
                // Ignore one unreadable sub key.
            }
        }
    }

    private void AddRegistryCandidate(List<string> candidates, HashSet<string> seen, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        // The value may be a Java home, a bin directory or the executable itself.
        AddCandidate(candidates, seen, value);
        try
        {
            AddCandidate(candidates, seen, Path.Combine(value, _executableName));
            AddCandidate(candidates, seen, Path.Combine(value, "bin", _executableName));
        }
        catch (ArgumentException)
        {
            // Malformed registry value (for example illegal path characters): ignore it.
        }
    }

    private static void AddCandidate(List<string> candidates, HashSet<string> seen, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            return;
        }

        try
        {
            if (!File.Exists(fullPath))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return;
        }

        if (seen.Add(fullPath))
        {
            candidates.Add(fullPath);
        }
    }

    private static IReadOnlyList<string> FindExecutables(string root, string executableName)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return [];
            }

            return Directory.GetFiles(root, executableName, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MatchType = MatchType.Simple,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static bool IsInsideBinDirectory(string executablePath)
    {
        try
        {
            return string.Equals(Path.GetFileName(Path.GetDirectoryName(executablePath)), "bin", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryParseMajor(string versionText, out int major)
    {
        major = 0;

        var dotted = VersionTokenRegex().Match(versionText);
        if (dotted.Success)
        {
            var parts = dotted.Value.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) && first > 0)
            {
                // Legacy scheme "1.8.0" means Java 8.
                if (first == 1 && parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var legacy) && legacy > 1)
                {
                    major = legacy;
                    return true;
                }

                major = first;
                return true;
            }
        }

        var bare = BareMajorTokenRegex().Match(versionText);
        return bare.Success
            && int.TryParse(bare.Value, NumberStyles.None, CultureInfo.InvariantCulture, out major)
            && major > 0;
    }

    private static int CompareVersionTexts(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left))
        {
            return string.IsNullOrWhiteSpace(right) ? 0 : -1;
        }

        if (string.IsNullOrWhiteSpace(right))
        {
            return 1;
        }

        var leftParts = ParseVersionParts(left);
        var rightParts = ParseVersionParts(right);
        var count = Math.Max(leftParts.Length, rightParts.Length);
        for (var index = 0; index < count; index++)
        {
            var leftPart = index < leftParts.Length ? leftParts[index] : 0;
            var rightPart = index < rightParts.Length ? rightParts[index] : 0;
            if (leftPart != rightPart)
            {
                return leftPart.CompareTo(rightPart);
            }
        }

        return 0;
    }

    private static long[] ParseVersionParts(string text)
    {
        var matches = NumberRegex().Matches(text);
        var parts = new long[matches.Count];
        for (var index = 0; index < matches.Count; index++)
        {
            parts[index] = long.TryParse(matches[index].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        }

        // Normalise the legacy scheme so "1.8.0_392" and "8.0.392" compare correctly.
        if (parts.Length >= 2 && parts[0] == 1 && parts[1] > 1)
        {
            return parts[1..];
        }

        return parts;
    }

    [GeneratedRegex("""(?i)\bversion\s+["“](?<Version>[^"”\s]+)["”]""")]
    private static partial Regex QuotedVersionRegex();

    [GeneratedRegex(@"(?<![\d.])(\d{1,3}(?:\.\d+)+)")]
    private static partial Regex VersionTokenRegex();

    [GeneratedRegex(@"(?<![\d.])(\d{1,3})(?![\d.])")]
    private static partial Regex BareMajorTokenRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
