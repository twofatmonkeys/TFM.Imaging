# Publishing

## Default: the Forgejo package registry

Every package publishes to `https://git.twofatmonkeys.com/api/packages/twofatmonkeys/nuget/index.json`.
The workflow builds that URL from `github.server_url` and the repository owner, so it follows the
repo if it moves.

Publishing needs a `PACKAGES_TOKEN` secret, set once at the organisation level: a Forgejo access
token with `write:package` only, whose owner can write packages in the `twofatmonkeys`
organisation. The job's automatic token can restore but gets a 401 on push, so the publish step
fails early with a clear error when the secret is missing. Nothing is tagged before that step, so
the failure consumes no version. Use a dedicated token rather than a personal one with wider
scopes, because every workflow in the organisation can read the secret.

`--skip-duplicate` is passed on every push: an already published version is skipped on the 409
rather than failing the run.

Forgejo files a package under the organisation, not a repository, so a package only shows on a
repo's Packages tab once it is linked to that repo. The release workflow links each package it
publishes to the repo that published it, the first time it sees one without a link. After that
the link covers every version, so the step does nothing. It leaves a package linked to another
repo alone. A failed link is a warning rather than a failed release, because the link only
affects where the package is listed. The org's Packages tab lists every package either way.

## Optional: nuget.org

Set `<PublishToNuGetOrg>true</PublishToNuGetOrg>` in `Directory.Build.props`. The release workflow
reads it at run time and enables an extra step gated on it.

It lives in the props file rather than the workflow so the workflow files stay byte identical in
every package repo. Anything absent or not exactly `true` (case insensitive) means the Forgejo feed
only, so a repo that predates the setting fails in the safe direction.

nuget.org trusted publishing accepts OIDC tokens from GitHub Actions only, so a Forgejo run pushes
with an API key instead. It needs a `NUGET_ORG_API_KEY` secret on the repository or the
organisation, created on nuget.org with the **Push** scope only and a `TFM.*` glob. Without it the
step fails with a clear error, which is the intended behaviour: nothing reaches the public feed
until someone has explicitly provided the key.

A package on nuget.org is public and effectively permanent. Unlisting hides a version; it does not
remove it. Turn this on deliberately, not by default.

### Prereleases on nuget.org

`PublishToNuGetOrg` covers stable releases from `master` only. Alpha and beta packages need a
second switch:

```xml
<PublishToNuGetOrg>true</PublishToNuGetOrg>
<PublishPrereleaseToNuGetOrg>true</PublishPrereleaseToNuGetOrg>
```

Both must be `true`. `PublishPrereleaseToNuGetOrg` on its own does nothing, so a package that is
internal can never reach the public feed through its beta branch. The "Read repo settings" step
prints both values and the feeds the run will actually push to.

Leave it `false` unless consumers outside the Forgejo feed really need early builds. Every push to
`alpha` or `beta` would add another public, permanent version.

## Restoring our packages

`nuget.config` declares both feeds and reads the Forgejo credential from environment variables,
because the registry is private and needs authentication even for reads.

**Locally**, set the two variables once at user scope:

```powershell
[Environment]::SetEnvironmentVariable('FORGEJO_USER',  'your-forgejo-username', 'User')
[Environment]::SetEnvironmentVariable('FORGEJO_TOKEN', '<token>', 'User')
```

Create the token under **Settings, then Applications** in Forgejo. Restoring needs `read:package`;
pushing code over HTTPS needs `write:repository` as well. Never commit it, and never paste it into
`nuget.config`. Restart the editor or terminal afterwards so new processes see the variables.

**In CI**, the workflows set both from the job context and the `PACKAGES_TOKEN` secret.

This is also why the workflows do not pass `source-url` to `actions/setup-dotnet`. That input
rewrites `nuget.config` on the runner and would take the package source mapping with it.

## Package source mapping

```xml
<packageSource key="forgejo">
  <package pattern="TFM.*" />
</packageSource>
<packageSource key="nuget.org">
  <package pattern="*" />
</packageSource>
```

`TFM.*` resolves from our own feed only. Without the mapping, NuGet queries every source and takes
the best match, so anyone who registers a `TFM.Something` on nuget.org could get their code into our
builds. That is dependency confusion, and the mapping closes it.

If a TFM package genuinely lives on nuget.org and not on the Forgejo feed, add that one package as
an explicit pattern under `nuget.org`:

```xml
<package pattern="TFM.ApplePay" />
```

Do not widen the `TFM.*` rule to cover it.

## What ends up in the package

- The assembly for each target framework, with embedded pdb and SourceLink metadata pointing at
  the public GitHub mirror, `github.com/twofatmonkeys/TFM.Imaging`.
- The XML documentation file.
- `README.md`, `LICENSE.txt`, `images/icon.png`.

No `.snupkg`. Symbols are embedded, so a separate symbols package would be empty.

To check before pushing:

```powershell
dotnet pack --configuration Release -p:VersionPrefix=1.26.241.1 --output .\artifacts
unzip -l .\artifacts\TFM.Widgets.1.26.241.1.nupkg
```

## Releases

Each successful run from `master` creates a `v<version>` tag, a `release/v<version>` branch and a
Forgejo release. The release body lists the packages published and the short commit, followed by
the commit subjects since the previous stable tag, and the `.nupkg` files are attached as assets.
Attaching them means a package can be retrieved from the release even if a feed is unavailable.

A run from `beta` or `alpha` creates the tag and a Forgejo release marked as a prerelease, with the
same body (changes since the previous tag of any channel) and assets, but no `release/` branch. See
`docs/versioning.md`.
