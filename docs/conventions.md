# Conventions

## Naming

| Thing | Rule | Sample |
| --- | --- | --- |
| Repo folder | Exactly the package id. No spaces, no `.NET` suffix. | `TFM.Widgets` |
| Forgejo repo | Same as the folder, on `git.twofatmonkeys.com`. | `twofatmonkeys/TFM.Widgets` |
| Package id | `TFM.` plus the area. Add a segment for a role. | `TFM.Widgets`, `TFM.Widgets.Abstractions` |
| Project folder | Exactly the package id. | `src/TFM.Widgets/` |
| Assembly and root namespace | Exactly the package id. | `TFM.Widgets` |
| Test project | Shipping project plus `.Tests`. | `tests/TFM.Widgets.Tests/` |
| Solution | Primary package id plus `.slnx`. | `TFM.Widgets.slnx` |
| Registration method | `Add` plus the area, no `TFM` prefix. | `services.AddWidgets(...)` |
| Registration namespace | `Microsoft.Extensions.DependencyInjection`, whatever folder the file sits in. | `namespace Microsoft.Extensions.DependencyInjection;` |
| Options class | Area plus `Options`. | `WidgetOptions` |
| Options section | `TFM:<Area>`. | `"TFM:Widgets"` |
| Exception type | Area plus `Exception`. | `WidgetException` |

Older repos are named inconsistently (`TFM Oidc .NET`, `TFM Google Tracking`). New ones use the
package id and nothing else, so the folder, the repo, the solution, the assembly and the package all
read the same.

### Folders inside a project

`Abstractions`, `Configuration`, `Extensions`, `Models`, `Services`. Add more when a real grouping
appears, not in anticipation of one. Interfaces live in `Abstractions`, next to nothing else.

## The public surface

TFM.Imaging is stateless decoding with no configuration and no host integration. Its surface is the
static `ImageDecoder` and the types it returns, folders are per format, and the `Add` extension,
options and startup report rules below do not apply to it.

- One `public interface` per capability, in `Abstractions`.
- The implementation is `internal sealed` and registered by the `Add` extension. A consumer never
  news it up, so the transport, the retry policy and the caching can all change without a major
  version bump.
- `InternalsVisibleTo` lists real test projects only. Every entry is a hole in the assembly boundary.
- Transport exceptions do not leak. Wrap them in the package's own exception type and keep the
  original on `InnerException`.
- Every public member that is not self explanatory gets an XML doc comment. `GenerateDocumentationFile`
  is on, so the docs ship in the package and show up in the consumer's IntelliSense.
- The registration extension lives in the `Microsoft.Extensions.DependencyInjection` namespace, not
  the package's own `Extensions` namespace. `Add<Area>` is then in scope wherever an
  `IServiceCollection` already is, with no extra `using`. The file still lives in `Extensions/`.
- **A package never refuses to start a host over its own configuration.** No `ValidateOnStart`, and
  no `ValidateDataAnnotations` that throws on first resolve. Bind through a provider that catches
  its own binding failures, report the outcome once from an `IHostedService` - `Information` with
  the settings in force when it is good, `Warning` or `Error` naming the setting when it is not -
  and disable the feature. Calls into a disabled feature throw the package's own exception type
  carrying the reason. `TFM.GoogleTracking` does this.

## Where a property belongs

| Level | File | Holds |
| --- | --- | --- |
| Repo | `Directory.Build.props` | Target frameworks, language settings, version schema, ownership, repository URL, SourceLink, pack output path. |
| Shipping projects | `src/Directory.Build.props` | `IsPackable`, doc generation, README, licence and icon packing, symbol policy. |
| Test projects | `tests/Directory.Build.props` | `IsPackable` false, `IsTestProject`, the xunit and test SDK references. |
| One package | `src/<Package>/<Package>.csproj` | `PackageId`, `Title`, `RootNamespace`, `Description`, `PackageTags`, dependencies, `InternalsVisibleTo`, embedded resources. |

