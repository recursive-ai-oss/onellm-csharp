# Changelog

All notable changes to this project are documented in this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- `AskRequest.ResponseFormat` asks for JSON that fits a schema built at run time (`ResponseFormat.FromSchema`), through `Runtime.AskAsync`, `StreamAsync` and `Chat`; the raw JSON is in `AskResult.Text`. Strict mode on OpenAI and the schema subset on Anthropic are checked before sending: a schema the provider would refuse is sent non-strict (OpenAI) or carried in the system prompt (Anthropic, and OpenAI-compatible servers with only JSON mode), with a warning. See [getting started](docs/getting-started.md#a-schema-built-at-run-time).
- Add `AgentRun.StopAsync` to durably stop active or idle agents, disarm their monitors and suppress late monitor alerts until an explicit message or approval resumes them. `CancelAsync` keeps its segment-only behavior.
- Opt-in `Runtime.IndependentSubAgentPolicy` for trusted hosts: children resolve their own definition's tools with runtime grants instead of a parent ceiling. Defaults stay restricted.
- Opt-in `Runtime.RefreshAgentToolsOnRegistryChange`, with public `ToolRegistry.Version` and `Remove`, to refresh tool snapshots on the next turn after registration changes.
- Opt-in `Runtime.ResumeInterruptedAgents` and `ResumeInterruptedAgentsAsync` for explicit startup recovery of interrupted agents under store leases. Recovery replays from saved boundaries; monitors remain in-memory.
- Opt-in Claude Code and Codex subscription chat providers, with explicit account directories, OAuth refresh and atomic CLI credential persistence, streaming, tool replay, usage reporting and zero per-token catalog prices. See [subscription providers](docs/subscriptions.md) for endpoint limitations, refresh coordination and terms.
- Opt-in `JsSandboxOptions.TrustedHost` for trusted JavaScript tools and hooks: shell/direct process execution with bounded output and timeouts, unrestricted file/network APIs, relative ES modules, registry tool calls preserving caller context, and an optional authenticated loopback callback endpoint for child processes.
- `ISecretStore`, `MemorySecretStore` and host-selected `SecretScope`; `ctx.secret` resolves only within that scope and redacts resolved values from JavaScript results, diagnostics and logs. Tool contexts can register secrets for log redaction.
- `JsToolWatcher` reconciles host-selected tool folders, replaces changed tools and removes deleted entries, retaining last-good definitions on invalid edits. Uses the registry’s existing add/remove and version signal.

### Changed

- Claude subscription provider (`claude-code/*`): each turn now marks the last two messages of the conversation as prompt-cache breakpoints, beside the system block, so the next turn reads the conversation so far from the cache instead of re-processing it. Observed on live turns, the system prefix was already cached and the history never was. Breakpoints stay within the API's limit of four, a host that marks messages itself or switches caching off is left alone, and a requested `CachePolicy.Ttl` of one hour now applies to every breakpoint. A cache read needs the earlier messages resent byte for byte: anything inserted before or into them (context blocks ahead of the newest message, re-rendered history) turns every turn into a cache write that is never read. This lowers input cost on long conversations; it does not shorten the time to the first token, which stays at the service's per-request floor. See [subscriptions](docs/subscriptions.md#prompt-caching).

### Removed

- The catalog entry for `gpt-5-mini`: the API now rejects the model as deprecated. Use a current small model such as `gpt-5.4-nano`.

## [1.0.3] - 2026-12-08

### Fixed

- Speech with `gpt-realtime-2.1-mini` restores the mp3, opus, aac and flac formats that 1.0.2 refused, encoded in the library; formats and content types match `/v1/audio/speech`. `mp3` (24 kHz mono, 128 kbit/s, the default again), `wav`, `pcm`, `flac`, `opus` (Ogg Opus) and `aac` (ADTS) are made from the Realtime API's 24 kHz PCM and streamed frame by frame; `pcmu` and `pcma` stay as additions. See [media](docs/media.md#speech).
- The `pcm` format is returned as `audio/pcm`, the media type `/v1/audio/speech` sends, where 1.0.2 returned `audio/L16;rate=24000` for this model.

### Dependencies

- The core package now references `RecursiveAI.OneAudio` 1.9.0 (BCL-only, trim- and AOT-safe) to encode speech.

## [1.0.2] - 2026-12-08

### Added

- OpenAI speech with `gpt-realtime-2.1-mini`, OpenAI's replacement for `tts-1`, `tts-1-hd` and `gpt-4o-mini-tts`. That model is served only on the Realtime API, so `SynthesizeAsync` and `StreamSynthesisAsync` reach it over a WebSocket, chosen by the model's catalog entry; nothing changes for callers. Its formats are `wav` (the default; 24 kHz PCM), `pcm`, `pcmu` and `pcma`. mp3, opus, aac and flac are refused with an error that names the formats that work. Usage is reported, so the response carries a line-item cost. See [media](docs/media.md#speech).
- `SpeechResponse.Transcript`, what the model reports having spoken, with a `transcript_mismatch` or `transcript_missing` warning when it differs from the input or is absent. `SpeechAudio.Completion` carries the usage, cost, transcript and warnings once a speech stream has been read to the end.

### Deprecated

- `tts-1`, `tts-1-hd` and `gpt-4o-mini-tts` shut down at OpenAI on 2027-01-06. They keep working through `/v1/audio/speech` until then, and each response carries a `model_deprecated` warning that names the replacement. They leave the catalog in the next minor release.

### Fixed

- Changelog correction for 1.0.1: every spend limit picks up a new value, not only `Runtime.SpendCap`. `SpendCap` is read at each model call; `MaxCostPerCall` and `InstanceSpendCap` are read when each run starts, which for `Ask`, `Stream` and each `Chat` turn is each call. Decider runs also fire `OnMessage` and `OnStateChange`, not only `OnCost`.
- Docs: the core package readme links to the tagged docs.

## [1.0.1] - 2026-11-06

### Fixed

- `Runtime.SpendCap` is read at each call. Before, the value at the first call was kept, so setting, raising, lowering or clearing it later had no effect. `Runtime.Spent` keeps adding up across changes.
- Host hooks from `Runtime.Hooks` now run on every kind of run, not only agents: `Ask`, `Stream` and `Chat` calls and scripted runs fire `BeforeInference`, `AfterInference`, `OnCost`, `OnMessage`, `OnStateChange` and `StreamEvent` with the agent loop's rules (interceptors fail closed, observers fail open, every change is recorded). Decider runs fire `OnCost`. Hooks named by a `.flow` follow the same rules as on agents, so a flow that names interceptor hooks now fails to load without a hook source (`Runtime.DefinitionHooks`) instead of running with them ignored.
- Docs: the happy-path page uses catalog model names (`gemini-pro`, `embedding-small`); README and getting-started snippets name the namespaces they need; the README states which providers ran live at 1.0; package readmes link to the tagged docs.

## [1.0.0] - 2026-11-06

The first public release.

### Added

- **`RecursiveAI.OneLlm`** (core; depends on the .NET base library, OneYaml and OneImage):
  - Provider clients for Anthropic Messages, OpenAI (Responses; Chat Completions for compatible servers) and Gemini `generateContent`: chat, streaming, client and hosted tools, structured output, reasoning replay, caching, token counting, batch and embeddings. OpenAI Decisions and TypeSafe Jev for deciders. OpenAI-compatible presets for Ollama, vLLM, LM Studio, OpenRouter, Groq, DeepSeek, xAI, Mistral and Together.
  - Deployments: Azure OpenAI / Foundry, Amazon Bedrock (SigV4 and the event stream) and Vertex AI (service-account JWT) for Claude and Gemini. See `docs/deployments.md`.
  - Image generation, text-to-speech, transcription and moderation clients, each with a costed built-in tool.
  - One turn-shaped message model with a closed part union. Stream events build the same message a whole call returns, and unknown fields are kept as extension data.
  - A layered model catalog in `llm-provider.yaml` form (shipped files, then user files, then code), with `decimal` line-item pricing, `asOf` dates and source URLs.
  - Three-tier token counting that reports its tier.
  - Typed errors, retries that honour `Retry-After`, and `Secret` scrubbing.
  - Prompt templates in the Go `text/template` language, with a documented function set, cached parse trees and positioned errors. Known differences from Go are listed in `docs/templating.md`.
  - `Runtime` and the `Llm` happy path: ask, typed ask, streaming, embeddings, chat, scripted runs, agents and deciders. Every run is an instance with cost, records and telemetry.
  - A scripted provider for tests (`OneLlm.Testing`).
  - Agents:
    - the tool loop, with parallel calls returned in call order;
    - persisted approvals, steering and sub-agents;
    - monitors and context strategies;
    - C# hooks.
  - Tools: the `ITool` contract and the `[Tool]` source generator. The signature-to-JSON-Schema table is in `docs/tool-schemas.md`.
  - Built-in tools for files, shell, web, agents, judgment, media and working state. They run under a host-granted capability model (file roots, shell, network egress). A definition never grants a capability.
  - Deciders:
    - `decider.yaml` definitions, with three engines chosen through the catalog;
    - `forEach` and budget splitting, typed refusals, and input and output schema checks;
    - runs with replay, list and statistics;
    - C# deciders with generated typed answers (`[Decider]`), and `Llm.DecideAsync`.
  - Instance stores (file, memory) and record sinks (JSONL, events). OpenTelemetry GenAI spans and metrics.
- **`RecursiveAI.OneLlm.JavaScript`** (on OneEcma 1.1.1):
  - Covers JavaScript tool files, the `run_javascript` built-in, JavaScript hooks, and decider logic in `decider.js` or `decider.ts` (types erased in place, errors pointing into the `.ts` file).
  - Everything runs in a sandbox with fuel, allocation, wall-clock and string limits, per-run quotas, and a shared limiter that keeps capacity for hooks and decider logic. See `docs/javascript.md`.
- **`RecursiveAI.OneLlm.Web`:** `fetch_webpage_markdown`, on OneHtml.
- **`RecursiveAI.OneLlm.Extensions.AI`:** the Microsoft.Extensions.AI bridge, in both directions.
  - OneLLM models as `IChatClient`, `IEmbeddingGenerator`, `ISpeechToTextClient`, `ITextToSpeechClient` and `IImageGenerator`, with usage and cost in `AdditionalProperties`.
  - Any `IChatClient` or embedding generator as a OneLLM provider.
  - `AIFunction` and `ITool` in both directions.
- **`RecursiveAI.OneLlm.EntityFrameworkCore`** and **`RecursiveAI.OneLlm.OneLite`:** an instance store and a record sink each.
- **`RecursiveAI.OneLlm.Cli`:** the `onellm` tool, with `run`, `chat`, `instances`, `cost`, `catalog` and `examples`. Grants are given as explicit flags. It embeds eight example agents.
- **Documentation:** getting started; per-feature guides; the "reads like" tables (`docs/reads-like.md`); per-package readmes; and a results page (`docs/results.md`) with the speed, conformance, parity, AOT and live-run results and their method.

### Security

- The capability model and the JavaScript sandbox were each reviewed before this release, and every finding is closed or documented in `docs/capabilities.md` and `docs/javascript.md`. Those pages also list what the model does not protect against, for example hard links, and an allow-listed program that can itself run arbitrary commands.
- With `git` on the shell allow-list, either directly, behind a launcher, or through a git front end, git configuration and hook files are refused to the file tools.
