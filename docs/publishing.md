# NuGet Trusted Publishing

On pull requests and pushes to `main`, `.github/workflows/ci.yml` builds the SDK, checks the generated contracts, runs the offline tests and verifies the packages in an isolated consumer. It has read-only repository access, no release environment and no OIDC permissions.

Only `.github/workflows/publish.yml` publishes the three libraries. A new version tag must point at a commit containing the workflow and match `v` plus the SDK's exact `PackageVersion` (including any prerelease suffix). Existing tags do not acquire new workflows. Do not move a release tag.

## One-time setup

1. Protect the GitHub `release` environment. Allow only **tags** matching `v[0-9]*.[0-9]*.[0-9]*`, require `dwalleck` to review, allow self-review for this single-maintainer repository, and disable administrator bypass. Set the environment secret `NUGET_USER` to the **personal nuget.org username** of the policy creator, not the organization name, email address or API key.
2. In [nuget.org → Trusted Publishing](https://www.nuget.org/account/trustedpublishing), register a GitHub Actions policy for the transferred repository. A policy for the old GitHub owner does not follow the transfer.

   | Field | Value |
   | --- | --- |
   | Package owner (NuGet) | `RhymeLabs` |
   | Repository owner (GitHub) | `rhymelabs` |
   | Repository | `agent-client-protocol-dotnet` |
   | Workflow file | `publish.yml` (filename only) |
   | Environment | `release` |

   Limit the policy to `RhymeLabs.Acp`, `RhymeLabs.Acp.Protocol` and `RhymeLabs.Acp.Kiro`. Allow new packages for the first release and new versions thereafter. Check package ownership and any prefix reservations before approval.
3. Confirm the policy is active before the first release. No long-lived NuGet API key is needed. [Microsoft's guide](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) describes scopes, ownership and temporary activation.

## What to review

Before tagging, review the version in `Directory.Build.props`, the release notes in `src/Directory.Build.props` and the installation example in the repository README. Check a local Release pack with `dotnet pack Acp.slnx -c Release -o ./artifacts/packages` and run the [isolated consumer verification](verify-packages.md). Inspect each package's own `README.md`, license, notices and dependency versions. Never upload a local build in place of the workflow artifact.

- **Verify** has read-only source access, no OIDC permission and no release environment. It checks the version, builds the solution, checks generated contracts, runs the offline tests, then packs and verifies the actual NuGet dependency chain. The summary records the tagged commit and SHA-256 of each verified package. The artifact expires after seven days.
- **Approve** only after checking the commit, workflow changes, package IDs, version, and checksums. Reject an unexpected tag or unreviewed workflow. A passing build is not approval.
- **Publish** has `id-token: write` only after approval. There is no checkout or repack. The job downloads that run's artifact by ID, checks the three filenames and hashes, then uses `NuGet/login@v1` (pinned to a commit) to obtain a short-lived key. The protocol package goes first, then the client, then the Kiro adapter.

NuGet pushes are not atomic. A duplicate or failed upload stops the job. Check which package versions were accepted before deciding how to recover; do not assume success, replace a published version, or blindly retry. Trusted Publishing authenticates the workflow; it does not author-sign the packages.