`tests/Directory.Build.props` imports the repo root file directly, not `src/Directory.Build.props`,
so no packaging property can reach a test project by accident.

If you find yourself copying a property between two csproj files, it belongs one level up.

## Build settings that matter

- **`TreatWarningsAsErrors` is conditional on `ContinuousIntegrationBuild`.** A local build shows
  warnings but stays runnable, so an SDK bump that adds a new analyzer cannot block someone mid
  change. CI still refuses to publish anything that warns.
- **`DebugType` is `embedded`, and there is no `.snupkg`.** Symbols travel inside the assembly, so
  a consumer gets a usable stack trace with no symbol server involved. A symbols package built from
  an embedded pdb build is empty (`NU5017`).
- **SourceLink is on** via `PublishRepositoryUrl` and `EmbedUntrackedSources`. Combined with
  `ContinuousIntegrationBuild=true` in CI, "go to definition" on our types lands on the real source
  at the exact commit that was published. TFM.Imaging is public, so unlike the scaffold default
  (`Microsoft.SourceLink.Gitea` mapping to Forgejo) the root props register
  `git.twofatmonkeys.com` with the SDK's GitHub provider and map sources to the public GitHub
  mirror. Nobody needs Forgejo credentials to fetch them.
- **`Nullable` and `ImplicitUsings` are enabled everywhere.** A package that ships without nullable
  annotations pushes the warnings onto its consumers.

## Multi-targeting

`net8.0;net10.0` is the TFM default. This repo targets `net8.0;net9.0;net10.0;net11.0` instead, so
each runtime gets its own build (.NET 9 apps reach the zlib-ng PNG path; see `AGENTS.md`), and
`global.json` pins SDK 11, the first that builds net11.0. Package references are pinned per target
framework:

```xml
<PackageReference Include="Microsoft.Extensions.Http" Version="8.0.1" Condition="'$(TargetFramework)' == 'net8.0'" />
<PackageReference Include="Microsoft.Extensions.Http" Version="10.0.0" Condition="'$(TargetFramework)' == 'net10.0'" />
```

A single 8.0 reference used for both would work, but it forces a net10.0 consumer to carry the older
assemblies for no reason. Test projects multi-target too, so both builds are actually exercised
rather than only compiled. The release workflow reads `TargetFrameworks` off the project and installs
the matching runtimes, so changing this list needs no workflow edit.

For an ASP.NET Core only package, drop the `Microsoft.Extensions.*` references and use
`<FrameworkReference Include="Microsoft.AspNetCore.App" />` instead, which is what
`TFM.GoogleTracking` and `TFM.Paperwork` do.

## Testing

xunit, one test project per shipping project, multi-targeted. Hand written test doubles over a
mocking framework where the behaviour under test is about call counts and exception types, because
a real handler states the scenario more plainly than mock configuration does.

Cover the failure paths, not only the happy one: timeouts, retries and their exhaustion,
cancellation, malformed responses, and configuration that should be reported at startup. A test
double that captures log records is how the startup report gets asserted; see
`tests/TFM.GoogleTracking.Tests/ListLogger.cs` in TFM.GoogleTracking.

## Documentation

- `README.md` is the package README. It is packed into the `.nupkg` and is what the feed shows, so
  it is written for a consumer: install, register, use, and what happens when things go wrong.
- `docs/` holds the deeper material, one file per area.
- `AGENTS.md` records the architecture and the decisions behind it, and is updated in the same
  commit as any change to the module layout or the public interfaces. It is the one place repo
  guidance is written.
- `CLAUDE.md` is a pointer to `AGENTS.md` and nothing else. Claude Code reads `CLAUDE.md` by
  convention, so the file has to exist, but duplicating the content in it would guarantee the two
  drift apart. Other agents read `AGENTS.md` directly.
