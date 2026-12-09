# Run-book: publishing a release

Done for every release. One manual run of the `CI` workflow on `main` builds and tests the
Visual Studio, VS Code and Rider packages, waits for a release manager to approve, publishes all three to their
marketplaces, then tags the release, creates the GitHub release and pushes the changelog roll and the next version number
to `main`. The one-time preparation is the [setup run-book](marketplace-setup.md). How the run is built, and why, is in
[architecture/operations.md](../architecture/operations.md) section 6.7.

There are two roles, and one release manager can hold both:

- **Starter:** anyone with write access. Starts the run.
- **Approver:** a member of `release-managers`, who may be the starter. (A repository admin can bypass the approval.)

## Before you start

- [ ] The [one-time setup](marketplace-setup.md) is complete.
- [ ] Everything for the release is merged to `main` and CI on `main` is green.
- [ ] `CHANGELOG.md` has entries under `## [Unreleased]`, and `pwsh tools/Changelog.ps1 Test` passes. The release run
      fails if the section is empty.
- [ ] `build/Version.props` holds the version to release (`ReqnrollIdeSupportMainVersion`, for example `2026.3`). The
      first release of a calendar year is released as `<year>.1` whatever the file holds.
- [ ] If you are not in `release-managers`, an approver knows the run is coming.
- [ ] Nobody merges a pull request until the run has finished. The push at the end is refused if `main` moved.

## Step 1. Start the run (starter)

**Actions → CI → Run workflow:**

| Input | Value |
| --- | --- |
| Branch | `main` |
| `deploy_packages` | ticked |
| `is_production_release` | ticked |
| `release_stores` | `all` (a release publishes to all three marketplaces) |
| `telemetry_env` | leave as is (a release always uses `prod`) |

Ticking only one of the two, or choosing another branch, fails the run at once.

Choose one store in `release_stores` (`visualstudio`, `vscode` or `rider`) only to repeat a store that failed without
publishing the others again. Such a run publishes the run's own version to that store, and never tags or writes to
`main`: finish the release with a run set to `all`.

## Step 2. Wait for the build

The run picks the version, rolls the changelog (in the workspace only), then builds and tests every client with
production telemetry. Nothing is published yet. If the run fails here, fix the cause and start a new run.

When the Visual Studio Marketplace is among the stores, `Release / Visual Studio preflight` runs first, within a minute
or two of the start. It runs the pinned `VsixPublisher.exe` against the Marketplace with an invalid token, which must
be refused, and has the tool read a manifest. If it fails, the run cancels itself before anything is built or
published: fix the tool (see the `VsixPub…` rows below) and start a new run. It cannot test the real credential, which
the Marketplace issues only inside `production_environment`.

## Step 3. Approve the publish (approver)

When the build is done, the three `Release / …` jobs wait for approval. Open the run, select **Review deployments**,
tick `production_environment`, and select **Approve and deploy**. One approval releases all three. **Reject** instead
to cancel the release; nothing has been published.

## Step 4. The three publish jobs run

| Job | What it does | Typical failure |
| --- | --- | --- |
| `Release / Visual Studio Marketplace` | Exchanges the job's OIDC token for a short-lived Marketplace credential, publishes the VSIX with `VsixPublisher.exe` using it, then waits up to 30 minutes for the listing to show the version. | Token exchange refused (see the table below) |
| `Release / VS Code Marketplace` | Publishes the VSIX with `vsce publish --oidc`, then waits up to 30 minutes for the listing. | Token exchange refused |
| `Release / JetBrains Marketplace` | Uploads the zip to the JetBrains upload API with the token. | Upload refused: token missing or expired, or the version already exists |

A job whose version is already listed does not publish again, so re-running failed jobs is safe.

## Step 5. Approve the finish (approver)

After all three jobs succeed, `Release / Tag and update main` asks for approval too, because it uses the App's
key. Before approving, glance at the three marketplaces (step 6). Then
**Approve and deploy**. The job:

1. tags `v<version>` on the commit the run built;
2. creates the GitHub release with the three packages and the version's changelog section;
3. pushes one commit to `main`, "Release v<version>: roll CHANGELOG.md, start <next version>", with the rolled
   `CHANGELOG.md` and the next version in `build/Version.props`, `src/VSCode/package.json` and
   `src/VSCode/package-lock.json`.

## Step 6. Check the result

- [ ] **GitHub:** release `v<version>` exists with the VS, VS Code and Rider packages attached.
- [ ] **GitHub:** `main` has the release commit, and a CI run started from it.
- [ ] **Visual Studio Marketplace** (`Reqnroll.reqnroll-ide-support-vs`) lists the version.
- [ ] **VS Code Marketplace** (`Reqnroll.reqnroll-ide-support-vscode`) lists the version.
- [ ] **JetBrains Marketplace** (plugin 35337) shows the update. JetBrains reviews an update before users see it, and
      the review time is not documented; the job only confirms the upload was accepted.

The public APIs show the listings without signing in:

- Visual Studio and VS Code: `POST https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery` with
  `{"filters":[{"criteria":[{"filterType":7,"value":"Reqnroll.reqnroll-ide-support-vscode"}]}],"flags":919}` (or
  `Reqnroll.reqnroll-ide-support-vs`). Read `flags`, `tags` and the version's `files`.
