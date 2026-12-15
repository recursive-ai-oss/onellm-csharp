# OneLLM

[Website](https://recursiveai.org/onellm/) · [Docs](https://recursiveai.org/onellm/docs/) · [Cookbook](https://recursiveai.org/onellm/cookbook/)

**LLM calls and agents for .NET: one C# API over Anthropic, OpenAI,
Gemini and any OpenAI-compatible server, with the cost of every call in
`decimal` line items, and agents defined as files you can run, save and
resume.** No vendor SDKs: each provider's own API (chat, streaming, tools,
structured output, reasoning, caching, batch, embeddings, images, speech) is
implemented on .NET itself, trim and NativeAOT safe on its main paths.

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OneLlm)](https://www.nuget.org/packages/RecursiveAI.OneLlm)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#install)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

```csharp
using OneLlm;
using OneLlm.Agents;
using OneLlm.Tools;

// One call shape for every provider; the model name picks it.
string answer = await Llm.AskAsync("claude-sonnet", "In one sentence, what is a monad?");
Console.WriteLine(answer);

// Every result carries its token usage and a decimal cost.
AskResult r = await Llm.GenerateAsync("gemini-flash", "Name three prime numbers.", []);   // [] = no attachments
Console.WriteLine($"{r.Text} [{r.Usage?.InputTokens} in, {r.Usage?.OutputTokens} out, ${r.Cost.Total}]");

// An agent is a file; your C# methods are its tools.
Llm.Default.Tools.Add<DocketTools>();
AgentResult agent = await Llm.RunAgentAsync("clerk.yaml", new Dictionary<string, object?> { ["caseNo"] = "24-1234" });
Console.WriteLine($"{agent.StopReason}: {agent.Text} (${agent.Cost.Total})");

public sealed partial class DocketTools
{
    /// <summary>Looks up a docket entry.</summary>
    /// <param name="caseNo">Case number, for example 24-1234.</param>
    [Tool]
    public static string GetDocket(string caseNo) => "Docket " + caseNo + ": open";
}
```

```yaml
# clerk.yaml
name: clerk
model: gpt-6-luna
systemPrompt: You look up court dockets. Call task_complete with your answer.
inputs:
  caseNo: ""
initialPrompts:
  - user:
      - text: "Find docket {{ .inputs.caseNo }} and report its status."
references:
  - tools: [get_docket, task_complete]
```

Three providers, one program. A run prints something like:

```
A monad is a design pattern, defined by a type constructor plus two operations ...
Three prime numbers are **2**, **3**, and **5**. [6 in, 129 out, $0.00048825]
Completed: Docket 24-1234 is open. ($0.0000887)
```

## Why OneLLM

- **Every provider in full, behind one model.** Anthropic, OpenAI and
  Gemini, first-party or on Azure, Bedrock and Vertex, and OpenAI-compatible
  servers (Ollama, vLLM, LM Studio, OpenRouter, Groq, DeepSeek and more),
  with the provider-specific features kept: hosted tools, reasoning replay,
  prompt caching, token counting, batch.
- **You always know what it cost.** Prices live in a model catalog you can
  override; every result, tool call and agent run carries a `Cost` of
  line items. Spend caps stop a runtime or a single run.
- **Agents, scripts and deciders are files.** An agent is a YAML file with
  a prompt, a model and its tools; a `.flow` script runs prompts in order;
  a decider returns typed choices, scores and yes/no answers. Every run is
  an instance saved to a store you choose (files, memory, OneLite, Entity
  Framework Core), so it can be inspected, forked and resumed, including
  after a tool call waits for approval.
- **Nothing granted by default.** Loading a definition grants nothing; the
  host grants file roots, shell commands and network hosts. The default is
  files under the working directory only.
- **C# tools without reflection.** `[Tool]` methods get their JSON schema
  from your XML comments through a source generator. Structured output
  takes your record and a `JsonSerializerContext`.
- **Fits what you have.** OneLLM models work as Microsoft.Extensions.AI
  `IChatClient`s, any `IChatClient` works as a OneLLM provider, and
  OpenTelemetry GenAI spans and metrics come built in.

## Install

```sh
dotnet add package RecursiveAI.OneLlm
```

The namespace is `OneLlm`. Target framework `net10.0`. Set the key of the
provider you use: `ANTHROPIC_API_KEY`, `OPENAI_API_KEY` or `GEMINI_API_KEY`.
Model names are catalog names or aliases; `provider:model` picks a provider
(`ollama:llama3`).

| Package | Adds |
|---|---|
| `RecursiveAI.OneLlm` | Providers, catalog and pricing, runtime, agents, scripts, deciders, stores, telemetry |
| `RecursiveAI.OneLlm.Extensions.AI` | Microsoft.Extensions.AI in both directions |
| `RecursiveAI.OneLlm.Web` | `fetch_webpage_markdown`, a web page as markdown for a model |
| `RecursiveAI.OneLlm.JavaScript` | Tools, hooks and decider logic in JavaScript, in a sandbox |
| `RecursiveAI.OneLlm.EntityFrameworkCore`, `RecursiveAI.OneLlm.OneLite` | Instance stores and records on your `DbContext` or a OneLite file |
| `RecursiveAI.OneLlm.Cli` | The `onellm` tool: run agents and scripts, chat, inspect runs and costs, with eight [example agents](agents/README.md) (`dotnet tool install -g RecursiveAI.OneLlm.Cli`) |

## Where to go

- **Start here:** [getting started](docs/getting-started.md) (keys, model
  names, structured output, streaming, a script, an agent with a C# tool, a
  decider, grants), then [the happy path and the runtime](docs/happy-path.md).
- **Coming from another library:** [reads like](docs/reads-like.md), call for
  call from Microsoft.Extensions.AI, Microsoft Agent Framework and the
  vendor SDKs.
- **Agents:** [agents](docs/agents.md), [capabilities and grants](docs/capabilities.md),
  [deciders](docs/deciders.md), [templating](docs/templating.md),
  [tool schemas](docs/tool-schemas.md), [JavaScript tools](docs/javascript.md).
- **Providers:** [deployments](docs/deployments.md) (Azure, Bedrock, Vertex,
  compatible servers), [OpenAI](docs/providers-openai.md), [Gemini](docs/gemini.md),
  [images, speech and moderation](docs/media.md),
  [errors and retries](docs/errors-and-retries.md).
- **Running it:** [pricing and token counting](docs/pricing-and-counting.md),
  [stores](docs/stores.md), [telemetry](docs/telemetry.md),
  [the `onellm` command line](docs/cli.md),
  [Microsoft.Extensions.AI](docs/extensions-ai.md).
- **Evidence:** [results](docs/results.md): speed, conformance, parity and
  live runs, with the method. File formats: [`spec/`](spec/).
- **Building from source:** `dotnet build OneLlm.slnx`, then
  `dotnet test --solution OneLlm.slnx`.
- **What changed:** [CHANGELOG.md](CHANGELOG.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE)
at your option. Copyright (c) Recursive AI, LLC. OneLLM is unaffiliated with
the `onellm` package on PyPI and with the OneLLM research model.
