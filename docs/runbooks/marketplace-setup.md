# Run-book: one-time marketplace setup

Done once, by people with admin rights, before the first automated publication to the Visual Studio, VS Code and JetBrains
Marketplaces. Afterwards, releases follow the [release run-book](marketplace-release.md). How the release run is built,
and why, is in [architecture/operations.md](../architecture/operations.md) section 6.7; this file only says what to click
and type.

Nothing here can be done from CI. Each step names who can do it.

| # | Step | Where | Who |
| --- | --- | --- | --- |
| 1 | Create the `production_environment` environment | GitHub, repository settings | Repository admin |
| 2 | Create the trusted publishing policy | marketplace.visualstudio.com/manage | Member of the `Reqnroll` publisher |
| 3 | Store the JetBrains token | plugins.jetbrains.com and GitHub | Holder of the Reqnroll Admin JetBrains account, plus a repository admin |
| 4 | Create the release GitHub App that pushes to `main` | GitHub | Organisation owner, plus a repository admin |
| 5 | Fill in the listing settings | The marketplaces | Publisher admin, plugin owner |
| 6 | Rehearse | Actions tab | Anyone with write access |

## Step 1. Create the `production_environment` environment

The environment is what restricts publishing to `main` and requires an approval: the Marketplace policy in step 2 can
name an environment but has no branch setting of its own. The name must be exactly `production_environment`.

In **Settings → Environments → New environment**, name it `production_environment` and set:

- [ ] **Required reviewers:** the `release-managers` team
- [ ] **Prevent self-review:** off (the `release-managers` are trusted maintainers, so whoever starts a run may approve
      it)
- [ ] **Allow administrators to bypass configured protection rules:** on
- [ ] **Deployment branches and tags:** *Selected branches and tags*, with one rule: `main`

Steps 3 and 4 add secrets to this environment. Add them as **environment** secrets, never as repository secrets.

## Step 2. Create the trusted publishing policy (Visual Studio and VS Code)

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

## Step 3. Store the JetBrains token

JetBrains Marketplace has no trusted publishing; the Rider job uploads with a token.

1. Sign in at <https://plugins.jetbrains.com> with the shared Reqnroll Admin account (JetBrains user name
   `reqnroll.bdd`), not a personal one, so that the token does not depend on one maintainer. The organisation owners hold
   its sign-in details. The account belongs to the vendor that owns the Reqnroll plugin (`net.reqnroll.idesupport`,
   plugin 35337).
2. Open your profile menu, then **My Tokens → New Token**. Name it `IdeSupport release` and copy the token (it starts
   with `perm:`). It is shown once.
3. In GitHub, open **Settings → Environments → production_environment → Add environment secret** and create
   `JETBRAINS_MARKETPLACE_TOKEN` with the token as its value.

- [ ] `JETBRAINS_MARKETPLACE_TOKEN` is listed under the environment's secrets.

## Step 4. Create the release GitHub App (the push to `main`)

At the end of a release, `release-finish` pushes one commit straight to `main` (the rolled `CHANGELOG.md` and the next
version number). `main` is protected, so the job uses a short-lived token of a GitHub App that the protection lets
through. The tag and the GitHub release use the job's own token.

Keep this App separate from any other App (for example one used by a docs workflow): anyone holding an App's private key
can mint a token with every permission the App has, and this App can bypass `main`'s protection. Its key must only be
reachable from the approval-gated `production_environment`.

1. As an organisation owner: **reqnroll organisation → Settings → Developer settings → GitHub Apps → New GitHub App**.
   - **Name:** `Reqnroll IdeSupport Release`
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
  are published and the release is tagged); the [release run-book](marketplace-release.md#finishing-by-hand) has the manual finish. To check the App and its installation
  beforehand, an admin can run a throwaway workflow in `production_environment` that mints the token and pushes to a
  scratch branch.

The release commit is made as `reqnroll-idesupport-release[bot]` (the App's slug).

## Step 5. Fill in the listing settings (not needed to publish)

These are settings of the listings that no build changes. Do them before the first release.

- [ ] **Visual Studio Marketplace:** verify the publisher domain `reqnroll.net` (publisher management → *Details* →
      verified domain). It is done when the Marketplace reports the domain as verified, which can lag behind the request
      (`publisher.isDomainVerified` in the public API shown in the
      [release run-book](marketplace-release.md#step-6-check-the-result)). An unverified domain is the likely source of
      the odd link shown after the publisher name in the Visual Studio extension manager.
- [ ] **JetBrains Marketplace, plugin 35337 (Edit plugin):** set
  - **Bug tracker:** `https://github.com/reqnroll/Reqnroll.IdeSupport/issues`
  - **Documentation:** `https://docs.reqnroll.net/latest/ide-support/`
  - **Forum:** `https://github.com/orgs/reqnroll/discussions`
  - **Privacy policy:** `https://github.com/reqnroll/Reqnroll.IdeSupport/blob/main/PRIVACY.md`

## Step 6. Rehearse (recommended)

A rehearsal runs the release up to the approval prompt and stops there. It proves the environment, the reviewers, the
branch rule, the changelog roll and the production build. It does **not** prove the Marketplace policy, the JetBrains
token, the App or the push to `main`; only a real release does.

1. **Actions → CI → Run workflow**, branch `main`, tick `deploy_packages` and `is_production_release`.
2. Wait for the build jobs. The three `Release / …` jobs then show *Waiting*.
3. Open the run, select **Review deployments**, and **Reject**. Do not approve. A rejected run shows as failed; that is
   expected.

- [ ] The run reached the approval prompt, and the repository was not changed (nothing published, no tag, no commit).

## Setup is complete when

- [ ] `production_environment` exists with the four settings of step 1
- [ ] The trusted publishing policy exists (step 2)
- [ ] `JETBRAINS_MARKETPLACE_TOKEN` and `RELEASE_APP_PRIVATE_KEY` are environment secrets, `RELEASE_APP_CLIENT_ID` an environment variable, and the App is on `main`'s bypass list (steps 3 and 4)
- [ ] The listing settings are filled in (step 5)
- [ ] A rehearsal reached the approval prompt (step 6)
