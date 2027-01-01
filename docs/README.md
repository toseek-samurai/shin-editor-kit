# Shin EditorKit documentation

[Project](../README.md) · [Quickstart](package.md) · [Playground tour](playground.md) · [Glossary](../GLOSSARY.md)

## Start with a host

| I want to... | Read | Run or inspect |
| --- | --- | --- |
| Put an editor in an Avalonia window | [First view](embedding.md#first-view) | [Playground](../samples/EditorKit.Playground) |
| Use WPF or host a control in WinForms | [Windows setup](stage-6.md) | [WPF](../samples/EditorKit.WpfProbe) / [WinForms](../samples/EditorKit.WinForms) |
| Work without a window | [Snapshots and transactions](stage-1.md) | [Core](../src/EditorKit.Core) |
| Add controls for search, replace or multiple carets | [Commands and selections](stage-2.md#commands-and-visual-lines) | [Find bar](../samples/EditorKit.Playground/MainWindow.Find.cs) |
| Customize colors, actions or shortcuts | [Commands and appearance](stage-7.md) | [Shared adapter code](../src/Shared) |
| Edit rich messages in Avalonia | [Message composer](composer.md) | [Markdown storage](../src/EditorKit.Markdown) |

Read [ownership and lifecycle](embedding.md#ownership-and-lifecycle) before saving asynchronously,
sharing a document or replacing a provider while a request is in flight.

## Teach the editor about your application

For experimental project-wide bindings, selector navigation and additional
syntax grammars, see the separate [Workspace lab](../labs/README.md) and its
[incremental Tree-sitter adapter](../labs/EditorKit.TreeSitter/README.md).

- [JSON schemas](stage-3.md#use-json-in-a-host): describe fields, suggest allowed values and report errors.
- [SQL metadata](stage-5.md#supply-sql-metadata): select a dialect, supply catalogs [on demand](embedding.md#on-demand-database-names) and attach a [PostgreSQL plan](stage-5.md#postgresql-query-plans).
- [JavaScript](embedding.md#javascript-function-bodies): define globals, functions and [return contracts](embedding.md#return-contracts). Add [TypeScript inference](embedding.md#optional-typescript-inference) only for explicit checks.
- [TypeScript](typescript.md): bind named schemas, check async bodies with the native compiler and supply rules for host APIs.
- [Language injections](stage-4.md): route Markdown fences and tagged templates to other providers.
- [C# with Roslyn](stage-5.md#c-with-roslyn) and [local LSP sessions](lsp.md): choose in-process or external analysis.
- [Workspace SDK with Pyright](../labs/EditorKit.Workspace.Lsp/README.md): try cross-file navigation, versioned diagnostics and reviewed imports in the source lab.
- [Your own provider](embedding.md#write-a-provider): add suggestions, [diagnostics](embedding.md#display-diagnostics) and [undoable fixes](embedding.md#offer-explicit-fixes). See [Orbit](../samples/EditorKit.Orbit).

## Evaluate a build

- [Changelog](../CHANGELOG.md): release notes for each candidate, including the first public NuGet packages.
- [Package map and RC.4 migration](package.md) · [Candidate checks and compatibility](packaging.md)
- [Desktop endurance and large buffers](performance.md) · [TypeScript endurance](performance.md#typescript-service-endurance) · [Input and accessibility](stage-6.md#input-and-accessibility)
- Historical evidence: [original host comparison](stage-0.md) and [beta qualification](beta.md). These results describe those builds only.
