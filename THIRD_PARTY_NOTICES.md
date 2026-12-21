# Third-party notices

This branch is based on Cyrene-Agent, copyright 2026 Playa, under the MIT License.
The original notice is retained in the root LICENSE. The reference commit is
`a590675e8b59be4abcc51530d2755e6c013230c6`. Original asset, model, font, and
dependency licenses remain in their respective directories and packages; the
root MIT license does not replace third-party terms.

The C# Agent implementation and bundled skill provenance are documented in
[backend notices](backend/llatia/THIRD_PARTY_NOTICES.md) and
[backend NOTICE](backend/llatia/NOTICE). These include Hermes-derived portions,
per-skill MIT / Apache-2.0 notices, and the patched LLamaSharp license.

Electron and Chromium retain their bundled notices. Runtime npm dependencies
are pinned in `pnpm-lock.yaml`; NuGet package resolutions are recorded by the
backend project lock files. Public release packaging must include notices for
the actual resolved dependencies, native libraries, and redistributed assets.
