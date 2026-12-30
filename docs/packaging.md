# Shin EditorKit package verification and release checklist

Shin EditorKit **1.0.0-rc.5** is a [published prerelease](https://www.nuget.org/packages/Shin.EditorKit.Core/1.0.0-rc.5).
The [CI run](https://github.com/toseek-samurai/shin-editor-kit/actions/runs/52811031860)
and [publication](https://github.com/toseek-samurai/shin-editor-kit/actions/runs/52813617905)
used the same candidate from revision `22cd59b`. [Install from NuGet](package.md) to use it.
Results for the
[previous beta builds](beta.md) are not RC results. The [workflow](../.github/workflows/ci.yml) and the
[.NET verification tool](../eng/Packages) only build and test. Neither creates
a release, reserves an ID, requests publishing access or uploads to NuGet.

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

For RC qualification compare **all nine libraries**, including WPF, to the
unpublished RC.4 API. Prepare the reference set once from the frozen
revision, separate from the candidate. In a local shell without CI variables:

```sh
git worktree add --detach artifacts/baseline-source 40dd9714188087f7ed35a8037dff75a3f77dd5021fc23a11d112417d1154bbc5
cd artifacts/baseline-source
dotnet run --project eng/Packages -c Release -- pack artifacts/baseline
cd ../..
dotnet run --project eng/Packages -c Release -- pack artifacts/rc.5 --baseline artifacts/baseline-source/artifacts/baseline --with-typescript
dotnet run --project eng/Packages -c Release -- verify artifacts/rc.5 --with-typescript
```

The baseline directory must contain exactly the nine package/symbol pairs and
their manifest. A matching version alone is insufficient. The tool checks
the pinned Git revision, contents and checksums before passing local archive
paths to SDK ApiCompat. No lookup by unpublished package ID is involved.
RC.4 used the original `EditorKit.*` package IDs. Only that frozen baseline
uses the old naming and gallery checks. The candidate uses `Shin.EditorKit.*`
and preserves the original assembly and namespace names. See [upgrading](package.md#upgrading-from-rc4).
The CI producer checks out the baseline separately and only uploads the RC set.
The two revision pins in the workflow and packager must be reviewed together.

The SDK checks backward compatibility, including parameter names. It does not guarantee source
compatibility for every overload, binary binding in older hosts, or runtime
behavior. Rebuild consumers. The asset-only runtime is verified separately.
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
and npm SHA-512 integrity values for [TypeScript 5.9.3](https://registry.npmjs.org/typescript/5.9.3),
[@types/lodash 4.17.28](https://registry.npmjs.org/@types%2flodash/4.17.28)
and [Day.js 1.11.23](https://registry.npmjs.org/dayjs/1.11.23) on updates.
Review the selected files and [payload fingerprints](../src/EditorKit.JavaScript/RuntimePayload.cs)
separately. The pack includes Node, typescript.js, ECMAScript declarations,
selected library types and upstream notices, not npm, npx, the CLI or vendor
JavaScript implementations. The runtime has no library DLL or symbol package.

The [transitive targets](../eng/TypeScriptRuntime/Shin.EditorKit.TypeScript.Runtime.targets)
copy common files and one native executable to `EditorKit-TypeScript/` beside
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
Node in `Contents/Helpers` and managed files and declarations in `Contents/Resources`.
Relative links within the bundle retain the published paths. The host signs
the outer bundle, verifies it with `codesign --verify --deep --strict` and
compares Node with the published executable before running inference.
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

With `--with-typescript`, only the test consumer opts into the runtime. The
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

- Resolve the [PostgreSQL JSON operator issue](stage-5.md#validation-boundary).
  Compare tight and spaced text keys, numeric operands, casts, newlines and
  later parameter completion. Check spans against the original snapshot and
  keep the unfinished-literal tests. Exercise the lexer in bounded processes.
- Compare the next candidate to the first public package set, RC.5. The RC.4
  baseline in CI predates the `Shin.` package prefix. Update the producer,
  archive checks and MSBuild baseline paths together; keep the DLL names intact.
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
   the remaining packages and their symbols. Never rerun after a partial upload
   without first reconciling the public package and symbol state.

## Licenses

The [Apache-2.0 license](../LICENSE) covers Shin EditorKit. The package references use
the upstream licenses of Avalonia, Roslyn and StreamJsonRpc (MIT), Markdig
(BSD-2-Clause), Acornima (BSD-3-Clause) and
[SqlParserCS at its package revision](https://github.com/TylerBrinks/SqlParser-cs/blob/d95fb53f6bbee0a0aa6d8143a8cdd3e51d690fac/LICENSE)
(MIT). The [Lucide notice](../samples/EditorKit.Playground/Assets/Lucide/LICENSE)
travels with the Playground asset, not the libraries.
