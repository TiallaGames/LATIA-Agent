# LATIA Usage and Open-source Notices

## Source and licences

LATIA-owned code uses the MIT licence. The desktop is based on [Cyrene-Agent](https://github.com/Playa-Cyrene/Cyrene-Agent); the Agent backend includes implementations based on Hermes. Components retain their respective copyright notices and licences. See LICENSE and THIRD_PARTY_NOTICES.md in the source, available on [GitHub](https://github.com/TiallaGames/LLATIA).

## Local and cloud models

Local GGUF inference runs in the local backend. Cloud models, network tools and remote Gateways send requests to the corresponding services. The transmitted content depends on the model, tool and workspace configuration. Review the relevant service information before configuring it.

## Agent execution permissions

The Agent can call tools, read and write files, and execute commands. Manual, Auto and Full Access have different approval scopes. Full Access disables application-level execution approvals; operating-system permissions and service access controls still apply.

## Context and memory

The Agent backend manages conversation context and persistent memory. Settings expose context budgets, compaction, memory contents and pending write reviews. When using a remote Gateway, that remote instance stores and processes the corresponding data.

## TIALLA account

TIALLA accounts provide sign-in and account services. Tokens stay in the backend; the interface receives only public profile information and sign-in state. See [TIALLA](https://tialla.org/) for account and website service information. Sign out in account settings.

## Character assets and feedback

This branch uses Latia images generated from the user-provided reference. Export specifications and prompts are stored in assets/latia. The 2D pet uses transparent animation frames; no newly rigged Live2D model is included. Report problems through [GitHub](https://github.com/TiallaGames/LLATIA) Issues. Remove keys, tokens and personal data before submitting logs.
