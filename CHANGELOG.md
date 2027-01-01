# Shin EditorKit changelog

The newest candidate is listed first. See [NuGet](https://www.nuget.org/packages/Shin.EditorKit.Core/#versions-body-tab)
for published versions and the [package guide](docs/package.md) for installation and migration.
RC.5 was the first public NuGet release. RC.1 through RC.4 were local candidates.
Earlier qualification results are in the [beta notes](docs/beta.md).

## 1.0.0-rc.12

- SQL: preview keyword case changes in queries and JavaScript templates without changing strings, comments or interpolated expressions.
- JavaScript and TypeScript: recognize local names in nested destructuring and reuse unchanged host declarations across edits.
- LSP: request folding ranges from compatible servers, send incremental changes and invalidate stale diagnostics when a dependency changes.
- Core: use LanguageAnalysis.Notices for a Problems panel without adding inline markers. Embedded languages map notices back to the host document.
- The Workspace and IDE labs are available from source only. They are not included in the NuGet packages.

## 1.0.0-rc.11

- JavaScript and TypeScript editors keep their own copies of host schemas so the caller can dispose the original JSON document.
- Package verification repeats SQL, template and query plan checks under a managed memory limit.

## 1.0.0-rc.10

- TypeScript function bodies use native TypeScript 7 diagnostics and configurable checks for host calls.
- Windows: refresh diagnostics after same-length edits to a virtual document.

## 1.0.0-rc.9

- Preserve array types and parameter contracts when checking TypeScript function bodies against host declarations.

## 1.0.0-rc.8

- Add strict TypeScript function-body editing with host-provided schemas and return types.

## 1.0.0-rc.7

- Compose rich messages in Avalonia with native text input, inline formatting and Markdown interchange.

## 1.0.0-rc.6

- Preserve PostgreSQL JSON operands when analyzing SQL expressions.
- Compare library APIs with the published RC.5 packages.

## 1.0.0-rc.5

- Publish the libraries and optional TypeScript runtime under Shin.EditorKit.* package IDs. Assembly and namespace names remain EditorKit.*.
- Add package-specific quickstarts and examples for embedding the editor.

## 1.0.0-rc.4

- Keep SQL highlighting active while a literal is unfinished and bound the work spent parsing escape sequences.

## 1.0.0-rc.3

- Preserve the upstream Node.js signature when embedding the optional runtime in a macOS application bundle.

## 1.0.0-rc.2

- Add host-aware JavaScript diagnostics and bind reports to the document revision they describe.

## 1.0.0-rc.1

- Begin release candidate qualification with API comparison against beta.16 and source revision checks for packages.
