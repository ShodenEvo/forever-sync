# Forever Sync

Forever Sync copies a WoW Forever account's character and addon settings between Windows PCs. Each Forever Sync login has its own cloud storage. Sign in with the same username on the computers you want to sync.

**Forever Sync 1.2.0 for Windows x64.** Choose the installer, portable ZIP, or standalone EXE. These builds are unsigned. Malwarebytes flagged the desktop test DLL as `MachineLearning/Anomalous.96%`, and the detection remains unresolved. [Downloads and SHA-256 checksums](https://github.com/ShodenEvo/forever-sync/releases/tag/v1.2.0)

The project page includes the setup guide, Windows editions, backup locations, and release status. Forever Sync is licensed under MIT. [Project page](https://shodenevo.github.io/forever-sync/) · [MIT license](LICENSE)

## First use

1. The Windows client connects to the EITS-hosted sync service. If you maintain your own deployment, follow [the hosting guide](backend/HOSTING.md).
2. Choose the installer or portable edition for each x64 Windows PC. Both include the .NET runtime.
3. Choose **Create an account** on the first PC. On the others, choose **Sign in**. These credentials belong to Forever Sync. Use a separate password from your game account.
4. Close WoW Forever. The app looks for `E:\Games\World of Warcraft\_forever_\WTF` and common WoW install locations. Use **Browse** for a different location. You can select the game root, `_forever_`, or `WTF`.
5. In version 1.3.0, choose **Entire WTF folder** and **Upload from this PC** on the PC with the settings you want to keep.
6. On the other PC, use version 1.3.0 or later, select **Entire WTF folder** and choose **Download to this PC**. Confirm the replacement of all local accounts and game settings. Open WoW after the download finishes.

Older single-account snapshots remain available under **Restore older account copy**. Restore one if needed before your first whole-folder upload. The app shows the cloud revision, upload time, source PC and compressed size. **Refresh** checks for changes from another PC. If two PCs upload against the same revision, the first upload succeeds and the second PC must refresh.

Starting with 1.1.1, the upload bar shows the percentage, the amount of archive data sent, and the amount remaining. Once the counter reaches zero remaining, the app waits for the server to confirm the new cloud revision.

## Windows editions

Version 1.2.0 shows the running version in the sidebar. **Check for updates** looks for the latest stable GitHub release. **Notify me** checks on startup and daily while the app is running. Choose **Install when idle** to download and apply a verified update after any active sync finishes, or **Manual checks only** to turn off automatic checks.

The updater checks the download size and SHA-256 digest published by GitHub. The installed edition opens Windows Installer and closes Forever Sync. The portable and standalone editions replace the executable in its current folder, keep the previous executable as `ForeverSync.exe.previous`, and offer **Restart Forever Sync**. The portable `Data` folder stays in place. Versions before 1.2.0 need one manual upgrade to get the updater.

- **Installer** — Open `ForeverSync-Setup-x64.msi`, then launch **Forever Sync** from Start. It installs for the current Windows user. To uninstall, open **Settings → Apps → Installed apps**. Your settings and game backups are preserved.
- **Portable** — Extract **all** of `ForeverSync-Portable-x64.zip` into a writable folder, then open `ForeverSync.exe`. Keep `portable.flag` next to it. The app stores preferences in the adjacent `Data` folder. To update, exit the app and extract the new ZIP into the same folder. Sign in again when moving to a different PC or Windows user. Windows protects saved credentials for the original user.
- The standalone `ForeverSync.exe` continues to use the same profile as the installed edition, under `%LOCALAPPDATA%\ForeverSync`.

## Close to the system tray

Press **×** or **Alt+F4** and choose **Run in background** or **Exit Forever Sync**. Choose **Remember my choice** to skip the prompt next time. You can change it anytime under **When I close the window** in the sidebar.

Double-click the green and gold tray icon to reopen the app, or right-click it for **Open Forever Sync** and **Exit Forever Sync**. Windows may place the icon under the tray overflow arrow. A transfer you already started can finish in the background. Choosing Exit during a transfer closes the app when the operation finishes.

## Upload after WoW closes

First complete one whole-folder upload or download on this PC. Under **After WoW closes**, choose **Ask before uploading changes** (the default), **Upload changes automatically**, or **Off**. The watcher compares file contents after it observes the game exit. An unchanged folder skips the upload. If another PC updated the cloud copy, refresh and choose which revision to keep. Restoring an older single-account copy resets automatic uploads until the next manual whole-folder sync.

The watcher runs while the desktop app is open or in the tray. To keep watching after exiting the app, choose **Install Windows service…**, approve the Windows administrator prompt, and sign out of Windows and back in. Windows starts a service instance for the signed-in user. The service uses the profile selected by **Use this profile with the Windows service**, including a portable profile. With the desktop closed, automatic mode uploads directly and ask mode queues a prompt for the next time the app opens.

Use **Remove Windows service…** to uninstall the watcher for all users. The service has its own executable under Program Files. After updating the desktop client, remove and reinstall the service to update its copy.

## Sign-in on a shared or personal PC

**Save password on this PC** starts unchecked. Select it to fill the password automatically the next time you sign in to the same account. Windows encrypts the saved password for the current Windows user with DPAPI. To forget it, sign out and clear the checkbox. Clearing it removes the saved password immediately.

The app keeps a separate encrypted session token between launches. Sign out when you want to end that session. Sessions expire after 30 days. MySQL stores salted bcrypt password hashes. The desktop connects to the configured service over HTTPS and uses a separate token for each sign-in. Database credentials stay on the hosting server.

## Settings and backups

Each whole-folder upload includes `WTF\Config.wtf`, shared `SavedVariables`, all account and character folders, bindings, and any other game files inside the selected WTF folder. This includes machine-specific settings such as graphics options. Old Forever Sync recovery files under `WTF\.forever-sync` are excluded. Install the addon programs under `Interface\AddOns` separately.

A download verifies and stages the archive before replacing WTF. The previous folder is kept in `_forever_\.forever-sync\whole-wtf\backup-<timestamp>-<id>`, beside WTF. The app displays the exact backup path. To recover it, close the game and Forever Sync, move the current WTF folder aside and copy the backup folder back as `WTF`. An older single-account restore replaces only that account and keeps its backup under `WTF\.forever-sync\<account>`.

The cloud holds the latest revision for each account. Local backups remain on the PC until you remove them. Each sync login supports 24 WoW accounts. A snapshot supports up to 32 MiB compressed, 256 MiB expanded and 25,000 file and directory entries.

## Publish a signed Windows release

### Free signing for an open-source project

MIT and Apache-2.0 grant permission to use and redistribute source code. Windows uses Authenticode signatures to verify the publisher of each binary. An existing signature on a dependency covers that dependency alone.

SignPath Foundation accepts applications from maintained open-source projects with a public release and verifiable project history. A new repository or an OSI-approved license alone does not establish eligibility. An approved project uses the Foundation's signing identity, so Windows displays **SignPath Foundation** as the publisher. [Eligibility and project requirements](https://signpath.org/terms) · [Application](https://signpath.org/apply)

After approval, configure SignPath for a GitHub-hosted release build, record the signing roles and privacy policy, and connect the approved signing policy to GitHub Actions. For this single-file client, sign and timestamp the project's own `ForeverSync.dll` before bundling, sign the resulting `ForeverSync.exe`, package that exact executable into both editions, and sign the finished MSI. Verify each signature and timestamp before uploading release files. The SignPath integration requires project-specific setup and is not enabled in the current build script. [SignPath GitHub integration](https://docs.signpath.io/trusted-build-systems/github)

### Sign using an EITS identity

To sign under an EITS publisher identity, obtain a publicly trusted code-signing certificate or create a Microsoft Artifact Signing **Public Trust** certificate profile if your publisher is eligible. Microsoft lists the supported countries and identity-verification requirements in its setup guide. [Smart App Control signing requirements](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/code-signing-for-smart-app-control) · [Artifact Signing eligibility and setup](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart)

On the signing machine, install the .NET 10 SDK and the Windows SDK x64 Signing Tools. Run the build from the project root using one of these methods.

- **Certificate from a public CA.** Make the certificate and its signing key available through the provider's Windows key provider. Use the certificate's 40-character thumbprint from the current user's Personal store. Add `-MachineStore` if it is in the machine's Personal store.

  ```powershell
  .\build.ps1 -CertificateThumbprint $thumbprint
  ```

- **Microsoft Artifact Signing.** Install the x64 signing client and its required runtime. Give the build identity the certificate profile signer role on the Public Trust profile. Create the provider's metadata JSON with the regional `Endpoint`, `CodeSigningAccountName` and `CertificateProfileName`. Supply the paths to that file and Microsoft's x64 client DLL. [Microsoft signing client setup and metadata example](https://learn.microsoft.com/en-us/azure/artifact-signing/how-to-signing-integrations)

  ```powershell
  .\build.ps1 -SigningMetadata .\metadata.json -SigningClientDll 'C:\SigningTools\x64\Azure.CodeSigning.Dlib.dll'
  ```

The build signs and timestamps the app assembly, bundled executable, and MSI. Each must pass Windows Authenticode verification before new packages are published to `dist/release/windows-x64/`. The portable ZIP contains the same signed executable. The MSI build restores the pinned WiX SDK through NuGet.

Before the first public release, copy the exact signed executable to a clean Windows 11 PC with Smart App Control **On**. In **Properties → Digital Signatures**, verify the expected publisher and valid signature. Launch the app and confirm the sign-in screen opens. This tests the same file and Windows policy your users will encounter.

## Build and test locally

For local development, run the following command in PowerShell.

```powershell
.\build.ps1 -LocalBuild
```

This produces an unsigned development executable, installer, and portable ZIP under `dist/local/windows-x64/`. Both build modes also produce `dist/forever-sync-server.zip` with the PHP API, schema, configuration template and hosting guide.

The integration test uses disposable game folders, PHP/Apache and MySQL. With Docker running, execute these commands from the repository root. The last command removes the test database.

```powershell
docker compose -f tests/compose.yaml up --build -d --wait
dotnet run --project tests/Smoke -c Release
docker compose -f tests/compose.yaml down -v
```

The smoke test supplies its loopback endpoint and a temporary Windows profile directory directly to the test window. The distributed client uses the production HTTPS address. Run `dotnet run --project tests/Smoke -c Release -- --updates-only` to test release selection, download integrity, executable replacement, and the sidebar update controls without the sync backend.
