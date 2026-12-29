# Versioning

## The schema

```
MAJOR . YY . DDD . N
  1   . 26 . 241 . 3
```

| Part | Source | Notes |
| --- | --- | --- |
| `MAJOR` | `<VersionMajor>` in `Directory.Build.props` | The only part a human edits, and only for a breaking release. |
| `YY` | Two digit year, `Australia/Sydney` | |
| `DDD` | Day of year, 1 to 366, no leading zeros | 29 August 2026 is 241. |
| `N` | Revision within that day, from 1 | Highest existing tag for that day plus one. |

`1.26.241.3` is the third release cut on 29 August 2026. All four parts are numeric and within the
16 bit limit MSBuild puts on `AssemblyVersion` components, so the same string serves as
`AssemblyVersion`, `FileVersion` and the package version.

This is not semver. It is a build stamp: the number says when something shipped, not what changed in
it. Breaking changes are communicated by bumping `VersionMajor` and by the release notes, not by the
number alone.

## How CI derives it

`.forgejo/workflows/tag-and-release.yml`, step "Compute version", on every push to `master`, `beta`
or `alpha`:

1. Read `VersionMajor` off `Directory.Build.props` with `dotnet msbuild -getProperty:VersionMajor`.
   This is an evaluation, not a build, so it runs before restore. A missing or non numeric value
   fails the run rather than silently producing a nonsense version.
2. Compute `YY` and `DDD` from the runner clock with `TZ=Australia/Sydney` set at job level.
3. List the existing tags matching `v<MAJOR>.<YY>.<DDD>.*`, strip the prefix, keep the purely
   numeric remainders, take the highest, add one. No tags for today gives `N=1`. Prerelease tags
   such as `v1.26.325.4-beta.1` are not purely numeric after the prefix, so they never count.