- JetBrains: `https://plugins.jetbrains.com/api/plugins/35337` (`urls`) and
  `https://plugins.jetbrains.com/api/plugins/35337/updates` (`notes`).

## Step 7. Check the listings and telemetry

- [ ] **Visual Studio:** the listing shows the new release notes.
- [ ] **VS Code:** the **Changelog** tab shows the release notes.
- [ ] **Rider:** **What's New** shows the release notes (only the Rider and all-IDE entries).
- [ ] **Telemetry:** install each package from its marketplace and open a Reqnroll project. Events arrive in the **prod**
      Application Insights resource, carrying the released version.

## If something goes wrong

Re-run with **Re-run failed jobs**, not *Re-run all jobs*. A marketplace never accepts the same version twice, so a
release is always finished with the version it started with.

| Symptom | What to do |
| --- | --- |
| The run fails before the approval (`changes` job: empty `[Unreleased]`, version already listed, format error) | Fix `CHANGELOG.md` or the version on `main` and start a new run. Nothing was published. |
| VS or VS Code job: token exchange refused | Check the policy against the table in [step 2 of the setup run-book](marketplace-setup.md#step-2-create-the-trusted-publishing-policy-visual-studio-and-vs-code): workflow name exactly `ci.yml`, environment exactly `production_environment`, repository name without the owner. Check that `publisher` in `publishManifest.json` is `Reqnroll`. If both extensions fail, check that the policy exists. Then re-run the failed job. |
| VS job: `VsixPub0047` ("No api-version was supplied") | The job does the token exchange itself because `VsixPublisher.exe -oidc` sends it without an `api-version`; `VsixPub0047` means the job ran an old workflow that still used `-oidc`. |
| VS job: `VsixPub0031` "Could not load file or assembly 'Microsoft.Identity.Client …'" | The job runs a pinned `VsixPublisher.exe` (`Microsoft.VSSDK.BuildTools` 18.11.1098, `tools/VsixPublisher`) because the one in the runner's Visual Studio (18.12.1583) cannot authenticate. If the message appears anyway, the pinned package or the runner has changed: run the **VsixPublisher check** workflow (it tests the tool without publishing). Meanwhile, publish that package by hand in the portal and continue with the other jobs. |
| VS job: `VsixPub0018` "Could not load file or assembly …" | The tool authenticated but could not read the package's manifest, so a file it loads from beside itself is missing. Run the **VsixPublisher check** workflow to see which. |
| VS job: `VsixPub0031` "VS30063: You are not authorized" | The Marketplace refused the credential the job obtained. Check that the trusted publishing policy matches (see the "token exchange refused" row), then re-run the failed job. |
| VS job: `VsixPublisher.exe` fails for any other reason | Publish that package by hand in the portal and continue with the other jobs. |
| VS or VS Code job: the listing does not show the version after 30 minutes | The Marketplace scan is slow or the upload was rejected. Look at the publisher's management page, then re-run the failed job. |
| JetBrains job: HTTP 401 or 403 | The token is missing, expired or belongs to someone who cannot upload this plugin. Replace the secret ([setup step 3](marketplace-setup.md#step-3-store-the-jetbrains-token)) and re-run the failed job. |
| JetBrains job: refused because the version already exists | An earlier attempt of the job uploaded it, and JetBrains never takes a version twice, so this job cannot turn green and `release-finish` will not start. Check that the update is on the plugin's page, then [finish by hand](#finishing-by-hand), tag and GitHub release included. |
| One marketplace published, another failed for good | Fix the cause and re-run the failed job. Do not start a new run: it would use a new version for all three. |
| Wrong package published | A version cannot be replaced. Unpublish or hide it on the marketplace and release a new version with a new run. |
| `release-finish`: the push to `main` is refused | The packages are published, and the tag and GitHub release are done. [Finish by hand](#finishing-by-hand) (part B only). |

## Finishing by hand

Use it when `release-finish` cannot do its work: the push to `main` was refused (because `main`
moved, or its protection rejected the App), or the JetBrains job cannot turn green.

*A. Tag and GitHub release* (skip when `release-finish` already created them). Download the three package artifacts and
the `release-changelog` artifact from the run's page, then, with `<version>` the build version (for example
`2026.3.1910`), `<main version>` the part before the build number, `<date>` the date in the changelog's new heading and
`<sha>` the commit the run built:

```powershell
gh release create v<version> <the three package files> --repo reqnroll/Reqnroll.IdeSupport --target <sha> --title "v<main version> - <date>" --notes-file RELEASE_NOTES.md
```

*B. Changelog roll and next version.*

1. The `release-changelog` artifact's `CHANGELOG.md` is exactly what shipped.
2. On a branch from current `main`: replace `CHANGELOG.md` with that file. If `main` gained entries under
   `## [Unreleased]` since the run started, copy them into the new empty `[Unreleased]` section instead.
3. Set `ReqnrollIdeSupportMainVersion` in `build/Version.props` to the version after the released one (`2026.3` becomes
   `2026.4`; `2027.1` becomes `2027.2`), and run `npm version <that version>.99999 --no-git-tag-version` in
   `src/VSCode`. CI checks that the two match.
4. Open a pull request with those changes (`CHANGELOG.md`, `build/Version.props`, `src/VSCode/package.json`,
   `src/VSCode/package-lock.json`) and merge it before any other.
