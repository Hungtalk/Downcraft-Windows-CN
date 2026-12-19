# Changelog

All notable changes to DownCraft are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/).

## [1.1.0] - 2026-12-19

### Added

- **Minecraft version channels** — the manifest is now classified into 正式版 / 快照版 / 愚人节版 /
  早期测试版. `install`, `verify` and `list` accept
  `--channel release|snapshot|april-fools|legacy|all` (Chinese names are accepted too) and, without an
  explicit version, pick the newest version of that channel; an explicit version that belongs to
  another channel only produces a warning. April Fools' builds are recognised by a built-in id list
  (9 versions at the time of release). The GUI gained a "版本类型" picker that filters the version
  list and its "共 N 个" counter; the legacy `--snapshot` / `--all` switches still work.
- **Automatic Java detection and completion** — the new `JavaScanner` finds JVMs in the bundled
  `runtime` folder, `JAVA_HOME`, `PATH`, common install locations and vendor registry keys
  (JavaSoft, Adoptium, Azul, BellSoft, Microsoft, …), deduplicates them and probes `java -version`.
  `SelectBest` picks the JVM matching the required major (same major first, then the smallest
  satisfying one) and `RequiredMajor` reads `javaVersion` from the version JSON (8 when absent);
  `JavaRuntimeManager` now reuses the scanner with unchanged behaviour and public API. The GUI shows a
  "Java 运行时（自动补全）" card (detected JVMs with version and source, required Java for the selected
  version, automatic best pick, manual `java.exe`, optional Mojang runtime download). `java --detect`
  prints more detail and the new `downcraft java --for <version>` reports the requirement and the
  recommended local JVM.
- **Launcher detection (read-only, after user confirmation)** — the new `LauncherDetector` scans the
  official launcher, PCL2, HMCL, PrismLauncher, MultiMC, ATLauncher, Modrinth App, CurseForge, BakaXL
  and generic `.minecraft` folders with a depth limit; it writes no files, makes no network calls and
  starts no processes. It reads PCL2 `Setup.ini` / `%APPDATA%\PCL`, HMCL
  `user-game-directories.json` / legacy `hmcl.json`, Prism/MultiMC instance folders and the Java paths
  recorded by launchers. `downcraft launchers [--json]` lists detected launchers, suggested install
  directories (`[存在]` / `[将新建]`) and recorded Java paths; `doctor` gained a launcher section. The
  GUI game-directory card has a "检测启动器…（只读）" button that asks for confirmation and can apply a
  suggested directory with one click.

### Changed

- Unit tests grew from 148 to 245 (47 version-channel, 28 Java-scanner and 22 launcher-detector tests).
- Documentation updated for version channels, Java completion, launcher detection, CLI options,
  architecture and verified scenarios (README, `docs/USAGE.md`, `docs/ARCHITECTURE.md`).

### Fixed

- Legacy versions (Beta / Alpha / early releases) failed to install because libraries such as
  `lwjgl-platform` / `jinput-platform` publish only classifier artifacts: the missing base jar was
  requested as a normal library and the download returned 404. Such natives-only libraries now skip
  the base jar and download only the current platform's classifier, matching the official launcher.

### Known limitations

- April Fools' versions are recognised from a built-in id list; a newly published joke version needs a
  DownCraft update to be classified.
- Launcher detection is read-only and covers only common launchers; PrismLauncher / MultiMC instance
  directories must be imported again inside the launcher.
- Very old versions may need Java 8 to run; DownCraft only places files, the launcher decides the JVM.

## [1.0.0] - 2026-10-29

First public release.

### Added

- **Vanilla installer** — writes a standard `.minecraft` layout: `client.jar`, `libraries`
  (Mojang `rules` filtering, legacy `<1.19` natives extraction), `assets` (index + hashed
  objects, plus legacy `virtual` / `map_to_resources` layouts) and the logging config.
- **Mod loaders**
  - Fabric and Quilt: official profile JSON merged as `versions/<id>/<id>.json` with
    `inheritsFrom`; no JVM required.
  - Forge and NeoForge: official installer executed with a provisioned JVM
    (`--installClient`), including NeoForge 1.20.1's legacy `net.neoforged:forge` coordinates.
  - Installer dependencies (`install_profile.json` libraries + processor classpath) are
    pre-seeded through the mirror chain, and the installer's scratch directory is isolated
    inside the game folder so locked-down `%TEMP%` locations cannot break post-processing.
- **Seven download sites** — Mojang, BMCLAPI, Fabric, Quilt, Forge Maven, NeoForge Maven and
  the Aliyun Maven mirror, described entirely by `sources.json` so new mirrors need no code.
- **Reliable transfers** — latency probing with automatic ordering, per-file mirror fallback,
  `.downcraft-part` resume, SHA-1 + size verification, corrupted-file requeue and a per-(source, kind)
  circuit breaker.
- **Java runtime provisioning** — Mojang Java runtimes (`jre-legacy` … `java-runtime-delta`)
  are downloaded into `runtime/<component>/<platform>/<component>` when no suitable JVM exists.
- **Launcher integration** — a merged `launcher_profiles.json` entry and standard version
  folders that HMCL, PCL2, PrismLauncher and the official launcher can pick up unchanged.
- **CLI `downcraft`** — `install`, `verify` (read-only integrity check), `list`, `loaders`,
  `sources`, `java`, `doctor`.
- **WPF GUI** — single window with live phase/byte/speed progress, coloured log, cancellation
  and one-click verification.
- **Native helper `downcraft_native.dll`** (C++20, static CRT) — SHA-1, CRC-32, ZIP
  parse/extract with zip-slip protection, free-space query; every call has a managed fallback,
  so the product runs without the DLL.
- **Tests and tooling** — 148 xunit.v3 tests on Microsoft.Testing.Platform, `scripts/build.ps1`,
  `scripts/build-native.ps1`, `scripts/publish.ps1`, `scripts/release.ps1`,
  `scripts/smoke-test.ps1`, and CI on `windows-latest`.

### Known limitations

- DownCraft only prepares files: it does not launch the game, manage accounts or install mods.
- Forge/NeoForge require running the official installers (they patch `client.jar`), therefore a
  JVM is needed; without one the tool degrades to placing the launch profile only.
- The native ZIP reader rejects ZIP64 and unusual compression methods; those archives are
  handled by the managed `ZipArchive` fallback instead.
- No built-in proxy UI; system / `HTTP_PROXY` / `HTTPS_PROXY` settings are honoured.

[1.1.0]: https://github.com/Hungtalk/Downcraft-Windows-CN/releases/tag/v1.1.0
[1.0.0]: https://github.com/Hungtalk/Downcraft-Windows-CN/releases/tag/v1.0.0
