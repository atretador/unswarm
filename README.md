<div align="center">
  <img src="assets/unswarm-icon.svg" alt="Unswarm" width="128" />
  <h1>Unswarm</h1>
  <p>
    <a href="https://github.com/atretador/unswarm/actions/workflows/ci.yml"><img src="https://github.com/atretador/unswarm/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="License: MIT"></a>
  </p>
</div>

A self-hosted control plane for managing LLM inference infrastructure across multiple machines. Unswarm lets you register remote agents, orchestrate Docker containers running model servers (llama.cpp, vLLM, etc.), route OpenAI-compatible inference requests, benchmark models, and monitor your swarm — all from a single dashboard.

demo video:
[![Unswarm demo](https://img.youtube.com/vi/M7_eFduyePc/maxresdefault.jpg)](https://www.youtube.com/watch?v=M7_eFduyePc)

## Why Unswarm?

Running multiple LLM models on a single machine is expensive — most machines can only keep one or two models loaded in VRAM at a time. Unswarm solves this by turning your machine into a **model switcher**: you pre-provision one container per model (each running an inference server like llama.cpp), and Unswarm's scheduler loads and unloads them on demand.

**Example:** A machine with 24 GB VRAM has 10 containers, each configured with a different model (Qwen, North Mini, Gemma, etc.). Only one model fits in memory at a time. When a request comes in for a model that isn't loaded, Unswarm automatically:

1. Stops the currently running container/runtime
2. Starts the container/runtime serving the requested model
3. Proxies the inference request to the freshly started server

From the caller's perspective, it looks like all 10 models are available — the `/v1/chat/completions` endpoint handles the switching transparently. This enables **multi-agentic workflows** where different agents or tools can request different models through a single API endpoint, and Unswarm handles the lifecycle.

### Model Grouping

Not all models need to be exclusive. Unswarm supports **model groups** that control co-location:

- **Exclusive groups** — Models that must be the only one running (e.g., large 27B models competing for VRAM). Only one model from the group can be active at a time.
- **Co-located groups** — Models that can run simultaneously (e.g., a small 9B models).

This lets you define which models compete for resources and which can coexist, matching your actual hardware constraints.

### Conversation Affinity

Agentic workloads are chatty: an agent harness doing tool calls sends a new request for the same model every few seconds. Without protection, each gap between tool calls looks idle — so the scheduler switches to another queued model, and the next tool call pays the full model-load cost again. This back-and-forth thrash can repeat on *every* tool call.

**Conversation affinity** fixes this by recognizing that consecutive requests belong to the same conversation and keeping their runtime reserved across the gaps:

- Requests are fingerprinted into a **conversation key**: explicitly via the `user` request field or an `X-Session-Id` header (`sid:` prefix), otherwise by hashing the first messages of the request body.
- After a request completes, its conversation stays **hot** for a configurable dwell window (default 45s). While hot, the runtime hosting it is treated as in-flight: incompatible models queue up instead of evicting it mid-conversation.
- The queue view shows held requests with a live countdown ("held by conversation · 32s") and a **skip button** to release the hold immediately if you want the runtime freed now.
- Off by default. Enable it in **Settings → Scheduler → Conversation affinity**, and tune the hold window there.

### Trade-offs

Model switching isn't free. There are inherent costs to this approach:

- **Model loading time** — Starting an inference server and loading model weights into VRAM takes seconds to minutes depending on model size and storage speed. First-token latency for a cold model will include this startup cost.
- **Cold-start prefill** — Inference servers hold computed prompt state (KV cache) only in memory, so the first request after a switch pays prefill cost again. This is a latency cost only: the Chat Completions API is stateless, so clients send the full message history on every request regardless, and no conversation data is lost across switches. Weight-loading time dominates cold starts.
- **Hit rate** — Under concurrent workloads requesting different models, frequent switching reduces effective throughput. The scheduler mitigates this with an inference queue, but high model churn means more time spent loading and less time generating.

These trade-offs are inherent to shared-VRAM scheduling. Unswarm is designed for workloads where you have many models but low concurrent demand per model — not for serving high-throughput traffic to a single model.

## Architecture

Unswarm separates **control plane** traffic (managing the swarm) from the **inference data plane** (serving model requests). Both flow through the backend — agents and containers are never exposed directly.

### Control Plane

The dashboard talks to the backend over REST only (polling). Agents dial *out* to the backend over a persistent WebSocket; the backend never connects to agents directly. Container management uses the Docker SDK on the backend's own host, and WebSocket commands relayed through the agent for remote hosts.

```
┌──────────────┐   REST API    ┌──────────────┐  Docker SDK   ┌────────────────┐
│   Frontend   │◄─────────────►│   Backend    │──────────────►│  Docker Engine │
│  (React/TS)  │   (polling)   │  (.NET 10)   │               │ (backend host) │
└──────────────┘               │              │               └────────────────┘
                               │  SQLite DB   │
                               └──────▲───────┘
                                      │ WebSocket /ws/agent (agent-initiated)
                               ┌──────┴───────┐  Docker SDK   ┌────────────────┐
                               │  Agent (Go)  │──────────────►│  Docker Engine │
                               │ (remote host)│               │  (agent host)  │
                               └──────────────┘               └────────────────┘
```

### Inference Data Plane

API clients send OpenAI-compatible requests to the backend. The scheduler queue decides where the target model runs and proxies accordingly — callers never talk to agents or containers directly.

```
┌──────────────┐ POST /v1/chat/completions ┌──────────────┐
│ API client / │──────────────────────────►│   Backend    │
│ OpenAI SDK   │                           │   scheduler  │
└──────────────┘                           │    queue     │
                                           └──┬────────▲──┘
                     model runs on backend    │        │ response
                     host?                    ▼        │
                         ┌─────────────────────────┐    │
                         │  HTTP proxy to          │────┘
                         │  127.0.0.1:<port>       │
                         └─────────────────────────┘
                                              │ else: tunnel request over
                                              │ agent WebSocket
                                              ▼
                                     ┌──────────────┐   HTTP    ┌──────────────┐
                                     │  Agent (Go)  │──────────►│  Container   │
                                     │ calls local  │           │ (llama.cpp,  │
                                     │   server     │           │  vLLM, …)    │
                                     └──────────────┘           └──────────────┘
```

| Component | Stack | Description |
|-----------|-------|-------------|
| **Backend** | C# / .NET 10, EF Core, SQLite | REST API + WebSocket server. Manages models, containers, scheduling, benchmarks, and proxies inference requests to agents. |
| **Agent** | Go, Docker SDK, Gorilla WebSocket | Lightweight daemon that runs on each remote machine. Connects outbound to the backend, manages local Docker containers, streams telemetry, and serves inference requests. |
| **Frontend** | React 19, TypeScript, Vite, Tailwind CSS v4 | Single-page dashboard for swarm management, model registry, benchmarking, queue monitoring, and settings. |

## Features

- **Swarm Management** — Register and manage Docker containers and script runtimes across multiple agent machines. Start, stop, restart, and inspect containers remotely.

<img width="998" height="703" alt="image" src="https://github.com/user-attachments/assets/a59d0770-a48f-4ecd-9c3f-38763572e49a" />


- **Model Registry** — Auto-discover models from running inference servers. Track model status, associate models with containers, and manage model-to-runtime mappings.
  
<img width="1003" height="402" alt="image" src="https://github.com/user-attachments/assets/fe74721a-b64d-4400-b40c-91c541775e9f" />

- **OpenAI-Compatible Proxy** — Backend exposes `/v1/chat/completions` that routes requests to the correct agent and container, enabling a unified API endpoint for all your models.
- **Automatic Model Switching** — Scheduler loads and unloads models on demand, letting you serve many models from limited VRAM with a single API endpoint.
- **Model Groups** — Define exclusive groups (one model at a time) and co-located groups (models that share VRAM) to match your hardware constraints.

<img width="751" height="616" alt="image" src="https://github.com/user-attachments/assets/5c19f9bb-7e3e-413e-9cd9-07d00305b120" />

- **Conversation Affinity** — Keep a model's runtime reserved while an agent/tool-call conversation is actively using it, preventing model-switch thrash between tool calls.
- **Inference Queue** — Bounded request queue with scheduler for managing concurrent inference workloads across the swarm.
- **Benchmarks** — Run benchmark prompts against models and track performance history (latency, tokens generated).
  
<img width="1008" height="260" alt="image" src="https://github.com/user-attachments/assets/e32001d6-062e-4ce8-87a9-4da1258c8b14" />

<img width="983" height="614" alt="image" src="https://github.com/user-attachments/assets/b6394fa3-0f07-42c7-badf-41d1cb86f087" />


- **Live Metrics (KPI Cards)** — Real-time host GPU utilization (NVIDIA, AMD, Intel), CPU usage, and RAM on the Swarm page. Per-container CPU and memory badges update on a configurable poll interval. Stale-data indicators show when an agent goes offline. The backend reads real host metrics via `/host/proc` when running inside Docker.
- **Telemetry** — Agents stream host info (CPU, memory, GPU), container statuses, and script process info to the backend over WebSocket; the dashboard picks it up via polling.
- **Saved Prompts** — Prompt library for reusing benchmark and inference prompts.
- **Cloud Providers** — Register external cloud inference providers (any OpenAI-compatible endpoint, e.g. OpenAI or OpenRouter) alongside self-hosted runtimes. Their models merge into the same `/v1` endpoint; requests route to the cloud when the model id targets `cloud/<provider>/<model>`.

<img width="995" height="430" alt="image" src="https://github.com/user-attachments/assets/dfbb85c9-9c1b-4b5c-b8c3-1984b88a8594" />

- **Router Profiles** — Define ordered fallback chains of cloud or self-hosted models. Send a request to `router/<profile-name>` and Unswarm tries each model in priority order, falling back on error (Auto mode) or using only the active model (Manual mode). Useful for provider redundancy, model cascading (e.g. try local first, fall back to cloud), and manual model switching at runtime.
- Router profiles show under /v1/models like regular models

```
                            Router Profile Flow
                            ===================

  POST /v1/chat/completions
  { "model": "router/my-profile" }
                    │
                    ▼
         ┌─────────────────────┐
         │   OpenAIController  │  extracts profile name from
         │   (prefix: router/) │  "router/my-profile" → "my-profile"
         └─────────┬───────────┘
                   │
                   ▼
         ┌─────────────────────┐
         │ RouterProfileService│  loads profile, filters enabled entries,
         │    .ResolveAsync()  │  sorts by priority, moves active model
         │                     │  to front if set
         └─────────┬───────────┘
                   │
                   ▼
         ┌─────────────────────┐
         │ RouterProfileHandler│
         │    .HandleAsync()   │
         └─────────┬───────────┘
                   │
          ┌────────┴────────┐
          │  Auto mode:     │  Manual mode:
          │  try all in     │  try first only
          │  priority order │  (maxAttempts = 1)
          └────────┬────────┘
                   │
                   ▼
    ┌──────────────────────────────┐
    │  Entry #1 (active or        │
    │  highest priority)          │
    │  cloud/openai/gpt-4o        │──► CloudForwardingService ──► upstream API
    │  or local/my-model          │──► SchedulerQueue ──► container
    └──────────────┬───────────────┘
                   │ status >= 400 or exception
                   ▼ (fallback)
    ┌──────────────────────────────┐
    │  Entry #2                    │
    │  cloud/anthropic/claude-3.5  │──► CloudForwardingService
    │  or local/other-model        │──► SchedulerQueue
    └──────────────┬───────────────┘
                   │ status >= 400 or exception
                   ▼ (fallback)
    ┌──────────────────────────────┐
    │  Entry #N                    │
    │  ...                         │──► ...
    └──────────────────────────────┘
                   │
                   ▼
         ┌─────────────────────┐
         │  502 All models     │  (if all entries failed)
         │  failed             │
         └─────────────────────┘
```

<img width="704" height="600" alt="image" src="https://github.com/user-attachments/assets/927a10bb-3291-43e9-8f8a-00678ed11205" />


<img width="686" height="751" alt="image" src="https://github.com/user-attachments/assets/628e34eb-1c29-4f7e-bcb8-e3f02d4e8aab" />

API Key access for routers:

<img width="699" height="708" alt="image" src="https://github.com/user-attachments/assets/fe777c10-19f3-405a-a08b-05ca1c1efcc8" />


- **Usage Analytics** — Metrics dashboard tracking every request: tokens (prompt/completion/cached), streaming split, latency percentiles (p50/p95/p99/max) with distribution bands, hourly heatmap, period-over-period comparison, live request tail over WebSocket, per-provider/per-model/per-API-key breakdowns, drill-down from any chart point to the raw request feed, CSV export, saved filter presets, and configurable data retention with admin purge.
- **Cost Tracking & Budgets** — Three pricing modes per provider: per-1M-token API rates, fixed monthly subscriptions, and self-hosted flat monthly cost (power/hardware) with a derived $/1M figure so you can compare against cloud pricing. Estimated-cost cards, cost columns, cost chart series, cache-savings estimates, and per-provider monthly token/cost budgets with progress bars.

<img width="1126" height="943" alt="image" src="https://github.com/user-attachments/assets/385699c1-3739-4a79-97f5-a47267690a05" />

 
- **API Key Access Control** — Scope each API key to specific providers (cloud or self-hosted agents) and models via a manage modal; restricted keys get OpenAI-style 403 rejections outside their grants. Per-key usage is tracked automatically (requests, tokens, per-model breakdown).
  
<img width="745" height="551" alt="image" src="https://github.com/user-attachments/assets/14755411-33fd-4d36-bf33-3e71e887d7a6" />

<img width="703" height="430" alt="image" src="https://github.com/user-attachments/assets/c5cb0614-d7ba-43ef-a8fe-54c0c90935ac" />

- **Settings** — Configurable idle shutdown, health check intervals, log retention, usage retention, and auth. Idle shutdown is anchored to last scheduler activity (not container lifetime) and never stops a runtime with in-flight or queued work.

## Quick Start

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (backend)
- [Go 1.26+](https://go.dev/dl/) (agent)
- [Node.js 20+](https://nodejs.org/) and [pnpm](https://pnpm.io/) (frontend)
- [Docker](https://docs.docker.com/get-docker/) (on agent machines)

### 1. Start the Backend

```bash
cd backend
dotnet run --project src/Unswarm.Api
```

The API starts on `http://localhost:5014` by default. The SQLite database is created automatically at `~/.config/unswarm/unswarm.db`.

On first run, you'll need to create an admin user:

```bash
dotnet run --project src/Unswarm.Api -- --admin-setup 'your-password'
```

The `--admin-setup` flag also works to reset the admin password at any time.

### 2. Start the Frontend

```bash
cd frontend
pnpm install
pnpm dev
```

The dashboard opens at `http://localhost:5173`.

### 3. Run an Agent (on a remote machine)

```bash
cd agent
go build -o unswarm ./cmd/agent
./unswarm -config agent.yaml
```

Edit `agent.yaml` to point to your backend:

```yaml
backend_url: "wss://your-backend-ip:5014"   # ws:// is allowed but warned
api_key: ""                                 # prefer UNSWARM_AGENT_API_KEY
agent_name: "machine-b"
docker_socket: "unix:///var/run/docker.sock"
```

Environment wins over the file: `UNSWARM_AGENT_BACKEND_URL` and
`UNSWARM_AGENT_API_KEY` take precedence (a conflict logs a warning naming the
field, never the value). Plaintext `ws://`/`http://` is permitted to any host
but the agent warns for non-loopback plaintext; prefer `wss://`.

See [agent configuration](backend/docs/agent-config.md) for all options.

#### Agent User Permissions

The agent manages Docker containers and launcher scripts on the host machine. The `unswarm` user needs the following permissions:

| Requirement | Why |
|-------------|-----|
| **Docker group membership** (`usermod -aG docker unswarm`) | The agent uses the Docker SDK to start, stop, restart, remove, and inspect containers. Without Docker socket access, all container lifecycle commands fail. |
| **Scripts directory access** (if `scripts_dir` is configured) | The agent reads `.sh` launcher scripts from this directory and executes them as bash. |
| **Scripts directory security** | **`scripts_dir` must be root-owned and NOT writable by the agent user.** Anything placed in this directory is executed as bash by the agent — a writable `scripts_dir` is equivalent to remote code execution. Script upload is disabled by default (`allow_script_upload: false`); only enable it if the backend is fully trusted and you accept that risk. |
| **Script log directory** (`script_log_dir`) | Script logs and PID files are written here (default `<parent of scripts_dir>/script-logs`). It MUST live under a path in the systemd unit's `ReadWritePaths` or the agent refuses to start. |
| **Config file ownership** (`/etc/unswarm/agent.yaml`) | The agent reads its config at startup. The config may contain the API key, so set permissions to `0600` (owner-only read). |
| **Process management** | The agent sends `SIGTERM`/`SIGKILL` to script process groups to stop launcher scripts. The `unswarm` user must own the processes it spawns. |

> **Upgrading from an older agent?** With the documented `scripts_dir:
> /opt/unswarm/scripts` layout and no `script_log_dir`, the derived
> `/opt/unswarm/script-logs` is outside the shipped unit's
> `ReadWritePaths=/var/lib/unswarm`, so the agent now refuses to start. Set
> `script_log_dir: /var/lib/unswarm/script-logs`, or add your existing log
> directory to `ReadWritePaths`.

Example setup for a bare-metal agent with script support:

```bash
# Create the user and grant Docker access
sudo useradd --system --home /var/lib/unswarm --create-home --shell /usr/sbin/nologin unswarm
sudo usermod -aG docker unswarm

# Prepare the scripts directory (root-owned, NOT writable by the agent)
sudo mkdir -p /opt/unswarm/scripts
sudo chown root:root /opt/unswarm/scripts
sudo chmod 0755 /opt/unswarm/scripts

# Keep uploads disabled unless you explicitly trust the backend
# (in agent.yaml: allow_script_upload: false)

# Install config with restricted permissions
sudo mkdir -p /etc/unswarm
sudo cp agent.yaml /etc/unswarm/agent.yaml
sudo chown unswarm:unswarm /etc/unswarm/agent.yaml
sudo chmod 0600 /etc/unswarm/agent.yaml
```

If running inside Docker (e.g. `docker compose --profile agent`), the container handles permissions automatically — the agent runs as `nonroot` and Docker socket access is granted via `group_add` in the compose file.

## CLI

Unswarm includes a full-featured command-line interface for managing your swarm without the dashboard. The CLI talks directly to the backend REST API and supports streaming, interactive prompts, name resolution, live monitoring, and scriptable output.

### Install

```bash
cd cli
go build -o unswarm ./cmd/unswarm
# or install globally:
go install ./cmd/unswarm
```

### Configure

```bash
unswarm config init                          # create ~/.config/unswarm/cli.yaml
unswarm config set url http://localhost:22301  # point to your backend
unswarm config test                           # verify connectivity + latency
```

Or use environment variables: `UNSWARM_URL` and `UNSWARM_API_KEY`.

#### Multi-Server Contexts

Manage multiple backends (dev, staging, prod) from one machine:

```bash
unswarm config init --context staging
unswarm config contexts     # list all contexts (* = active)
unswarm config use staging  # switch context
```

### Usage

Commands accept **names or IDs** everywhere — no need to copy-paste UUIDs. Fuzzy matching finds resources by partial name with "did you mean?" suggestions:

```bash
unswarm models list
unswarm models get "Qwen 3.6 35B A3B"
unswarm runtimes start "GPU Runtime"
unswarm benchmarks run mistral-7b
unswarm prompts get summarize-code
unswarm agents stats host
```

#### Interactive Wizards

Run complex commands without flags for guided setup:

```bash
unswarm runtimes register    # prompts for name, image, port, kind, agent...
unswarm models create        # prompts for name, family, size, quantization...
```

#### Streaming Test Chat

Test models with real-time token-by-token streaming:

```bash
unswarm models test-chat llama-7b "Hello, what model are you?"
unswarm models test-chat llama-7b --system "You are a helpful assistant" --temperature 0.7
unswarm models test-chat llama-7b --stream=false    # buffered mode (default was streaming)
```

Streaming prints content to stderr as tokens arrive, then shows a summary with token count, latency, and throughput.

#### Live Monitoring

```bash
unswarm health                        # dashboard: runtimes, containers, queue
unswarm health --summary              # single-line: "7 runtimes (5 ok), 46 containers, queue 0"
unswarm health --watch                # auto-refreshing dashboard (5s default)
unswarm stats --watch                 # live stats with screen clear
unswarm logs follow                   # SSE streaming with polling fallback
unswarm logs follow --source runtime-1  # filtered follow
unswarm logs search "connection timeout"  # client-side grep
unswarm logs last 50                  # last N entries (default 20)
```

#### Agent Resource Stats

View live CPU, RAM, and GPU telemetry per agent:

```bash
unswarm agents stats host             # host agent: CPU, RAM
unswarm agents stats caf-agent        # remote agent: CPU, RAM, GPU core%, VRAM
```

#### Benchmarks

```bash
unswarm benchmarks run mistral-7b --wait        # poll until complete (5min timeout)
unswarm benchmarks compare llama-7b mistral-7b  # side-by-side: tokens/s, latency
unswarm benchmarks list --model llama-7b --status completed
```

#### Router Profile Management

Manage routing entries with name resolution and thinking effort control:

```bash
unswarm router-profiles add-entry my-profile --model "Qwen 3.6 35B" --priority 1
unswarm router-profiles add-entry my-profile --model gpt-4o --thinking-effort high
unswarm router-profiles remove-entry my-profile --model "Qwen 3.6 35B"
unswarm router-profiles set-active-entry my-profile --model-id "Qwen 3.6 35B"
unswarm router-profiles set-thinking-effort my-profile --model-id gpt-4o --effort medium
```

#### Cloud Provider OAuth

Interactive device-code OAuth flow:

```bash
unswarm cloud-providers oauth openai   # start → display code → poll → done
unswarm cloud-providers save-models openai  # interactive model selection
```

#### Comparisons & Shortcuts

```bash
unswarm models compare llama-7b mistral-7b    # side-by-side model comparison
unswarm metrics today                          # today's usage
unswarm metrics last 7d                        # last 7 days
unswarm metrics cost --rates '{"gpt-4o":{"prompt":2.5,"completion":10}}'  # cost estimation
unswarm queue list --status pending            # filter queued items
```

Metrics summaries include sparkline trends (▁▂▃▄▅▆▇█) for visual pattern recognition in terminal.

#### File I/O

```bash
unswarm prompts create --name my-prompt --file prompt.txt    # read from file
unswarm prompts create --name my-prompt --stdin < prompt.txt # from pipe
unswarm prompts update my-prompt --edit                      # open $EDITOR
unswarm scripts upload my-script.py --stdin < script.py      # upload from pipe
```

#### Prompt Versioning

```bash
unswarm prompts versions my-prompt              # version history
unswarm prompts diff my-prompt --from 1 --to 3  # unified diff
unswarm prompts rollback my-prompt --version 2  # rollback
```

#### Configuration Management

```bash
unswarm config get url              # read single setting
unswarm config set output json      # change output format
unswarm settings get                # all settings as key/value table
unswarm settings get request-timeout  # single setting
unswarm settings set request-timeout 30  # update a setting
```

#### Config Generation for Coding Agents

Generate configuration files for external coding agents (opencode, pi.dev) from your Unswarm model/provider data. This eliminates manual config maintenance — the command reads your key's access grants, fetches the provider model catalog, and writes a ready-to-use config file.

**How it works:**
1. Resolves the API key by name and verifies it's an inference-scope key
2. Rotates the key to capture a fresh secret (old key invalidated)
3. Fetches access grants to determine which models/ providers are allowed
4. Queries the provider model catalog and fetches context windows from `/v1/models`
5. Builds the config file and writes it (with `.bak` backup of any existing file)

```bash
# Generate opencode config (global: ~/.config/opencode/opencode.jsonc)
unswarm config generate-opencode --key my-inference-key

# Generate pi.dev config (global: ~/.pi/agent/models.json)
unswarm config generate-pi --key my-inference-key

# Preview without rotating or writing (dry-run)
unswarm config generate-opencode --key my-inference-key --dry-run
unswarm config generate-pi --key my-inference-key --dry-run

# Project-local target
unswarm config generate-opencode --key my-inference-key --target project
```

**Flags:**

| Flag | Description |
|------|-------------|
| `--key` | API key name (inference-scope only, `usk_` prefix) |
| `--target global` | Write to global config location (default) |
| `--target project` | Write to project-local config location |
| `--dry-run` | Preview output without rotating key or writing files |
| `-y`, `--yes` | Skip rotation confirmation prompt |

**Output locations:**

| Agent | Global | Project |
|-------|--------|---------|
| opencode | `~/.config/opencode/opencode.jsonc` | `./opencode.jsonc` |
| pi.dev | `~/.pi/agent/models.json` | (not applicable) |

**Access grants:** The command respects your key's access restrictions. If the key has specific providers or models in its grants, only those models appear in the generated config. If grants are empty (unrestricted), all available models are included.

**Model IDs:** The generated config uses the exact model IDs from Unswarm's catalog (e.g., `cloud/openai/gpt-4o`, `router/Explorer`, or local model names). These IDs match what `GET /v1/models` returns, so requests route correctly through the Unswarm proxy.

### Shell Completion

```bash
unswarm completion bash >> ~/.bashrc    # bash
unswarm completion zsh > ~/.zshrc       # zsh
unswarm completion fish > ~/.config/fish/completions/unswarm.fish  # fish
unswarm completion powershell > (Join-Path $env:USERPROFILE ".powershell\completions\unswarm.ps1")  # powershell
```

### Output Formats

All commands support structured output for scripting:

```bash
unswarm models list --output json   # JSON (auto-detected when piped)
unswarm models list --output csv    # CSV
unswarm models list --output table  # force table (default for TTY)
```

### Global Flags

| Flag | Description |
|------|-------------|
| `--url` / `UNSWARM_URL` | Backend URL |
| `--api-key` / `UNSWARM_API_KEY` | API key for authentication |
| `--output json\|csv\|table\|raw` | Output format |
| `-y`, `--yes` | Skip confirmation prompts |
| `--dry-run` | Show what would happen without executing |
| `--quiet` | Non-interactive mode (errors on prompts) |
| `--no-color` | Disable colorized output |
| `--insecure` | Allow plaintext HTTP to non-loopback hosts |

### Destructive Operations

Destructive commands (`delete`, `stop`, `revoke`, etc.) prompt for confirmation by default. Use `-y` to auto-confirm:

```bash
unswarm models delete my-model        # prompts "Are you sure?"
unswarm models delete my-model -y     # skips prompt
unswarm models delete my-model --dry-run  # shows what would be deleted
```

## API Reference

### REST Endpoints

| Endpoint | Description |
|----------|-------------|
| **Agents** | |
| `GET /api/agents` | List connected agents |
| `GET /api/agents/{name}/containers` | List containers on a specific agent |
| `GET /api/agents/{name}/scripts` | List scripts on a specific agent |
| `GET /api/agents/{name}/scripts/available` | List available scripts on a specific agent |
| **Containers** | |
| `GET /api/containers` | List registered containers/runtimes |
| `POST /api/containers/register` | Register a new container/runtime |
| `GET /api/containers/registered` | List all registered runtimes |
| `GET /api/containers/registered/{id}` | Get a specific registered runtime |
| `DELETE /api/containers/registered/{id}` | Delete a registered runtime |
| `POST /api/containers/registered/{id}/start` | Start a registered runtime |
| `POST /api/containers/registered/{id}/stop` | Stop a registered runtime |
| `POST /api/containers/registered/{id}/restart` | Restart a registered runtime |
| `POST /api/containers/registered/{id}/rediscover` | Rediscover models from a runtime |
| `PUT /api/containers/registered/{id}/concurrency` | Update co-location settings for a runtime |
| `POST /api/containers/concurrency` | Atomically toggle co-location between two runtimes |
| `POST /api/containers/start` | Start a container |
| `POST /api/containers/{id}/stop` | Stop a container |
| `POST /api/containers/{id}/restart` | Restart a container |
| **Models** | |
| `GET /api/models` | List discovered models |
| `POST /api/models` | Register a model |
| `DELETE /api/models/{id}` | Delete a model |
| **Inference** | |
| `GET /v1/models` | List models (OpenAI-compatible format) |
| `POST /v1/chat/completions` | OpenAI-compatible chat completions proxy |
| `POST /v1/completions` | OpenAI-compatible completions proxy |
| `GET /api/queue/snapshot` | Get inference queue status |
| `POST /api/queue/targets/{id}/hold/release` | Release conversation-affinity holds on a target's queue |
| **Benchmarks & Prompts** | |
| `GET /api/benchmarks` | List benchmark history |
| `POST /api/benchmarks` | Run a benchmark |
| `GET /api/prompts` | List saved prompts |
| `POST /api/prompts` | Create a prompt |
| `GET /api/prompts/{id}` | Get a prompt |
| `PUT /api/prompts/{id}` | Update a prompt (creates new version) |
| `DELETE /api/prompts/{id}` | Delete a prompt |
| `POST /api/prompts/{id}/default` | Set a prompt as the default benchmark prompt |
| `GET /api/prompts/{id}/versions` | List prompt version history |
| `POST /api/prompts/{id}/rollback` | Rollback to a previous prompt version |
| **Auth & Users** | |
| `POST /api/auth/login` | Log in |
| `POST /api/auth/logout` | Log out |
| `GET /api/auth/me` | Get current user |
| `POST /api/auth/change-password` | Change password |
| `GET /api/users` | List users |
| `POST /api/users` | Create a user |
| `DELETE /api/users/{id}` | Delete a user |
| `POST /api/users/{id}/reset-password` | Reset a user's password |
| **API Keys** | |
| `GET /api/api-keys` | List API keys |
| `POST /api/api-keys` | Create an API key |
| `POST /api/api-keys/agent` | Create an agent API key |
| `DELETE /api/api-keys/{id}` | Delete an API key |
| `POST /api/api-keys/{id}/rotate` | Rotate an API key |
| `GET /api/api-keys/{id}/access` | Get a key's provider/model access grants |
| `PUT /api/api-keys/{id}/access` | Update a key's access grants |
| `GET /api/provider-model-catalog` | List providers (cloud + self-hosted) with their servable models |
| **Router Profiles** | |
| `GET /api/router-profiles` | List all router profiles |
| `POST /api/router-profiles` | Create a router profile |
| `GET /api/router-profiles/{id}` | Get a router profile by id |
| `PUT /api/router-profiles/{id}` | Update a router profile |
| `DELETE /api/router-profiles/{id}` | Delete a router profile |
| `PATCH /api/router-profiles/{id}/active-entry` | Set the active model for a router profile |
| **Usage & Metrics** | |
| `GET /api/metrics/usage` | Paginated raw usage records (filterable, `?since=` cursor) |
| `GET /api/metrics/summary` | Time-bucketed usage aggregates; `?groupBy=provider\|model` splits each bucket per entity |
| `GET /api/metrics/models` | Per-model usage summaries with latency percentiles |
| `GET /api/metrics/providers` | Per-provider usage summaries |
| `GET /api/metrics/totals` | Usage totals for a window |
| `GET /api/metrics/latency-bands` | Latency distribution histogram |
| `GET /api/metrics/api-keys` | Per-API-key usage aggregation |
| `GET /api/metrics/api-keys/{keyId}/usage` | Detailed usage for one API key |
| `GET /api/metrics/provider-catalog` | Distinct providers seen in usage + configured ones |
| `DELETE /api/metrics/usage/purge` | Purge usage records older than retention (admin) |

Analytics endpoints (`usage`, `summary`, `models`, `totals`, `latency-bands`) accept multi-value filters: repeated query keys (`?providers=a&providers=b`) and/or comma-separated values (`?providers=a,b`). Values are exact-matched (ANY-of within a dimension, AND across dimensions); the legacy singular `provider`/`model` parameters remain supported (singular `model` keeps substring semantics).
| **System** | |
| `GET /api/logs` | Query logs |
| `GET /api/settings` | Get settings |
| `PUT /api/settings` | Update settings |
| `GET /api/stats` | Get swarm stats |

### WebSocket Protocol

Agents connect to `ws://<backend>/ws/agent` using a JSON envelope protocol. See [agent protocol documentation](backend/docs/agent-protocol.md) for message types, command formats, and the connection handshake.

Authenticated dashboard clients can also connect to `ws://<backend>/ws/metrics` for a live tail of usage records — one JSON event per completed inference (id, timestamp, provider, model, token counts, streaming flag, elapsed ms).

## Configuration

### Backend

Environment variables:

| Variable | Description | Default |
|----------|-------------|---------|
| `UNSWARM_ADMIN_PASSWORD` | Bootstrap/reset the admin password on first run (alternative to the `--admin-setup` flag) | (unset) |
| `PROMETHEUS_SCRAPE_TOKEN` | Bearer token required to scrape `GET /metrics`. Unset: loopback-only access (127.0.0.1 / ::1); remote scrapers get 403 | (unset) |
| `ASPNETCORE_URLS` | Listening URLs (semicolon-separated; systemd template defaults to loopback `:22301`, override in `~/.config/unswarm/unswarm.env`) | `http://localhost:5014` |
| `UNSWARM_BIND_ADDRESS` | Docker Compose host interface to publish the backend on (`127.0.0.1`, a LAN/VPN IP, or `0.0.0.0`) | `127.0.0.1` |
| `UNSWARM_PORT` | Docker Compose host port for the backend | `22301` |
| `Auth__CookieSecurePolicy` | Auth-cookie `Secure` policy: `Always`/`https` (default, fail-closed — logins require HTTPS or loopback) or `SameAsRequest`/`http` (cookie `Secure` only on HTTPS requests; opt in only for trusted plain-HTTP LAN/VPN serving). Any other value fails startup. | `Always` |

Settings in `appsettings.json`:

```json
{
  "Auth": {
    "ProtectedPaths": ["/api/agents", "/ws/agent"],
    "CookieSecurePolicy": "Always"
  },
  "Prometheus": {
    "ScrapeToken": ""
  },
  "Cors": {
    "AllowedOrigins": ["http://localhost:3000", "http://localhost:5173"]
  }
}
```

`GET /metrics` (Prometheus) is not anonymous by default: with
`Prometheus:ScrapeToken` / `PROMETHEUS_SCRAPE_TOKEN` set, scrapers must send
`Authorization: Bearer <token>`; when unset, only loopback clients are served.

### Agent

See [agent config reference](backend/docs/agent-config.md). Key fields:

| Field | Default | Description |
|-------|---------|-------------|
| `backend_url` | `ws://localhost:5014` | Backend WebSocket URL |
| `agent_name` | `machine-b` | Unique agent identifier |
| `docker_socket` | `unix:///var/run/docker.sock` | Docker socket path |
| `api_key` | `""` | API key (must match backend) |
| `reconnect.initial_backoff_ms` | `1000` | Initial reconnect delay |
| `reconnect.max_backoff_ms` | `30000` | Max reconnect delay |
| `reconnect.max_retries` | `-1` | Max retries (-1 = infinite) |

## Development

### Backend

```bash
cd backend
dotnet build
dotnet test
```

### Frontend

```bash
cd frontend
pnpm dev          # dev server
pnpm build        # production build
pnpm test         # unit tests
pnpm lint         # linting
pnpm e2e          # end-to-end tests
```

### Agent

```bash
cd agent
go build ./cmd/agent
go test ./...
```

## Production Deployment

### Docker Compose Quickstart

```bash
docker compose up -d --build
```

The dashboard and API are served at `http://localhost:22301`. The backend
serves the React SPA static files directly — no separate frontend container.
SQLite persists in the `unswarm-data` named volume.

The compose file mounts `/proc` and `/sys/fs/cgroup` from the host into the
backend container (`/host/proc`, `/host/sys/fs/cgroup`) so that live metrics
report **real host CPU and RAM** rather than the container's cgroup limits.
This follows the industry-standard pattern used by Datadog and Prometheus
node-exporter. The backend falls back to `/proc` automatically when running
bare-metal (outside Docker).

To also run an agent inside the compose network (local testing only — agents
normally run on remote hosts):

```bash
docker compose --profile agent up -d
```

See the commented `agent` service in [docker-compose.yml](docker-compose.yml)
for the host Docker socket mount and `docker.socket` group setup.

### Reverse Proxy / TLS

Terminate TLS at your reverse proxy (Caddy, Traefik, nginx) in front of the
backend container and proxy WebSocket upgrades through. HTTPS is the expected
setup: by default (`Auth__CookieSecurePolicy=Always`) the auth cookie is
issued `Secure`, so logins only work over HTTPS (or loopback, which browsers
treat as a secure context) — browsing to a plain-HTTP LAN/VPN IP otherwise
loops straight back to `/login`. For a trusted HTTP-only LAN/VPN deployment
you can explicitly opt in with `Auth__CookieSecurePolicy=SameAsRequest`
(alias `http`): the cookie is then `Secure` only on HTTPS requests, but it
travels unencrypted over HTTP, so only do this on a network you trust. Set
`Cors__AllowedOrigins` on the backend if you serve the SPA from a different
origin than the API; same-origin via the bundled proxy needs no CORS.

### Backups

All state lives in one SQLite file (`/data/.config/unswarm/unswarm.db` inside
the backend container). To back up safely:

```bash
# Preferred: consistent online backup
docker compose exec backend sqlite3 /data/.config/unswarm/unswarm.db ".backup '/data/.config/unswarm/backup.db'"

# Or stop the backend first for a plain file copy
docker compose stop backend && docker cp unswarm-backend-1:/data/.config/unswarm/unswarm.db ./unswarm.db.bak
```

### Bare-Metal Agents

Agents typically run directly on GPU hosts with access to the local Docker
daemon. See [deploy/README.md](deploy/README.md) for the systemd install
(hardened unit, dedicated user, config at `/etc/unswarm/agent.yaml`).

## Project Structure

```
unswarm/
├── agent/                  # Go agent daemon
│   ├── cmd/agent/          #   Entry point
│   └── internal/           #   Backoff, client, config, docker, dispatch, protocol, runtimegate, scripts, telemetry
├── backend/                # .NET backend
│   ├── src/
│   │   ├── Unswarm.Api/    #   Controllers, middleware, background services
│   │   └── Unswarm.Core/   #   Domain models, services, persistence
│   ├── tests/              #   Unit tests
│   └── docs/               #   Protocol and config documentation
├── cli/                    # Go CLI
│   ├── cmd/unswarm/        #   Entry point
│   └── internal/
│       ├── client/         #   HTTP client with retry, config, error handling
│       ├── commands/       #   All command groups (30+ subcommands)
│       ├── helpers/        #   Type-safe extraction from map[string]any
│       ├── interact/       #   Interactive prompts (confirm, input, password, select)
│       ├── output/         #   Table/JSON/CSV/raw formatter with color
│       ├── parse/          #   Relative time parsing (5m, 1h, 3d, yesterday)
│       └── resolve/        #   Name-to-ID resolution with caching
└── frontend/               # React SPA
    └── src/
        ├── components/     #   Layout and UI primitives
        ├── features/       #   Dashboard, models, swarm, benchmarks, queue, logs, settings, auth, api-keys, profile
        ├── lib/            #   API client, auth context, nav items, query config, theme
        └── __tests__/      #   Component tests
```

## License

This project is licensed under the MIT License. See [LICENSE](LICENSE) for details.
