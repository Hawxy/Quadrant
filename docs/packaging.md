# Packaging and updates

Quadrant ships as a [Velopack](https://velopack.io) package per architecture, published to GitHub releases on `Hawxy/Quadrant`. Installed apps update themselves from there, and bring the Quadrant service along. It follows the same approach as Awizzy, with a few changes for the service.

## What a package holds

`eng/Package.ps1` publishes `src/Quadrant.Client` for one runtime (`win-x64` or `win-arm64`) and packs the folder with `vpk`.

- **The shell.** `Quadrant.exe` and its files, self-contained: the .NET runtime and the Windows App SDK runtime (`WindowsAppSDKSelfContained`) are in the folder, so installing needs neither. `EnableMsixTooling` puts `Quadrant.pri`, which holds the compiled XAML, in the publish folder; without it the published app crashes at start. These properties apply only when publishing (`_IsPublishing`), so development builds are unchanged.
- **`Host\`.** The `PublishHost` target in `Quadrant.Client.csproj` publishes the agent and the service with NativeAOT for the same runtime: `Quadrant.Host.Agent.exe`, `Quadrant.Host.Service.exe`, `msquic.dll`, `D3D12\` and `appsettings.json`. The service's install copies this folder to Program Files, and NativeAOT means the SYSTEM service needs no .NET install. The target fails the publish if the Host folder is not NativeAOT or a file the app needs is missing. The Host projects are referenced with `Private="false"`, so none of their files land beside `Quadrant.exe`.
- **The logo.** `assets/Quadrant.svg` is the source; `dotnet run eng/Logo.cs` renders it into `assets/Quadrant.ico` (16 to 256 pixels) and `assets/Quadrant.png` (512 pixels), both checked in. Every exe embeds the icon (`ApplicationIcon`, from `QuadrantIcon` in `Directory.Build.props`), which stream windows load for their window class. The shell sets it on its window and shows the PNG in its title bar and About card, and `vpk pack --icon` gives it to Setup.exe.
- **Symbols.** Velopack leaves `.pdb` files out of packages, so the script moves them to `Quadrant-<version>-<runtime>-symbols.zip`, which the release attaches.

`vpk pack` writes `artifacts\package\<runtime>\releases`:

- `QuadrantApp-<runtime>-Setup.exe`, the installer;
- `QuadrantApp-<runtime>-Portable.zip`;
- the full package, plus a delta package when the previous release's packages are already in the folder;
- the channel's feed files (`releases.<runtime>.json`, `assets.<runtime>.json`, `RELEASES-<runtime>`).

The pack id is `QuadrantApp`, so the app installs per user to `%LocalAppData%\QuadrantApp`, with Start menu and desktop shortcuts. It is not `Quadrant`, because `%LocalAppData%\Quadrant` holds the client's and the host's data (settings, pairings), and Velopack deletes its install folder on uninstall.

Each runtime is its own channel (`win-x64`, `win-arm64`). An installed app reads its channel from its own package, so the x64 and Arm builds each find their own updates in the same release.

### Building one locally

```bash
pwsh ./eng/Package.ps1 -Version 0.1.0 -Runtime win-x64
```

The script restores `vpk` from the repository's tool manifest (`.config/dotnet-tools.json`), whose version matches the `Velopack` package's.

NativeAOT needs Visual Studio's C++ workload. Packaging `win-arm64` on an x64 PC also needs the C++ ARM64 build tools (`Microsoft.VisualStudio.Component.VC.Tools.ARM64`). GitHub's `windows-latest` image has both.

## Versions and releases

- `Directory.Build.props` sets `Version` to `0.1.0` for local builds. A release sets it from the tag (`-p:Version`), so every assembly and exe in the package carries the release's version, and the shell shows it in Settings.
- **To release,** tag a commit `vX.Y.Z` and push the tag. `.github/workflows/release.yml` then runs these jobs:
  1. A version job checks the tag and derives the version once.
  2. One package job per runtime, both on `windows-latest`. It downloads the previous release's packages (`vpk download github`) so the new one gets a delta, then runs `eng/Package.ps1`.
  3. A release job. It uploads both channels to one GitHub release named "Quadrant X.Y.Z", the second merging into the release the first created, then attaches the symbols zips.
- **Prereleases.** A tag with a suffix (`v0.3.0-beta.1`) makes a prerelease. Installed apps never update to a prerelease; install one from its Setup.exe.
- **The repository must be public.** The app reads releases without a token.
- **CI.** `.github/workflows/ci.yml` builds and tests the solution on every push and pull request, natively on both x64 (`windows-latest`) and Arm64 (`windows-11-arm`). Tests that need a GPU, a monitor or the AV1 Video Extension skip themselves on the runner. Packaging runs only in the release workflow, when a new tag is pushed.
- **Signing.** Releases are unsigned, as Awizzy's are, so SmartScreen warns on the first run of Setup.exe. Signing can be added to the package step later through `vpk pack --signParams` (signtool) or `--azureTrustedSignFile`.

## How the app updates itself

`AppUpdates` (in `Quadrant.Client.Core/Updates`) holds the logic and is unit tested against a fake feed. `VelopackFeed` (in the shell) is the real feed: Velopack's `UpdateManager` on `GithubSource`, with prereleases left out.

- **Checks.** The shell checks when it opens and every 4 hours.
  - A build that was not installed by Velopack (a development build, or `dotnet run`) never checks. Settings says so.
  - A failed check is shown only in Settings. One that fails after a release was found keeps offering that release.
- **The offer.** A release found shows a bar over every page, "Quadrant X.Y.Z is ready to install", with Update and restart.
  - Closing the bar dismisses that release until a newer one appears.
  - Settings, under About, shows the running version, the update's state and download progress, Check for updates, and Update and restart.
- **Update and restart.**
  1. If a stream is running, as a client or to a client of this PC's agent, the shell asks first, since restarting ends it.
  2. It downloads the release (a delta when Velopack can use one), with progress in the bar.
  3. It shuts down as it does on closing: it saves the settings, stops its own agent and disconnects.
  4. Velopack replaces the app and starts it again.

  A failed download leaves the release offered, with the reason in Settings.
- **Later restarts.** A release that was downloaded but not restarted into installs the next time Quadrant starts, since `VelopackApp` applies a pending update at startup.
- **Velopack's hooks.** `Program.Main` runs `VelopackApp.Build().Run()` before the XAML app starts, as Velopack requires, so the project defines `DISABLE_XAML_GENERATED_MAIN` and calls the generated `XamlGeneratedMain` itself.

## Updating the Quadrant service

The service runs as SYSTEM from `%ProgramFiles%\Quadrant\Host`, which only administrators can change. It never updates itself from the app's folder, since `%LocalAppData%\QuadrantApp` is writable by the user, and anything the user can write must not become code that runs as SYSTEM. An update therefore runs the service's `install` from the app's new `Host` folder, as an administrator, which replaces the Program Files copy and keeps the service's settings and pairings (see [host.md](host.md#installing-and-steering-the-service)).

- **Finding a difference.** `ServiceHost.NeedsUpdate` asks `ServiceFiles.Differ` whether any file of the app's `Host` folder is missing from the install, or has other contents. The install copies each file with its time, so a file of the same size and time is the same. Otherwise contents decide, since an app update writes every file again. It leaves out logs, `*.runtimeconfig.dev.json`, and files only the install has.
- **After an update the user chose.** If the service is installed, Update and restart starts the new app with `--update-service`. When the new app finds the service out of date, it runs the update straight away: one UAC prompt, right after the restart.
- **Otherwise,** after an update installed at startup, or a declined prompt, the shell warns that the service runs another version. The "Update the service" card on Share this PC stays until it is updated.

## Uninstalling

Removing Quadrant in Settings > Apps runs Velopack's uninstall hook first (`ServiceHost.RemoveBeforeUninstall`). If the service is installed, the hook removes it through a UAC prompt.

- The hook runs a copy of `Quadrant.Host.Service.exe uninstall` from the temporary folder, since the uninstall deletes the app's `Host` folder. The NativeAOT exe needs no other file.
- Velopack ends the hook after 30 seconds, so it waits at most 25 for the service's uninstall.
- A declined prompt leaves the service installed and working. It can still be removed from an elevated prompt with `"%ProgramFiles%\Quadrant\Host\Quadrant.Host.Service.exe" uninstall`, which leaves its own folder behind.

The data folders stay: `%LocalAppData%\Quadrant` (the client's and the user agent's) and `%ProgramData%\Quadrant` (the service's), so reinstalling keeps every pairing.

## Not verified yet

These need a public repository, a release or a test machine:

- the workflows themselves;
- an arm64 package, which needs the C++ ARM64 build tools that this development PC lacks;
- installing with Setup.exe, an update from one release to the next, the `--update-service` restart, and the uninstall hook with the service installed.

Verified so far: the x64 package builds, and its published app starts.
