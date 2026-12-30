# Local beta qualification

The first internal beta is **0.2.0-beta.1**. It is not a public package, a stable API
commitment or a release tag. The previous local package baseline is 0.1.0-preview.13.
An embedding application must continue to pin exact package versions. Keep the candidate
feed separate from ordinary build output; use the [verification commands](packaging.md).

## Sixteenth candidate

**0.2.0-beta.16** fixes the Windows Node startup failure in beta.15. Clearing
the environment removed `SystemRoot`: the packaged Windows Node process
exited with code 134 before TypeScript could return a schema. The provider
now supplies only the OS Windows directory on that platform. The published
consumer checks also reject accidental inheritance of parent Node options.

The same local [candidate](packaging.md#optional-typescript-runtime) ran
natively on each platform. No tests were skipped. The published checker
column is a repeat of the focused tests, not additional coverage.

| Environment | NuGet consumer | Published checker | Desktop smokes |
| --- | ---: | ---: | --- |
| Windows 11 Pro x64, SDK 10.0.204 | 425 | 14 | Avalonia, WPF, WinForms |
| Ubuntu 24.04 x64 under WSL2 / WSLg, SDK 10.0.405 | 425 | 14 | Avalonia |
| macOS arm64 | 425 | 14 before and after ad hoc signing | Avalonia |

WSLg is not a standalone Linux desktop. These fixture runs do not qualify
physical display changes, real IME, accessibility hardware or installers.

## Fifteenth candidate

**0.2.0-beta.15** supersedes beta.14 for the optional TypeScript runtime.
It supports local macOS app bundles using a non-dotted directory and a
separately pinned ad hoc signature variant. All 423 source and 425 installed
tests passed on macOS arm64. All 14 checker tests passed both from publish
and after ad hoc signing with an empty PATH. The native Playground and a
self-contained desktop consumer passed their smoke tests. Linux x64 and
Windows x64 were initially cross-published only. The subsequent native
Windows run failed seven checker tests; use beta.16 or later.

## Fourteenth candidate

**0.2.0-beta.14** adds the optional EditorKit.TypeScript.Runtime asset
package. The normal editor packages have no runtime dependency. See
[packaging](packaging.md) for candidate production and platform checks.

The package tests passed but the dotted runtime directory failed macOS
bundle signing. Do not distribute that candidate.

## Thirteenth candidate

**0.2.0-beta.13** allows a declaration to carry both known fields and an
open dictionary. Unspecified keys stay unknown, including inside arrays.

On macOS arm64 with Node 24.19.0 and TypeScript 5.9.3, all 423 tests passed
from source and through isolated package consumers, including the optional
tests. All nine package/symbol pairs passed inspection. The native package
Playground and the desktop pilot with and without the checker passed.
For 12 local authoring samples with matched declarations, inferred schemas
matched the reference implementation after normalization. Eight were complete;
four remained partial. This is not a full language conformance or release gate.

## Twelfth candidate

**0.2.0-beta.12** preserves nullable open objects during semantic inference.
An unknown dictionary value remains unknown instead of erasing the object
and its null alternative. Such a proposal still requires review.

## Eleventh candidate

**0.2.0-beta.11** lets a host pass trusted TypeScript declaration text
as virtual files. The SDK still needs no vendor packages of its own.

## Tenth candidate

**0.2.0-beta.10** adds the optional TypeScript output provider to
EditorKit.JavaScript and structural schema merging to EditorKit.Json. No
runtime or compiler is installed or discovered automatically. See the
[embedding guide](embedding.md#optional-typescript-inference).

## Ninth candidate

**0.2.0-beta.9** keeps distinct bindings for alternative paths, handles
array transformations and simple synchronous local functions, and avoids
reattaching an existing JSON node when branch schemas coincide.

On macOS arm64, 404 tests passed from source and 404 through the isolated
package consumer. All nine archive/symbol pairs passed inspection. The
package Playground and the desktop pilot passed native smoke tests. The
pilot checked that a filtered array and a synchronous projection retain a
declared result type across an empty early return. This is local evidence,
not proof that all real-world scripts can be inferred. No Windows or Linux
qualification or public package release is claimed for this candidate.

## Eighth candidate

**0.2.0-beta.8** lets hosts declare synchronous observers so logging simple
values does not erase known result types. Unknown calls, shadowed names and
arguments with nested effects remain conservative.

On macOS arm64, 352 tests passed from source and 352 from the isolated
package feed. All nine package/symbol pairs passed inspection. The package
Playground and the desktop pilot passed their native editor smoke tests,
including a published array projection after logging in the pilot. This
candidate has not been qualified here on Windows or Linux or published.

## Seventh candidate

**0.2.0-beta.7** adds bounded host-function references, incomplete-shape reasons
and return analysis for static spreads, simple conversions and try/catch paths.
All reference resolution and type checks are local to the supplied context.

## Sixth candidate

**0.2.0-beta.6** introduces optional [JavaScript result checking and inference](embedding.md#return-contracts)
for function bodies. It accepts a host-supplied JSON return contract and reports
advisory diagnostics. It never evaluates source or contacts a server.

## Fifth candidate

**0.2.0-beta.5** adds schema probing and [JSON property editing](embedding.md#json-property-editing).
The pilot now consumes Core, Avalonia, Json, Sql and JavaScript packages.
On macOS arm64, 310 portable tests passed from source and 310 passed in the
isolated package consumer. The package-based Avalonia Playground smoke passed,
and all nine package/symbol pairs passed inspection. The separate desktop
pilot exercised SQL suggestions, bound calls, header completions, JSON property
edits and comparison views. The WPF package was built but not run on Windows.
This is local qualification, not a release or a cross-platform CI result.

## Fourth candidate

**0.2.0-beta.4** adds [host contexts](embedding.md#use-a-host-context) for
JavaScript and SQL, and token-only comparisons. The editor hides the active
line's inline message while suggestions are open, keeping diagnostics available.
Hosts supply signatures and field shapes, not parsers or completion edits.

## Third candidate

**0.2.0-beta.3** distinguishes manual completion from typing and exposes
[SQL lookup planning](embedding.md#on-demand-database-names) for incomplete host
catalogs. No connection or database client is included. On macOS arm64 the
portable suite passed from source and from the inspected local feed (271/271
each). The native Playground passed on both paths, including typing versus
command dispatch. All nine package/symbol pairs passed inspection. Windows and
Linux results below do not qualify this candidate.

## Second candidate

**0.2.0-beta.2** adds [snapshot comparison](embedding.md#side-by-side-comparison).
Its separate local feed passed inspection for all nine archive pairs on macOS
arm64. All 252 tests passed from source and through package references; both
Playground smokes passed after isolating scripted keyboard input from native
input in the smoke host. Normal interactive keyboard handling is unchanged.
The previous Windows and Linux results below apply only to beta.1.

## First candidate evidence

The same nine library archives and nine symbol archives passed inspection on all
three hosts. These are local observations from installed packages, not CI results.

| Host | Tests from packages | Native smoke |
| --- | ---: | --- |
| macOS arm64 | 249 passed | Avalonia |
| Windows 11 x64 | 249 passed | Avalonia, WPF and WinForms bridge |
| Ubuntu x64 via WSLg | 249 passed | Avalonia on the virtual desktop |

The WPF check exercised UI Automation and simulated 100%, 125%, 150% and 200%
root scaling. None of 100 detached WPF controls remained reachable. This does
not exercise physical display changes or certify screen readers.

- SDK API comparison against preview.13 covers portable and Windows packages. This checks
  signatures, not runtime compatibility or all possible source-level uses.
- The editor implementation exercised by the [endurance run](performance.md#subsequent-endurance-checks)
  is unchanged by the beta version change. The large-file and endurance probes measure
  different workloads. Neither measures physical presentation latency.
- Mac operator report: VoiceOver read focus, selection, the pinned view and the diagnostic
  in the supplied walkthrough. Moving a wrapped document between displays with different
  scales preserved selection and caret alignment. The ABC/US dead-key composition, cancellation
  and one-step undo check passed. The exact display models and scales were not recorded.
  A dead key is **not** a Japanese or Chinese candidate-window test.
- The first application pilot used native Avalonia controls in a separate .NET desktop
  repository. Its original adapters owned query-body JavaScript, scope-specific vocabulary,
  SQL metadata, JSON input/output and reviewed saves. No application code, credentials,
  business schemas, service dependencies or customer data belong in these packages.
  The host restored four exact packages (Core, Avalonia, Json and Sql), verified
  their bytes against the local feed and exercised a separate JavaScript adapter.
  Its native fixture covered navigation, completion, a tab switch with unsaved
  changes, read-only comparison and disposal on session lock. Synthetic integration
  tests are distinct from a live service check.

## Gates at the end of beta

These were the outstanding checks at that milestone. For current priorities see
the [release checklist](packaging.md#before-a-future-publication).

Before wider distribution, run the [manual matrix](stage-6.md#input-and-accessibility)
with East Asian IMEs, physical Windows scaling, Narrator and high contrast; test sustained
use in the host with authorized real data. Recheck the exact release revision and package
contents on each target. Reassess API stability and licensing before a public release.
There is no automatic publication step or new general-purpose IDE in this milestone.
