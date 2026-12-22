# Strata local inference

Registered Strata models use the C# local inference backend. Qwen4 Q4 Lite can
use a matching native neural MTP head by default (`--spec 2`). Other GGUF models
keep the existing llama.cpp path. Local inference does not require an account.

Install a compatible official Strata runtime and matching model weights, then
install the strict response validator into that runtime's Python environment:

```powershell
python -m pip --python D:/Runtimes/Strata/python/python.exe install -r scripts/llatia/strata/requirements.txt
node scripts/llatia/strata/register.mjs --model D:/Models/Qwen4/main.gguf --profile D:/Models/Qwen4/profile.json --python D:/Runtimes/Strata/python/python.exe --launcher D:/Runtimes/Strata/strata.py --components D:/Runtimes/Strata/components --enable
node scripts/llatia/strata/prepare-mtp.mjs --model D:/Models/Qwen4/main.gguf --gguf D:/Models/Qwen4/mtp-Qwen4-Q4_0.gguf --python D:/Runtimes/Strata/python/python.exe --converter D:/Runtimes/Strata/tools/qwen4_mtp_rt.py --out D:/Models/Qwen4/mtp
```

Use only the MTP head matching the primary model checkpoint. The runtime and
model weights are installed separately, with their original licenses. These
commands preserve unrelated registrations and do not run downloads during app
startup. The default registry is in local application data under
`TIALLA/LATIA-Agent/strata/models.json`; `LLATIA_STRATA_REGISTRY` selects another.
The settings page discovers registered models by their directories.

Clients with the same model share one native process through authenticated local
bridges. Requests enter a bounded FIFO queue; closing a client releases only its
lease. Windows background launches suppress console windows for the coordinator,
native server and its hardware probes. The model stays available to other local clients. Native process ownership
is protected by an OS lock and process lifetime cleanup. Windows is verified;
the POSIX owner watchdog still requires platform-specific validation. A temporary
lease failure keeps the client bridge alive and reconnects it to the singleton
owner. Canceling a queued request releases its slot, including during handoff.
For the resident Strata endpoint, the router respects the runtime's own memory
budget instead of charging its existing model, context and voice allocation
against another safety reserve; context limits and concurrency still apply.

Strict `json_schema` requests are buffered and validated before delivery. The
original generated answer is checked for required fields, types, enum/const,
extra properties, duplicate keys, and document-local references. External schema
references are rejected without network access. One corrective generation is
allowed; an invalid second answer returns a structured error. Streaming clients
receive valid SSE framing after validation. Missing validators fail explicitly
instead of silently downgrading schema checks. Normal text streaming is unchanged.

Strata text inference does not provide embeddings or LoRA support in this
integration. Use a separate embedding model for vector retrieval; text memory,
conversation history and Agent context management retain their existing paths.

Checks, from the repository root:

```powershell
D:/Runtimes/Strata/python/python.exe -m unittest discover -s scripts/llatia/strata -p test_structured.py -v
D:/Runtimes/Strata/python/python.exe -m unittest discover -s scripts/llatia/strata -p test_shared.py -v
dotnet run --project scripts/llatia/tests/local-routing/LocalRoutingProbe.csproj --artifacts-path .artifacts/local-routing
pnpm exec vitest run src/main/local-inference
node --test scripts/llatia/strata/register.test.mjs scripts/llatia/strata/prepare-mtp.test.mjs
```

This module contains only local runtime, MTP preparation and validation code.
Keep machine-local registries, endpoint keys, model weights and private test
configuration outside version control.
