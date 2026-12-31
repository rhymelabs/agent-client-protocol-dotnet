# Verify the local NuGet packages offline

Run from the repository root with the .NET 11 SDK. The normal solution restore must already have populated the default `~/.nuget/packages` directory with TUnit, the SDK tools and their dependencies. No cached ACP packages are needed. The verifier does not download missing prerequisites.

```sh
unset KIRO_LIVE_COORDINATION
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1 dotnet run --project tools/VerifyPackages
```

The two `DOTNET_` settings also suppress telemetry and workload update checks for the initial `dotnet run`. The verifier itself uses .NET APIs, not shell utilities. On Windows, set those variables to `1` in the calling process and use the same `dotnet run --project tools/VerifyPackages` command.

To keep the verified packages, run `dotnet run --project tools/VerifyPackages -c Release -- --output artifacts/verified` instead. Supply a **new** directory; the verifier refuses to overwrite an existing path. Only use the output after a zero exit code. [Trusted Publishing](publishing.md) uses this mode rather than packing again.

## What passes

1. The verifier reads the package version from MSBuild. Before packing, a consumer restore **must fail** with `NU1101` for `RhymeLabs.Acp.Kiro`. The temporary package cache starts empty. The only sources are a new local feed and the default packages directory, with NuGet source mapping reserving `RhymeLabs.Acp` and `RhymeLabs.Acp.*` for the new feed. Even an identical version in the default cache cannot satisfy the request.
2. A Release pack of `Acp.slnx` fills that feed. The temporary consumer references exactly the requested version of `RhymeLabs.Acp.Kiro`; `RhymeLabs.Acp` and `RhymeLabs.Acp.Protocol` must come through transitively. The verifier rejects project references in the resolved graph and compares each resolved package's SHA-512 with its fresh `.nupkg`.
3. TUnit checks the `.nuspec` identities, versions and .NET 11 dependency chain, rejects a deliberately wrong version, and compares each **loaded** assembly's name, informational version and SHA-256 with its packaged DLL. Scripted byte streams exercise startup memory sync, live acknowledgment and replay suppression.
4. The same consumer runs the existing `Acp.Tests` sources and offline coordination controls unchanged, including `ScriptedAgent`. The `Live*.cs` CLI checks are excluded from compilation and `KIRO_LIVE_COORDINATION` is removed from every child process. No agent, account, workspace trust change or publication is involved.

Expect three package hash confirmations, a passing test summary and exit code zero. Test counts and the prerelease version are not pinned. Missing prerequisites or verification failures produce a nonzero exit. The temporary feed, cache and build outputs are removed on exit. The consumer's TUnit report is in the repository's ignored `TestResults/` directory. The optional export copies only the three verified `.nupkg` files after the tests pass and checks each copy against the SHA-512 recorded before the tests.
