# Publishing BetterRulesEngine

Run [Publish to NuGet](https://github.com/whynpc9/BetterRulesEngine/actions/workflows/publish.yml)
manually on the commit's branch to rehearse a release. Enter the proposed tag,
for example `v0.1.0` or `v0.2.0-rc.1`. The input sets the version only. Manual
runs skip NuGet login and publishing.

Both manual runs and new release tags use the same checks on the selected commit.
After tag validation, two jobs run in parallel. Publishing requires both to pass.

- Windows runs the .NET Framework 4.8 tests against `netstandard2.0`.
- Ubuntu runs the .NET 8 and .NET 10 tests against `netstandard2.1` and packs both targets.
  Before uploading the `packages` artifact, it compares each target's DLL and XML
  in the `.nupkg` and PDB in the `.snupkg` with the corresponding Release files.

To release, create a new tag on the tested commit and push that tag. **Pushing
the tag publishes the package to nuget.org.** For example, for version 0.1.0,
with the tested commit checked out:

```sh
git tag v0.1.0
git push origin refs/tags/v0.1.0
```

The tag without `v` overrides the project version for both compilation and
packaging. Use three numeric components and an optional prerelease suffix.
Choose a fresh version for each release. Moving an existing tag skips the build.

Only the publish job can request a GitHub OIDC token. The `nuget` environment
allows `v*` tags only. The [NuGet Trusted Publishing policy](https://www.nuget.org/account/trustedpublishing)
for `whynpc` binds `whynpc9/BetterRulesEngine`, `publish.yml` and `nuget` to the
exact package ID `BetterRulesEngine`. Keep these values in sync when renaming
the repository, workflow or environment. If the policy expires before first
use, reactivate it on nuget.org before retrying.