4. On `beta` or `alpha` only, work out the prerelease counter `M` the same way, over the tags
   matching `v<MAJOR>.<YY>.<DDD>.<N>-<label>.*`. See [Prerelease channels](#prerelease-channels).
5. Pass the result to build, test and pack as `-p:VersionPrefix=<MAJOR.YY.DDD.N>` and
   `-p:VersionSuffix=<label.M>`. The suffix is empty on `master`.

Any other branch, and any tag, fails the run at its first step. `workflow_dispatch` can be started
from any ref, so without that check a manual run from a feature branch would publish a stable
package from unreviewed code.

## Prerelease channels

| Branch | Channel | Version |
| --- | --- | --- |
| `master` | stable | `1.26.325.4` |
| `beta` | prerelease | `1.26.325.4-beta.1` |
| `alpha` | prerelease | `1.26.325.4-alpha.1` |

The branch names are a convention for every package repo, not a setting, so the workflow files
stay identical everywhere.

A prerelease is `MAJOR.YY.DDD.N-<label>.M`:

- `N` is the revision master would cut next today, computed exactly as for a stable release. A
  prerelease never consumes it: the stable counter ignores prerelease tags.
- `M` counts from 1 per label and per `N`. A new stable release, or a new day, moves `N` and starts
  `M` again at 1.

So with `v1.26.325.3` already tagged:

```
beta push    1.26.325.4-beta.1
beta push    1.26.325.4-beta.2
alpha push   1.26.325.4-alpha.1
master push  1.26.325.4
beta push    1.26.325.5-beta.1
```

This is SemVer 2.0 ordering, which NuGet follows. A prerelease sorts below the stable version with
the same numbers, so `1.26.325.4` beats every `1.26.325.4-*`. Labels compare as text, so `alpha`
sorts below `beta`. The dot before `M` makes it a separate numeric identifier, so `beta.10` sorts
above `beta.9`, which a plain `beta10` would not. NuGet clients older than 4.3 cannot see SemVer 2.0
packages at all.

Things to know when consuming a prerelease:

- Floating ranges such as `1.*` skip prereleases. Reference an explicit version, use a prerelease
  float such as `1.*-*`, or pass `--prerelease` to `dotnet add package`.
- `AssemblyVersion` and `FileVersion` come from `VersionPrefix` alone, so `1.26.325.4-beta.2` and
  `1.26.325.4` have the same assembly version. `AssemblyInformationalVersion`, which the startup log
  prints, carries the suffix (`1.26.325.4-beta.2+9f2c1ab`) and is the one that tells them apart.

`Directory.Build.props` derives `AssemblyVersion` and `FileVersion` from `VersionPrefix`, and the
SDK derives the package version from it, so one command line property stamps everything
consistently. Passing the version only to `pack` would produce a package labelled one version with
an assembly inside it labelled another.

## Reading the version at runtime

The version is already in the compiled assembly; nothing extra is generated and no build step writes
it into source. `Directory.Build.props` sets `AssemblyVersion` and `FileVersion` from
`VersionPrefix`, the SDK derives `Version`, the package version and `AssemblyInformationalVersion`
from the same property, and `GenerateAssemblyInfo` is left at its default `true`, so the compiler
emits all three attributes into the DLL.

Code that needs to act on the number reads it off the assembly. Take the assembly from a type the
package owns, not from `Assembly.GetEntryAssembly()`, or a host loading several TFM packages gets
the application's version instead of the package's:

```csharp
// 1.26.241.3 - the four numeric parts, nothing appended
var version = typeof(ImageDecoder).Assembly.GetName().Version;

// 1.26.241.3+9f2c1ab on a CI build, 1.26.241.3 on a build with no commit
var informational = typeof(ImageDecoder).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
    ?.InformationalVersion;
```

The `+<sha>` suffix catches people out. The SDK appends the commit to `AssemblyInformationalVersion`
whenever `SourceRevisionId` is set, and SourceLink sets it on every CI build, so the informational
version is not a bare version string. Anything comparing it to one has to split on `+` first.
`GetName().Version` never carries the suffix and is the better choice for a comparison.

A local build reports `<VersionMajor>.0.0.0`, the fallback in `Directory.Build.props`. That is the
deliberate signal that a build is not a release, and it applies to a version read at runtime exactly
as it applies to the package on disk.

## Why nothing is committed back

The tag history is the record of what shipped. Rewriting a version into `Directory.Build.props` and
pushing that commit to `master` would mean a bot commit per release, a push that re-triggers the
release workflow unless guarded, and a merge conflict on that line for anyone with a branch open.

The cost is that a local build does not know the version it would be released as. That is deliberate:
`VersionPrefix` falls back to `<VersionMajor>.0.0.0`, so a dev build is visibly a dev build and can
never be mistaken for a released one.

## Concurrency

The revision counter reads the tag list and writes a new tag, which is a race if two runs overlap.
The workflow declares:

```yaml
concurrency:
  group: release-${{ github.ref }}
  cancel-in-progress: false
```

so two pushes to the same branch landing seconds apart are serialised and the second sees the first
one's tag. A Forgejo instance too old to support `concurrency` ignores the block; the losing run then
has its packages skipped as duplicates and fails at the tag push, so its commit is not released.

The group is per branch, so `master`, `beta` and `alpha` runs can overlap. That is deliberate. A repo
wide group would serialise them too, but the concurrency rules cancel a pending run when another one queues behind
it in the same group, and three pushes across branches would silently drop a publish. Overlapping
runs cannot collide on a tag, because each channel's tags carry a different suffix. The race that
remains only affects ordering: a `beta` run that reads `N=4` while `master` is cutting `1.26.325.4`
publishes `1.26.325.4-beta.M` after the stable one exists. The next beta push picks up `N=5`.

The checkout uses `fetch-depth: 0`. A shallow clone carries no tags, and the counter would restart
at 1 on every run and collide with the existing release.

## Multi-package repos

Every package in a repo shares one version, taken from the one `VersionMajor` and the one run. That
is a change from `TFM Oidc .NET`, where each of the four projects carried its own `AssemblyVersion`
maintained by a Visual Studio extension and the four drifted apart. One version per repo means the
release notes, the tag and the four packages all agree, and a consumer pinning
`TFM.Oidc.Server 1.26.241.3` knows exactly which `TFM.Oidc.Core` it was built against.

The cost is that a package with no changes still gets republished on a new version. `--skip-duplicate`
makes that harmless, and the alternative was four versions nobody could reason about.

## Bumping the major

Edit `<VersionMajor>` in `Directory.Build.props` and push. The next release is
`<newmajor>.YY.DDD.1`, because no tag exists yet for that major on that day. Do it for a breaking
change to the public surface, and say what broke in the release notes.

## Tags and branches

Each stable release creates:

- a tag `v<version>`, on the released commit, carrying the Forgejo release and the `.nupkg` files;
- a branch `release/v<version>`, pointing at the same commit.

A prerelease creates only the tag, for example `v1.26.325.4-beta.1`, with a Forgejo release marked
as a prerelease. It gets no `release/` branch: the tag already pins the commit, and a branch per
alpha or beta push would bury the stable release branches. Forgejo never marks a prerelease as
Latest, so the newest stable release stays the one shown as current.

The branch is prefixed rather than named `v<version>` because a branch and a tag sharing a name make
every later `git checkout v<version>` ambiguous. Pushing the ref directly is also idempotent, so a
re-run cannot fail the way `git checkout -b` would.
