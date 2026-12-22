# Third-party notices

This branch is based on Cyrene-Agent, copyright 2026 Playa, under the MIT License.
The upstream MIT notice is retained in LICENSES/Cyrene-Agent-MIT.txt; the Community application uses the separate AGPL-3.0 root LICENSE. The reference commit is
`a590675e8b59be4abcc51530d2755e6c013230c6`. Original asset, model, font, and
dependency licenses remain in their respective directories and packages; the
root application license does not replace third-party terms.

The C# Agent implementation and bundled skill provenance are documented in
[backend notices](backend/llatia/THIRD_PARTY_NOTICES.md) and
[backend NOTICE](backend/llatia/NOTICE). These include Hermes-derived portions,
per-skill MIT / Apache-2.0 notices, and the patched LLamaSharp license.

Electron and Chromium retain their bundled notices. Runtime npm dependencies
are pinned in `pnpm-lock.yaml`; NuGet package resolutions are recorded by the
backend project lock files. Public release packaging must include notices for
the actual resolved dependencies, native libraries, and redistributed assets.

## Windows native helpers

The desktop launches MinGit and mpv as separate executables. Their licenses do not relicense unrelated LATIA Agent code. Redistributed files retain their own notices.

- **MinGit 2.55.0.windows.3**: Git for Windows and its contributors, GPL-2.0 and component-specific terms. The complete upstream `LICENSE.txt` and `mingw64/share/licenses` remain under `resources/mingit`. Binary release and source: https://github.com/git-for-windows/git/releases/tag/v2.55.0.windows.3 ; source tree: https://github.com/git-for-windows/git/tree/v2.55.0.windows.3 . Additional package sources/build instructions: https://github.com/git-for-windows/build-extra .
- **mpv v0.41.0-1205-g01e2533f3**: mpv/MPlayer/mplayer2 contributors, GPL-2.0-or-later by default; individual components retain their licenses. The unmodified Windows build is from https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261018 . Corresponding mpv source: https://github.com/mpv-player/mpv/tree/01e2533f31 ; exact build recipe: https://github.com/shinchiro/mpv-winbuild-cmake/tree/20261018 . This binary reports **FFmpeg N-127617-g94cba3150**, source https://github.com/FFmpeg/FFmpeg/tree/94cba3150 . Use the build recipe for its dependency sources and configuration.
- Full GPL-2.0, LGPL-2.1 and mpv copyright notices are included in `resources/notices/licenses`. Root application licensing does not replace them.

Model and region access, provider APIs and third-party trademarks are governed by their owners. LATIA Agent is an independent integration and does not imply an approved OpenRouter reseller agreement.
