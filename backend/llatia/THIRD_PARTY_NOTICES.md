# LLATIA Desktop third-party notices

This repository contains third-party packages, runtime assets, and skill data.
Each component remains under its own terms; LLATIA's root LICENSE does not
replace them. Formal releases also contain a resolved NuGet NOTICE and a
CycloneDX SBOM for the exact build.

The skill inventory is checked against
`packaging/compliance/skill-license-policy.json`. A missing or unrecognized
license is fail-closed: the skill remains available to repository maintainers
for review but is excluded from formal publish output.

<!-- BEGIN GENERATED SKILL SUMMARY -->
## Bundled and optional skill data

- Scanned skill packages: 194
- Eligible for formal release: 194
- Excluded from formal release: 0
- Explicit MIT declarations: 185
- Explicit Apache-2.0 declarations: 9

Apache-2.0 skill packages:

- `LLATIA.Agent/Assets/skills/bundled/hermes/creative/hyperframes`
- `LLATIA.Agent/Assets/skills/bundled/hermes/creative/impeccable`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/3-statement-model`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/comps-analysis`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/dcf-model`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/excel-author`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/lbo-model`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/merger-model`
- `LLATIA.Agent/Assets/skills/bundled/hermes/finance/pptx-author`

Formal-release exclusions:

<!-- END GENERATED SKILL SUMMARY -->

## Hermes skill provenance

The Agent engine includes C# ports based on Hermes Agent (Nous Research), including upstream commit `569b912d7d0931c7256e9f5fb326609e9deda377`.
The current Skill and plugin snapshots are pinned in
`LLATIA.Agent/Assets/extensions/catalog.json`. Hermes and Cyrene copyright and
license texts are preserved in that asset directory and in individual Skill packages. The upstream repository's MIT text is
preserved at `LLATIA.Agent/Assets/skills/LICENSE.hermes-agent.txt`. A per-skill
license declaration or license file overrides that repository-level baseline.

Every current bundled Skill declares MIT or Apache-2.0. The catalog's community
entries are metadata, not redistributed third-party plugin implementations.
Downloaded packages retain the licenses supplied by their own authors.

## Electron desktop

The desktop uses the native Cyrene source tree at the repository root. See ../../THIRD_PARTY_NOTICES.md and ../../LICENSE for the desktop attribution. Its resolved dependencies are pinned in ../../pnpm-lock.yaml.

## NuGet and native runtime components

The operator-controlled release process must resolve every direct and transitive
NuGet package, reject missing or unapproved license metadata, and emit
`licenses.json` plus a CycloneDX SBOM. The release NOTICE lists component,
resolved version, declared license, and project URL. Native binaries delivered
through those packages remain governed by the package's declared terms and
included notices.

LLATIA also builds against a patched LLamaSharp source checkout and the
corresponding llama.cpp native libraries. The upstream-compatible patch and MIT license are in `third-party/llamasharp/`. See [build instructions](README.md) for the pinned revisions. Review the patched sources, library notices, and any
GPU redistributables included in a package before public distribution.

The Windows CPU community installer is built with [NSIS](https://nsis.sourceforge.io/) and includes its installer runtime under the NSIS distribution terms. The native CPU libraries use the Microsoft Visual C++ redistributable runtime under Microsoft's redistribution terms. The release includes native and installer license notices alongside the NuGet package notices and SBOM.

## User-supplied and downloaded material

LLATIA releases do not include model weights, adapters, datasets, third-party
plugins, or user credentials. Known model-weight extensions are forbidden in a
formal package. Loading or downloading material does not grant redistribution
rights; the user or enterprise operator is responsible for its separate terms.

## AI provider marks

The first-run provider identifiers use Simple Icons (CC0-1.0), versions 16.26.0 (Claude, Google Gemini, Kimi, DeepSeek) and 14.15.0 (OpenAI). Source: https://github.com/simple-icons/simple-icons. Provider marks identify compatible services and remain the trademarks of their respective owners.
