# Data flow and service boundaries

Local GGUF requests are processed by the C# backend and llama.cpp on your computer. Requests to your own API are sent to your selected provider. These requests may include conversation context, tool results, and relevant memories.

TIALLA sign-in is optional. When you sign in and use TIALLA cloud services, the client accesses account, quota, and subscription services over public HTTPS APIs. Server-side authentication, billing, and hosted orchestration implementations are not included in this repository. The client contains no server private keys, node registration files, or production configuration.

The client uses a separate `LATIA-Agent-Community` data directory. Sessions, memories, and model configuration use the application's storage and credential mechanisms. Remove account identifiers, API keys, conversations, and private paths before sharing diagnostic information.

Commercial cross-device relay and screen-control integrations are not included in this edition. Local agent file, terminal, and browser tools can access data within the permissions you grant. Full Access enables execution with your system account permissions; enable it only for trusted tasks.

OpenRouter is user-funded: official OAuth PKCE or your own API key sends requests under your OpenRouter account and spends your credits. TIALLA subscriptions and prepaid allowances do not cover OpenRouter usage. No TIALLA-funded OpenRouter resale or automatic credit purchase is included. Model and region availability is determined by the provider. Hosted GPT/Claude is not open yet.

The desktop OAuth callback binds to loopback only, checks random state and PKCE S256, and closes on approval, cancellation or expiry. Provider credentials may be saved in the private user-data auth.json store: treat that file as a secret and never include it in issues, logs or public backups.

OpenRouter account credentials and its stored key pool now use Windows current-user DPAPI or a macOS Keychain-backed vault. Legacy auth.json OpenRouter records migrate on read; unreadable protected records are preserved and fail closed. New provider.key saves also use this vault. Other explicitly configured legacy provider files remain sensitive user-managed data; do not publish them or share raw diagnostic directories. OS-protected records are device/user-bound and should not be copied as plaintext credentials to another machine.
