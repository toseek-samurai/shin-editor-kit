# Package verification and release checklist

EditorKit is in [local beta](beta.md). The [workflow](../.github/workflows/ci.yml) and the
[.NET verification tool](../eng/Packages) only build and test. Neither creates
a release, reserves an ID, requests publishing access or uploads to NuGet.

## Reproduce a candidate

Use a Git checkout, a stable .NET 10 SDK and a desktop session. From the root:

```sh
dotnet run --project eng/Packages -c Release -- pack
dotnet run --project eng/Packages -c Release -- inspect
dotnet run --project eng/Packages -c Release -- verify
```

- `pack` builds into fresh intermediates, runs SDK package validation, checks the
  archives and writes `SHA256SUMS`. It needs an empty or missing output directory.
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

## Optional TypeScript runtime

The default set remains nine library/symbol pairs. To also produce the
asset-only `EditorKit.TypeScript.Runtime` package, use the same flag at
every step. No Node installation, npm or source checkout of a consuming
application is needed.

```sh
dotnet run --project eng/Packages -c Release -- verify-runtime-inputs
dotnet run --project eng/Packages -c Release -- pack artifacts/verified-0.2.0-beta.16 --with-typescript
dotnet run --project eng/Packages -c Release -- inspect artifacts/verified-0.2.0-beta.16 --with-typescript
dotnet run --project eng/Packages -c Release -- verify artifacts/verified-0.2.0-beta.16 --with-typescript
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

The [transitive targets](../eng/TypeScriptRuntime/EditorKit.TypeScript.Runtime.targets)
copy common files and one native executable to `EditorKit-TypeScript/` beside
the final host. The RID is the publish/build target, otherwise the SDK host:
`osx-arm64`, `linux-x64` (glibc) or `win-x64`. Other targets must omit this
package. Ship this directory intact, even for single-file apps. Preserve Unix
execute permissions when archiving and test the final installed app. The SDK
rejects unrecognized payloads; it never installs a replacement or searches PATH.
See [embedding](embedding.md#optional-typescript-inference) for both provider options.

On macOS the hyphen in the directory name matters: a dotted directory under
`Contents/MacOS` failed as an unrecognized nested bundle. Local ad hoc signing
with `codesign --force --deep --sign -` rewrites Node. The factory permits the
exact upstream fingerprint and one separately reviewed ad hoc fingerprint,
including the license file. Input and archive checks accept only upstream
bytes. The common files are checked identically in both cases. A different
signing toolchain or identity needs its own qualification; do not disable
the check or copy a hash from an untrusted installation.

## What CI checks

Pull requests, pushes to main and manual runs use read-only repository permissions.
The Ubuntu producer packs the portable solution, the additional WPF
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
Hardware IMEs, screen readers and moving windows between physical displays still
need [manual qualification](stage-6.md#input-and-accessibility).

### Package contract

The [allowed dependency graph](../eng/Packages/PackageSet.cs) lists nine libraries:
Core, Json, CSharp, JavaScript, Markdown, Sql, Lsp, Avalonia and Wpf under
`EditorKit.*`. One version comes from [Directory.Build.props](../Directory.Build.props).
Core has no package dependencies. Only Wpf targets Windows. Neither the benchmark
editor, sample applications, font nor server binaries belong in these packages.

Each library must have one DLL and XML documentation, a [README](package.md),
Apache-2.0 metadata, author, tags, project URL, repository and full commit.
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
2. Run [baseline API comparison](stage-6.md#verification-and-compatibility) against a previous trusted set,
   when available. Unpublished baseline packages are not expected on a fresh runner.
   Never substitute a similarly named public package. Review behavioral compatibility too.
3. Require a reviewed, clean main revision and successful jobs for that exact SHA.
   Inspect the corresponding artifact on that checkout, including the packaged
   README and embedded sources. Never use PR artifacts, mixed directories or a rebuild
   with the same version. If the artifact expired, repeat the entire verification.
4. Only after explicit approval, design a separate protected release workflow with
   [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing).
   Scope it to the intended repository, workflow and environment. Keep release
   credentials and write permissions out of build and PR jobs.
5. For that future release, make Core available before the adapters. Verify every
   version, symbol and a fresh install from the public feed. Stop and reconcile any
   partial publication; never silently skip duplicates.

The [Apache-2.0 license](../LICENSE) covers EditorKit. The package references use
the upstream licenses of Avalonia, Roslyn and StreamJsonRpc (MIT), Markdig
(BSD-2-Clause), Acornima (BSD-3-Clause) and
[SqlParserCS at its package revision](https://github.com/TylerBrinks/SqlParser-cs/blob/d95fb53f6bbee0a0aa6d8143a8cdd3e51d690fac/LICENSE)
(MIT). The [Lucide notice](../samples/EditorKit.Playground/Assets/Lucide/LICENSE)
travels with the Playground asset, not the libraries.
