# RecursiveAI.OneLlm

**LLM calls and agents for .NET: one C# API over Anthropic, OpenAI, Gemini and any OpenAI-compatible server, with the cost of every call in `decimal` line items, and agents defined as files you can run, save and resume.** No vendor SDKs: each provider's own API (chat, streaming, tools, structured output, reasoning, caching, batch, embeddings, images, speech) is implemented on .NET itself, trim and NativeAOT safe on its main paths. Targets .NET 10.

```sh
dotnet add package RecursiveAI.OneLlm
```

```csharp
using OneLlm;

// One call shape for every provider; the model name picks it.
string answer = await Llm.AskAsync("claude-sonnet", "In one sentence, what is a monad?");

// Every result carries its token usage and a decimal cost.
AskResult r = await Llm.GenerateAsync("gemini-flash", "Name three prime numbers.", []);   // [] = no attachments
Console.WriteLine($"{r.Text} [{r.Usage?.InputTokens} in, {r.Usage?.OutputTokens} out, ${r.Cost.Total}]");
```

Set `ANTHROPIC_API_KEY`, `OPENAI_API_KEY` or `GEMINI_API_KEY` for the provider you use. Agents with C# tools, scripts, deciders, grants and stores: see the README.

- README: https://github.com/recursive-ai-oss/onellm-csharp#readme
- [Getting started](https://github.com/recursive-ai-oss/onellm-csharp/blob/main/docs/getting-started.md)
- [Reads like](https://github.com/recursive-ai-oss/onellm-csharp/blob/main/docs/reads-like.md): call-for-call tables from Microsoft.Extensions.AI, Microsoft Agent Framework and the vendor SDKs
- [Changelog](https://github.com/recursive-ai-oss/onellm-csharp/blob/main/CHANGELOG.md)

Related packages: `RecursiveAI.OneLlm.Extensions.AI`, `RecursiveAI.OneLlm.Web`, `RecursiveAI.OneLlm.JavaScript`, `RecursiveAI.OneLlm.EntityFrameworkCore`, `RecursiveAI.OneLlm.OneLite`, and the `onellm` tool, `RecursiveAI.OneLlm.Cli`.

Licensed under MIT OR Apache-2.0. Copyright (c) Recursive AI, LLC. OneLLM is unaffiliated with the `onellm` package on PyPI and with the OneLLM research model.
