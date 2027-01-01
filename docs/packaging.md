# Shin EditorKit package verification and release checklist

The candidate is **1.0.0-rc.12**. See the [release notes](../CHANGELOG.md#100-rc12)
and [public version list](https://www.nuget.org/packages/Shin.EditorKit.Core/#versions-body-tab).
The comparison baseline is [1.0.0-rc.11](https://www.nuget.org/packages/Shin.EditorKit.Core/1.0.0-rc.11).
The [CI run](https://github.com/toseek-samurai/shin-editor-kit/actions/runs/53124455615)
built revision `0eef2ee`. The [publication workflow](https://github.com/toseek-samurai/shin-editor-kit/actions/runs/53125560609)
published those packages, including the [TypeScript 7 checker](typescript.md). See [installation](package.md).
The [workspace experiments](../labs/README.md) are not part of the packages or
the release matrix. Neither past releases nor the [previous beta builds](beta.md)
qualify a new candidate. The [workflow](../.github/workflows/ci.yml) and the
[.NET verification tool](../eng/Packages) only build and test. Neither creates
a release, reserves an ID, requests publishing access or uploads to NuGet.

## Write release notes

Before packing, add one heading such as `## 1.0.0-rc.12` to the top of the
version list in [CHANGELOG.md](../CHANGELOG.md). Use the exact package version
and at least one nonempty bullet. Describe user-visible changes and any upgrade
steps. Keep the text readable without Markdown rendering. Do not mark a
candidate as published until the public feed has been verified.

Starting with RC.12, `dotnet pack` copies the section body into
`PackageReleaseNotes` for every package, including the optional runtime.
Missing, empty and duplicate sections block packing. The release tool also
compares the embedded `releaseNotes` in each package and symbol archive with
the changelog at the producer revision, normalizing line endings. Generate a
new CI artifact after any change. Earlier NuGet versions are not rewritten.

## Reproduce a candidate

Use a clean Git checkout, a stable .NET 10 SDK and a desktop session. From the root:

```sh
dotnet run --project eng/Packages -c Release -- pack
dotnet run --project eng/Packages -c Release -- inspect
dotnet run --project eng/Packages -c Release -- verify
```

- `pack` requires a clean checkout before and after building. HEAD, the packager's
  build revision and any CI `GITHUB_SHA` must agree. Rebuild the tool after switching
  revisions. It uses fresh intermediates, runs SDK package validation, checks the
  archives and writes `SHA256SUMS`. Choose a new ignored directory or a path outside
  the checkout. Never distribute a directory from a failed run.
  The default is `artifacts/candidate/`. For another run, append the same new
  directory to each command, for example `-- pack artifacts/try-2`.
- `inspect` checks a complete existing set, including checksums, without installing
  packages or opening windows. It is useful after downloading an Actions artifact.
- `verify` includes inspection. It builds and runs the external consumers described
  below. It needs access to nuget.org for other dependencies. Use a trusted candidate:
  this step executes code. Checksums detect changes, not publisher identity.

For everyday development, [ordinary local packs](stage-2.md#install-locally) still
go to `artifacts/packages/`. That directory can contain older builds and is **not**
a candidate feed. A local pack may include uncommitted edits while the repository
field still names HEAD. Never release such a build.

## API baseline

Compare **all nine libraries**, including WPF, against the actual signed
RC.11 archives published on nuget.org. Run from a clean candidate checkout:

```sh
dotnet run --project eng/Packages -c Release -- pack artifacts/rc.12 --baseline artifacts/api-baseline --with-typescript
dotnet run --project eng/Packages -c Release -- verify artifacts/rc.12 --with-typescript
```

`--baseline` names a cache separate from candidate output. The producer downloads
missing archives from nuget.org and checks every file, including cached copies,
against the [reviewed SHA-256 pins](../eng/Packages/ApiBaseline.cs). A mismatch
or a different set of libraries stops packing. Do not refresh hashes on failure.
When changing the baseline, verify all payloads against the corresponding release
artifact (except the added gallery signature), then review the pins and version
together. The SDK receives explicit `Shin.EditorKit.*` package paths; assembly
names remain `EditorKit.*`. CI uploads only the new candidate and its symbols.

For the 1.0 freeze the SDK uses strict baseline validation in both directions,
including parameter names. Review additions as well as removals. It does not guarantee source
compatibility for every overload, binary binding in older hosts, or runtime
behavior. Rebuild consumers. The asset-only runtime is verified separately.
RC.12 adds `LanguageAnalysis.Notices`. The [two accessor entries](../src/EditorKit.Core/ApiAdditions.RC11.xml)
apply only to Core versus RC.11. Remove the file and its project item when
advancing the baseline. Do not generate or accept other exceptions in CI.
Packing without `--baseline` is a local packaging check, not RC qualification.

## Optional TypeScript runtime

The default set remains nine library/symbol pairs. To also produce the
asset-only `Shin.EditorKit.TypeScript.Runtime` package, use the same flag at
every step. No Node installation, npm or source checkout of a consuming
application is needed.

```sh
dotnet run --project eng/Packages -c Release -- verify-runtime-inputs
dotnet run --project eng/Packages -c Release -- pack artifacts/runtime-test --with-typescript
dotnet run --project eng/Packages -c Release -- inspect artifacts/runtime-test --with-typescript
dotnet run --project eng/Packages -c Release -- verify artifacts/runtime-test --with-typescript
```

Only the [producer](../eng/Packages/TypeScriptAssets.cs) downloads upstream
archives. The first command is a preflight; packing also verifies the inputs.
Both reuse the ignored `artifacts/verified-inputs` cache and recheck every
digest. Missing inputs require network access; a bad digest stops the build.
Review the pinned [Node.js 24.24.0 checksums](https://nodejs.org/dist/v24.24.0/SHASUMS256.txt)
and npm SHA-512 integrity values for [TypeScript 7.1.2](https://registry.npmjs.org/typescript/7.1.2), its native RID packages, [TypeScript 5.9.3](https://registry.npmjs.org/typescript/5.9.3),
[@types/lodash 4.17.28](https://registry.npmjs.org/@types%2flodash/4.17.28)
and [Day.js 1.11.23](https://registry.npmjs.org/dayjs/1.11.23) on updates.
Review the selected files and [payload fingerprints](../src/EditorKit.JavaScript/RuntimePayload.cs)
separately. The pack includes Node, native tsc, the TypeScript 7 API, typescript.js, ECMAScript declarations,
selected library types and upstream notices. It does not ship npm, npx or
the implementations of Lodash and Day.js. The runtime has no library DLL or symbol package.

The [transitive targets](../eng/TypeScriptRuntime/Shin.EditorKit.TypeScript.Runtime.targets)
copy common files and one native Node/tsc pair to `EditorKit-TypeScript/` beside
the final host. The RID is the publish/build target, otherwise the SDK host:
`osx-arm64`, `linux-x64` (glibc) or `win-x64`. Other targets must omit this
package. Ship this directory intact, even for single-file apps. Preserve Unix
execute permissions when archiving and test the final installed app. The SDK
rejects unrecognized payloads; it never installs a replacement or searches PATH.
See [embedding](embedding.md#optional-typescript-inference) for both provider options.

On macOS preserve the upstream Node signature. The installed factory accepts
the same bytes as the producer, including the license file. Do not force a
recursive re-sign of the bundle or add a toolchain-specific fingerprint.
The [probe](../eng/Packages/Consumers.cs) keeps the app host in `Contents/MacOS`,
Node and tsc in `Contents/Helpers` and managed files and declarations in `Contents/Resources`.
Relative links within the bundle retain the published paths. The host signs
the outer bundle, verifies it with `codesign --verify --deep --strict` and
compares both binaries with their published bytes. Link `Contents/Helpers/lib.d.ts` to
`../Resources/EditorKit-TypeScript/lib.d.ts`: native tsc looks next to its real executable.
See [Apple TN2206](https://developer.apple.com/library/archive/technotes/tn2206/_index.html)
on nested code and resource placement. This probe uses an ad hoc identity;
it does not qualify Developer ID signing or notarization.

## What CI checks

Pull requests, pushes to main and manual runs use read-only repository permissions.
After preparing the API baseline, the Ubuntu producer packs the portable solution, the additional WPF
project and the optional runtime once for the entire matrix.
It retains one candidate artifact for seven days. The artifact exists **before**
the matrix finishes; its existence does not imply success.

| Runner | From the checkout | From the same candidate |
| --- | --- | --- |
| Ubuntu 24.04 x64 | Portable build and tests | Tests and Playground smoke on X11 via Xvfb |
| macOS 15 arm64 | Portable build and tests | Tests and Playground smoke |
| Windows 2025 x64 | Both solutions and portable tests | Tests, Playground, WPF and WinForms smokes |

The matrix does not stop other OS jobs after the first failure. On failure,
available synthetic window renders under `artifacts/smoke/` are kept for three days.
The Linux display command is `xvfb-run -a -s "-screen 0 1600x1000x24" dotnet run --project eng/Packages -c Release --no-build -- verify --with-typescript`
after the Release build and dependency installation shown in the workflow.
See the [manual qualification matrix](stage-6.md#input-and-accessibility)
for screen readers, physical displays and follow-up input checks.

### Package contract

The [allowed dependency graph](../eng/Packages/PackageSet.cs) lists nine libraries:
Core, Json, CSharp, JavaScript, Markdown, Sql, Lsp, Avalonia and Wpf under
`Shin.EditorKit.*`. One version comes from [Directory.Build.props](../Directory.Build.props).
Core has no package dependencies. Only Wpf targets Windows. Neither the benchmark
editor, sample applications, font nor server binaries belong in these packages.

Each library must have one DLL and XML documentation, its [own README](package.md#package-map), a product icon,
Apache-2.0 metadata, author, tags, project URL, repository and full commit.
The library and runtime checks compare each packed README with its project source
and the embedded icon with [the product mark](shin-editorkit.png). The
[Playground smoke](playground.md#smoke-tests-and-benchmarks) exports the mark at
128 x 128 alongside its screenshots. Use absolute image URLs from
[a supported host](https://learn.microsoft.com/en-us/nuget/nuget-org/package-readme-on-nuget-org)
in package READMEs, and keep the referenced images available after release.

Each companion [symbol package](https://learn.microsoft.com/nuget/create-packages/symbol-packages-snupkg)
must contain the matching portable PDB. Debug paths must be mapped. For 64-character
Git revisions the SDK 10 Source Link workaround keeps the full hash and embeds
source in the PDB. The verifier checks the [embedded source records](https://github.com/dotnet/runtime/blob/main/docs/design/specs/PortablePdb-Metadata.md#embedded-source-c-and-vb-compilers).

### External applications

The [consumer check](../eng/Packages/Consumers.cs) copies the test and host sources
outside the checkout. It converts library references to exact package versions there,
compiles the Orbit example as host code, and uses a fresh package directory per run.
The desktop hosts get Core transitively. No project reference or DLL copy is allowed.
[Package source mapping](https://learn.microsoft.com/nuget/consume-packages/package-source-mapping)
limits EditorKit IDs to the candidate feed. The tool also compares resolved IDs,
versions and NuGet SHA-512 values in each assets file with the actual archives.
The temporary restore cache and build outputs are removed after the run; the input candidate
is preserved. [Avalonia build telemetry](https://github.com/AvaloniaUI/Avalonia/wiki/Telemetry)
is disabled for the check so its collector does not hold the Windows cache open.

After the full installed test run, a separate process repeats SQL, PostgreSQL
plan and template tests with a 256 MiB managed heap limit and a two-minute
deadline. Failure, skipped tests or a missing suite stop verification. The
limit does not cover process RSS, package restore, the UI or compiler workers.

With `--with-typescript`, the test consumer and the optional endurance
probe opt into the runtime. The
verifier also publishes that host to a separate directory and runs the checker
tests with an empty PATH, no external tool overrides and no skipped tests.
An invalid parent `NODE_OPTIONS` value catches accidental inheritance by Node.
On macOS it repeats them inside an ad hoc signed and verified test bundle.
The ordinary sample hosts must not pick up the runtime.

## Before a future publication

1. Confirm ownership and availability of **every** package ID and the intended NuGet
   account. A missing version list is not a reservation. Review the version, release
   notes, public surface, dependency licenses and any changes to bundled assets.
2. Run the [API comparison](#api-baseline), review behavioral compatibility and
   exercise a real embedding application with the candidate packages. Before Stable,
   complete the [manual matrix](stage-6.md#input-and-accessibility) for keyboard input,
   screen readers, high contrast and physical display changes. Record OS, scales,
   application revision and results without customer data. Physical IME coverage is
   a low-priority follow-up, not a release gate.
3. Require a reviewed, clean main revision and successful jobs for that exact SHA.
   Inspect the corresponding artifact on that checkout, including the packaged
   README and embedded sources. Never use PR artifacts, mixed directories or a rebuild
   with the same version. If the artifact expired, repeat the entire verification.
4. For an explicitly approved prerelease, use the [manual workflow](#manual-prerelease)
   below. Keep credentials and publication permissions out of build and PR jobs.
5. Verify every version, symbol and a fresh install from the public feed. Stop and
   reconcile any partial publication; never silently skip duplicates.

## Stable readiness

- Run the [API baseline](#api-baseline) and repeat the [SQL checks](stage-5.md#validation-boundary)
  with the installed candidate. Keep escaped literals, unfinished input, offsets
  and later completions covered, including in a memory-limited process.
- Run the [TypeScript endurance probe](performance.md#typescript-service-endurance)
  against the candidate with its bundled runtime. Record the artifact, platform,
  worker lifetimes and memory trend separately from the desktop measurements.
- Recheck the final candidate in a clean consumer, complete the required
  [accessibility and display checks](stage-6.md#input-and-accessibility) and
  run the same release artifacts on all supported platforms.
- The current workflow cannot publish a stable version. Review a separate,
  explicit Stable release path with the same artifact and approval requirements.
  A green prerelease is not authorization to publish Stable.

## Manual prerelease

The [release workflow](../.github/workflows/publish.yml) accepts only `X.Y.Z-rc.N`.
It never runs on push. The GitHub environment `nuget` must restrict deployments
to the `main` branch, require the owner's review and set `NUGET_USER` to the NuGet
profile name. Limit [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
to this repository, `publish.yml`, that environment and `Shin.EditorKit.*`.

1. Choose **Publish Shin EditorKit prerelease** on `main`, the successful
   **push** CI run ID and the exact version. Leave **publish** unchecked for a dry run.
2. Review the source commit, artifact ID, nine library/symbol pairs and optional
   runtime in the summary. The inspector checks out the producer revision, not
   the release workflow revision. It does not rebuild packages. An HTTP 404 is
   only a preflight check, not a reservation of an ID.
3. For the real release, submit the same inputs with **publish** checked. Inspect
   the summary again before approving the `nuget` deployment. The approved job
   retrieves the same immutable artifact and checks its manifest again. Only that
   job can request a short-lived publishing credential. It has no source checkout.
4. Core is submitted first. The job waits for its public manifest before pushing
   the remaining packages and their symbols (up to 20 minutes for indexing).
   Never rerun after a partial upload
   without first reconciling the public package and symbol state.

### Resume after Core

If only Core and its symbol package were accepted, wait until both are available.
Do not retry the failed job. Dispatch `publish.yml` on main with the **original**
green push CI run ID and version, `resume_after_core` enabled and `publish` off.
The read-only inspector requires a public Core manifest, identical package entries
apart from NuGet's added signature, a byte-identical symbol archive, and HTTP 404
for every other package manifest. The verifier comes from the workflow commit;
the candidate is never rebuilt. Any other partial state requires separate review.

Confirm the same artifact ID and manifest, then dispatch with both options on.
The owner must approve the new deployment. Only the eight adapters with symbols
and the asset-only runtime are pushed. Never use a blanket duplicate skip.

## Licenses

The [Apache-2.0 license](../LICENSE) covers Shin EditorKit. The package references use
the upstream licenses of Avalonia, Roslyn and StreamJsonRpc (MIT), Markdig
(BSD-2-Clause), Acornima (BSD-3-Clause) and
[SqlParserCS at its package revision](https://github.com/TylerBrinks/SqlParser-cs/blob/d95fb53f6bbee0a0aa6d8143a8cdd3e51d690fac/LICENSE)
(MIT). The [Lucide notice](../samples/EditorKit.Playground/Assets/Lucide/LICENSE)
travels with the Playground asset, not the libraries.
