# Releasing to the marketplaces

Two run-books:

1. [One-time setup](#run-book-1-one-time-setup): done once, by people with admin rights, before the first release.
2. [Publishing a release](#run-book-2-publishing-a-release): done for every release, by two release managers.

How the release run is built, and why, is in [architecture/operations.md](architecture/operations.md) section 6.7. This
file only says what to click and type.

What a release does: one manual run of the `CI` workflow on `main` builds and tests the Visual Studio, VS Code and Rider
packages, waits for a release manager to approve, publishes all three to their marketplaces, then tags the release,
creates the GitHub release and pushes the changelog roll and the next version number to `main`.

---

## Run-book 1: One-time setup

Nothing here can be done from CI. Each step names who can do it.

| # | Step | Where | Who |
| --- | --- | --- | --- |
| 1 | Create the `production_environment` environment | GitHub, repository settings | Repository admin |
| 2 | Create the trusted publishing policy | marketplace.visualstudio.com/manage | Member of the `Reqnroll` publisher |
| 3 | Store the JetBrains token | plugins.jetbrains.com and GitHub | Member of the Reqnroll vendor on JetBrains, plus a repository admin |
| 4 | Create the release GitHub App that pushes to `main` | GitHub | Organisation owner, plus a repository admin |
| 5 | Fill in the listing settings | The marketplaces | Publisher admin, plugin owner |
| 6 | Rehearse | Actions tab | Anyone with write access |

### Step 1. Create the `production_environment` environment

The environment is what restricts publishing to `main` and requires an approval: the Marketplace policy in step 2 can
name an environment but has no branch setting of its own. The name must be exactly `production_environment`.

In **Settings → Environments → New environment**, name it `production_environment` and set:

- [ ] **Required reviewers:** the `release-managers` team
- [ ] **Prevent self-review:** on (whoever starts a run cannot approve it, so a release needs two people)
- [ ] **Allow administrators to bypass configured protection rules:** on
- [ ] **Deployment branches and tags:** *Selected branches and tags*, with one rule: `main`

Steps 3 and 4 add secrets to this environment. Add them as **environment** secrets, never as repository secrets.

### Step 2. Create the trusted publishing policy (Visual Studio and VS Code)

Trusted publishing replaces a stored token: the Marketplace trusts one GitHub workflow, and each run gets a credential
that lasts 15 minutes. The Visual Studio and VS Code extensions are both under the `Reqnroll` publisher, so one policy is
expected to cover both.

1. Sign in at <https://marketplace.visualstudio.com/manage> with an account that is a member of the `Reqnroll` publisher.
2. Open the **Reqnroll** publisher, then **Trusted Publishing → Create**.
3. Fill in the form exactly as below.

   | Field | Value |
   | --- | --- |
   | Policy name | `IdeSupport release` (any name) |
   | Repository owner | `reqnroll` |
   | Repository | `Reqnroll.IdeSupport` (without the owner) |
   | Workflow | `ci.yml` (the file name only, not the path) |
   | Environment | `production_environment` |

4. Select **Create**.

- [ ] The policy is listed on the publisher's Trusted Publishing page.

The documentation does not say whether one policy covers two extensions; the first release confirms it. If the VS Code
job is refused while the Visual Studio job succeeds (or the other way round), add a second policy with the same values.

### Step 3. Store the JetBrains token

JetBrains Marketplace has no trusted publishing; the Rider job uploads with a token.

1. Sign in at <https://plugins.jetbrains.com> with an account that belongs to the vendor that owns the Reqnroll plugin
   (`net.reqnroll.idesupport`, plugin 35337).
2. Open your profile menu, then **My Tokens → New Token**. Name it `IdeSupport release` and copy the token (it starts
   with `perm:`). It is shown once.
3. In GitHub, open **Settings → Environments → production_environment → Add environment secret** and create
   `JETBRAINS_MARKETPLACE_TOKEN` with the token as its value.

- [ ] `JETBRAINS_MARKETPLACE_TOKEN` is listed under the environment's secrets.

### Step 4. Create the release GitHub App (the push to `main`)

At the end of a release, `release-finish` pushes one commit straight to `main` (the rolled `CHANGELOG.md` and the next
version number). `main` is protected, so the job uses a short-lived token of a GitHub App that the protection lets
through. The tag and the GitHub release use the job's own token.

Keep this App separate from any other App (for example one used by a docs workflow): anyone holding an App's private key
can mint a token with every permission the App has, and this App can bypass `main`'s protection. Its key must only be
reachable from the approval-gated `production_environment`.

1. As an organisation owner: **reqnroll organisation → Settings → Developer settings → GitHub Apps → New GitHub App**.
   - **Name:** `Reqnroll Release`
   - **Homepage URL:** `https://github.com/reqnroll/Reqnroll.IdeSupport`
   - **Webhook:** untick *Active*
   - **Repository permissions:** *Contents: Read and write* (*Metadata: Read-only* is added automatically)
   - **Where can this GitHub App be installed?** *Only on this account*
2. On the App's page, note the **Client ID**, then under *Private keys* select **Generate a private key**. A `.pem` file
   is downloaded.
3. **Install App** → the `reqnroll` organisation → *Only select repositories* → `Reqnroll.IdeSupport`.
4. In **Settings → Environments → production_environment** of the repository, add:
   - the environment **variable** `RELEASE_APP_CLIENT_ID`, with the Client ID;
   - the environment **secret** `RELEASE_APP_PRIVATE_KEY`, with the whole contents of the `.pem` file (including the
     `BEGIN` and `END` lines).

   Then delete the local `.pem` file.
5. In **Settings → Branches**, open the rule for `main` (its settings are visible to admins only) and add the App to
   **Allow specified actors to bypass required pull requests**. If **Restrict who can push to matching branches** is on,
   add it there too.

- [ ] The App is installed on `Reqnroll.IdeSupport` only, `RELEASE_APP_CLIENT_ID` and `RELEASE_APP_PRIVATE_KEY` are set in
      `production_environment`, and the App is on `main`'s bypass list.

**Not verified:**

- In classic branch protection the bypass list covers the pull request requirement, not *required status checks*. None
  were seen to be required on `main`. If `main` ever requires checks, the App's push is rejected and `main` has to move to
  a ruleset with the App as a bypass actor.
- How the bypass list interacts with **Do not allow bypassing the above settings** is not known; if that option is on,
  check it.
- Only a real release exercises the bypass of `main`'s protection. If the push is refused, nothing is lost (the packages
  are published and the release is tagged); run-book 2 has the manual finish. To check the App and its installation
  beforehand, an admin can run a throwaway workflow in `production_environment` that mints the token and pushes to a
  scratch branch.

The release commit is made as `reqnroll-release[bot]` (the App's slug).

### Step 5. Fill in the listing settings (not needed to publish)

These are settings of the listings that no build changes. Do them before the first release.

- [ ] **Visual Studio Marketplace:** verify the publisher domain `reqnroll.net` (publisher management → *Details* →
      verified domain). It is reported as not verified today, which is the likely source of the odd link shown after
      the publisher name in the Visual Studio extension manager.
- [ ] **JetBrains Marketplace, plugin 35337 (Edit plugin):** set **Bug tracker** to
      `https://github.com/reqnroll/Reqnroll.IdeSupport/issues`, and **Documentation** to the IDE support docs
      (for example
      `https://github.com/reqnroll/Reqnroll.IdeSupport/blob/main/docs/site/ide-support/feature-overview.md`).

### Step 6. Rehearse (recommended)

A rehearsal runs the release up to the approval prompt and stops there. It proves the environment, the reviewers, the
branch rule, the changelog roll and the production build. It does **not** prove the Marketplace policy, the JetBrains
token, the App or the push to `main`; only a real release does.

1. **Actions → CI → Run workflow**, branch `main`, tick `deploy_packages` and `is_production_release`.
2. Wait for the build jobs. The three `Release / …` jobs then show *Waiting*.
3. Open the run, select **Review deployments**, and **Reject**. Do not approve.

- [ ] The run reached the approval prompt, and the repository was not changed (nothing published, no tag, no commit).

### Setup is complete when

- [ ] `production_environment` exists with the four settings of step 1
- [ ] The trusted publishing policy exists (step 2)
- [ ] `JETBRAINS_MARKETPLACE_TOKEN` and `RELEASE_APP_PRIVATE_KEY` are environment secrets, `RELEASE_APP_CLIENT_ID` an environment variable, and the App is on `main`'s bypass list (steps 3 and 4)
- [ ] The listing settings are filled in (step 5)
- [ ] A rehearsal reached the approval prompt (step 6)

---

## Run-book 2: Publishing a release

Two people take part:

- **Starter:** anyone with write access. Starts the run.
- **Approver:** a member of `release-managers` who is **not** the starter. (A repository admin can bypass the approval.)

### Before you start

- [ ] Run-book 1 is complete.
- [ ] Everything for the release is merged to `main` and CI on `main` is green.
- [ ] `CHANGELOG.md` has entries under `## [Unreleased]`, and `pwsh tools/Changelog.ps1 Test` passes. The release run
      fails if the section is empty.
- [ ] `build/Version.props` holds the version to release (`ReqnrollIdeSupportMainVersion`, for example `2026.3`). The
      first release of a calendar year is released as `<year>.1` whatever the file holds.
- [ ] The approver knows the run is coming.
- [ ] Nobody merges a pull request until the run has finished. The push at the end is refused if `main` moved.

### Step 1. Start the run (starter)

**Actions → CI → Run workflow:**

| Input | Value |
| --- | --- |
| Branch | `main` |
| `deploy_packages` | ticked |
| `is_production_release` | ticked |
| `telemetry_env` | leave as is (a release always uses `prod`) |

Ticking only one of the two, or choosing another branch, fails the run at once.

### Step 2. Wait for the build

The run picks the version, rolls the changelog (in the workspace only), then builds and tests every client with
production telemetry. Nothing is published yet. If the run fails here, fix the cause and start a new run.

### Step 3. Approve the publish (approver)

When the build is done, the three `Release / …` jobs wait for approval. Open the run, select **Review deployments**,
tick `production_environment`, and select **Approve and deploy**. One approval releases all three. **Reject** instead
to cancel the release; nothing has been published.

### Step 4. The three publish jobs run

| Job | What it does | Typical failure |
| --- | --- | --- |
| `Release / Visual Studio Marketplace` | Publishes the VSIX with `VsixPublisher.exe -oidc`, then waits up to 30 minutes for the listing to show the version. | Token exchange refused (see the table below) |
| `Release / VS Code Marketplace` | Publishes the VSIX with `vsce publish --oidc`, then waits up to 30 minutes for the listing. | Token exchange refused |
| `Release / JetBrains Marketplace` | Uploads the zip to the JetBrains upload API with the token. | Upload refused: token missing or expired, or the version already exists |

A job whose version is already listed does not publish again, so re-running failed jobs is safe.

### Step 5. Approve the finish (approver)

After all three jobs succeed, `Release / Tag and update main` asks for approval too, because it uses the App's
key. The starter cannot approve it either. Before approving, glance at the three marketplaces (step 6). Then
**Approve and deploy**. The job:

1. tags `v<version>` on the commit the run built;
2. creates the GitHub release with the three packages and the version's changelog section;
3. pushes one commit to `main`, "Release v<version>: roll CHANGELOG.md, start <next version>", with the rolled
   `CHANGELOG.md` and the next version in `build/Version.props`, `src/VSCode/package.json` and
   `src/VSCode/package-lock.json`.

### Step 6. Check the result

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

### Step 7. Check the listings and telemetry (every release; essential for the first)

**Visual Studio**

- [ ] Tags read `Reqnroll`, `Gherkin`, `BDD`, `Feature File`, with no leading spaces. `publishManifest.json` has clean
      tags; if the listing still shows others, correct them by hand.
- [ ] The release notes are the new user-facing notes.
- [ ] Once the publisher domain is verified, the publisher link shows in *Extensions → Manage Extensions*.

**VS Code**

- [ ] A **Changelog** tab shows the release notes.
- [ ] The listing is marked **Preview**.
- [ ] The **License** link shows BSD 3-Clause.
- [ ] The `plaintext` tag is gone.

**Rider**

- [ ] **What's New** shows the release notes (only the Rider and all-IDE entries).
- [ ] Additional Info shows the website, source, license, bug tracker and documentation links.

**Telemetry**

- [ ] Install each package from its marketplace and open a Reqnroll project: events arrive in the **prod** Application
      Insights resource, carrying the released version.

### If something goes wrong

Re-run with **Re-run failed jobs**, not *Re-run all jobs*. A marketplace never accepts the same version twice, so a
release is always finished with the version it started with.

| Symptom | What to do |
| --- | --- |
| The run fails before the approval (`changes` job: empty `[Unreleased]`, version already listed, format error) | Fix `CHANGELOG.md` or the version on `main` and start a new run. Nothing was published. |
| VS or VS Code job: token exchange refused | Check the policy against the table in step 2 of run-book 1: workflow name exactly `ci.yml`, environment exactly `production_environment`, repository name without the owner. Check that `publisher` in `publishManifest.json` is `Reqnroll`. If both extensions fail, check that the policy exists. Then re-run the failed job. |
| VS job: `-oidc` is an unknown argument | The `VsixPublisher.exe` on the runner is too old for trusted publishing; the job log prints its version. Publish that package by hand in the portal and continue with the other jobs. |
| VS or VS Code job: the listing does not show the version after 30 minutes | The Marketplace scan is slow or the upload was rejected. Look at the publisher's management page, then re-run the failed job. |
| JetBrains job: HTTP 401 or 403 | The token is missing, expired or belongs to someone who cannot upload this plugin. Replace the secret (step 3) and re-run the failed job. |
| JetBrains job: refused because the version already exists | An earlier attempt of the job uploaded it, and JetBrains never takes a version twice, so this job cannot turn green and `release-finish` will not start. Check that the update is on the plugin's page, then finish by hand (below), tag and GitHub release included. |
| One marketplace published, another failed for good | Fix the cause and re-run the failed job. Do not start a new run: it would use a new version for all three. |
| Wrong package published | A version cannot be replaced. Unpublish or hide it on the marketplace and release a new version with a new run. |
| `release-finish`: the push to `main` is refused | The packages are published, and the tag and GitHub release are done. Finish by hand, below (part B only). |

**Finishing by hand.** Use it when `release-finish` cannot do its work: the push to `main` was refused (because `main`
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
