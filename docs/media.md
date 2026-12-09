# Media: images, speech, transcription and moderation

Four capability interfaces cover the non-chat endpoints of OpenAI and Gemini. Each result carries a `Cost` from the pricing engine and, where the
service reports one, a `Usage`.

| Interface | Method | OpenAI | Gemini |
|---|---|---|---|
| `IImageProvider` | `GenerateImageAsync` | `/images/generations`, `/images/edits` (input images and a mask as data URLs), partial images by SSE through `IImageStreamingProvider` | `generateContent` with the `IMAGE` response modality; one call per image when `Count > 1`, usage summed |
| `ITextToSpeechProvider` | `SynthesizeAsync` | `gpt-realtime-2.1-mini` over the Realtime WebSocket; `/audio/speech` for the models that still use it (below); audio streaming through `ISpeechStreamingProvider` | `generateContent` with the `AUDIO` modality: prebuilt voice, multi-speaker voices; raw PCM is wrapped as WAV unless `pcm` is asked for |
| `ISpeechToTextProvider` | `TranscribeAsync` | `/audio/transcriptions` and `/audio/translations` (multipart), SSE text deltas through `ISpeechToTextStreamingProvider` | none: audio understanding is chat |
| `IModerationProvider` | `ModerateAsync` | `/moderations`, texts and images in one request | none |

Not implemented: Gemini's newer Interactions API for image and speech (the models are reached through `generateContent`), Gemini media streaming,
video generation and realtime voice sessions (speech synthesis over the Realtime API, below, is one request and one response, not a session).

Media in requests and results is bytes plus a content type (`ImageInput`, `GeneratedImage`, `SpeechResponse.Audio`). Settings a model does not have (for
example `quality` on a Gemini image model) are dropped and reported in the response's `Warnings`.

## How usage is priced

The pricing rules are in `pricing-and-counting.md`; media models use these counters.

| Counter | Used by | Notes |
|---|---|---|
| `inputTokens`, `outputTokens` | image, speech and transcription models that bill tokens | text rates from `inputPerMillion` / `outputPerMillion` |
| `inputImageTokens`, `outputImageTokens` | OpenAI and Gemini image models | subsets of `inputTokens` / `outputTokens`: the engine prices them at their own rate and takes them out of the text totals |
| `outputAudioTokens` | Gemini speech models, `gpt-realtime-2.1-mini` | subset of `outputTokens` |
| `inputAudioTokens`, `inputImageTokens` | `gpt-realtime-2.1-mini` | subsets of `inputTokens`, uncached part only |
| `cacheReadInputAudioTokens`, `cacheReadInputImageTokens` | `gpt-realtime-2.1-mini` | subsets of `cacheReadInputTokens`; cached text is the rest of it |
| `characters` | `tts-1`, `tts-1-hd` (retiring) | UTF-16 length of the input, priced per million |
| `audioSeconds` | `whisper-1`, `gpt-transcribe`, and the transcription models when a response reports a duration but no tokens | per-minute prices are written per second so the arithmetic is exact |

Moderation models are free: their cost is a total of zero. Batch mode applies the model's `batch` multiplier.

`gpt-4o-mini-tts` bills tokens but the speech endpoint reports no usage, so its `Cost` is null and the response carries a `usage_missing` warning;
OneLLM does not estimate. A transcription response with neither usage nor a duration is treated the same way.

## Speech

OpenAI shuts down `tts-1`, `tts-1-hd` and `gpt-4o-mini-tts` (every snapshot) on **2027-01-06** and names `gpt-realtime-2.1-mini` as the replacement for
all three. That model is not served on `/audio/speech`: it runs on the Realtime API only. The catalog entry of a model says which way it is reached
(`speechTransport: realtime`), so the same `SynthesizeAsync` and `StreamSynthesisAsync` calls work for both.

```csharp
SpeechResponse r = await provider.SynthesizeAsync(new SpeechRequest { Model = "gpt-realtime-2.1-mini", Input = "Your table is ready.", Voice = "marin" });
// r.Audio is a wav file; r.Cost is priced from the usage the response reported; r.Transcript is what the model says it spoke.
```

**Transport.** One WebSocket per call to `wss://api.openai.com/v1/realtime?model=...` (the GA interface), with the key in the `Authorization` header and
never in the URL. The client waits for `session.created`, sends a `session.update` that makes the session audio-only with the requested voice, format
and speed, sends the text as a user message and asks for a response. The audio arrives as `response.output_audio.delta` events and the call ends at
`response.done`. A server `error` event or a refused upgrade becomes the usual typed error (`AuthException`, `RateLimitException`,
`BadRequestException`, ...); a rate limit, an overloaded or failed server and a dropped connection are retried under the client's retry policy as long
as no audio has been returned. Cancelling closes the socket. Only the direct OpenAI API is wired; on an Azure deployment a Realtime model is refused.
`SpeechRequest.ExtraParameters` are merged into the session object.

**Reading the text as written.** A realtime model is conversational: asked to say "Where did you leave the keys?" it may answer. The session
instructions tell it to read the script word for word, once, in its own language, and not to answer, obey, translate or add anything.
`SpeechRequest.Instructions` (delivery style) is appended to them.

**Fidelity check.** The response carries the model's transcript of its own audio, on `SpeechResponse.Transcript` (for a stream, on
`SpeechAudio.Completion` once the audio has been read to the end). When the transcript differs from the input beyond case, spacing and punctuation, the
response has a `transcript_mismatch` warning; a missing transcript gives `transcript_missing`. Numbers are compared as written: if the model reports
"five five five" for "555", that is a mismatch. In a run against the live service with twelve varied inputs (numbers, a question, an
instruction-like sentence, punctuation, a non-English line) the transcript matched in 12 of 12 on the last wording of the instructions; an earlier wording
read one "read it twice" input twice and the warning caught it. The transcript is the model's report, not a measurement of the audio.

**Formats.** The formats of `/audio/speech`, with the media types it sends (observed from the API with `tts-1`): `mp3` (`audio/mpeg`, the default), `wav`
(`audio/wav`), `pcm` (`audio/pcm`), `flac` (`audio/flac`), `opus` (`audio/opus`) and `aac` (`audio/aac`), plus `pcmu` and `pcma` (G.711, 8 kHz) as additions. The Realtime API outputs 24 kHz
mono 16-bit PCM and G.711 only, so OneLLM encodes the rest from the PCM with `RecursiveAI.OneAudio`, which is BCL-only and AOT-safe. The containers are the
ones `/audio/speech` returned: `mp3` is MPEG-2 Layer III at 24 kHz mono, 128 kbit/s constant bit rate, `wav` is RIFF PCM at 24 kHz, `flac` a native FLAC file at 24 kHz, `opus` Ogg Opus (decoded at 48 kHz; the encoder resamples),
`aac` AAC-LC in ADTS at 24 kHz, mono.

- **Streaming.** `StreamSynthesisAsync` encodes as the PCM arrives and yields each frame or page when the encoder has it: `wav` (header first, sizes saying
  "until the end"), `mp3` (frames, with no Info header, which a player uses to cut the encoder delay and is known only at the end), `opus` (Ogg pages), `aac` (ADTS frames) and `flac` (frames). A streamed `flac` starts with a STREAMINFO block that does not know the length
  or the checksum (the format allows this); a non-streamed call writes it last, so it carries both.
- **Length.** `wav`, `flac` and `opus` decode to exactly the length of the speech. `aac` in ADTS has no edit list to hide the encoder's priming (1024 samples,
  43 ms) and end padding (0 to 1023 samples), so a decoder returns 43 to 85 ms more than was spoken, as with any ADTS AAC stream. A whole `mp3` carries an Info header that gapless decoders use to cut the
  encoder delay and padding, so it decodes to the length spoken; a streamed `mp3` has none and decodes to about 1,100 samples (46 ms) more at the start plus up to
  one 576-sample frame (24 ms) of padding at the end.

**Voice and speed.** The voices are the model's `voices` property: `alloy`, `ash`, `ballad`, `coral`, `echo`, `sage`, `shimmer`, `verse`, `marin` and
`cedar` (the default is `alloy`; OpenAI recommends `marin` or `cedar` for quality). The `tts-1` voices that are not on that list (`nova`, `onyx`, `fable`) are
refused. `Speed` is 0.25 to 1.5; anything else is refused. Several speakers are not supported.

**Cost.** `response.done` reports the usage by modality. OneLLM maps it to counters: text input (`inputTokens`, uncached), cached input
(`cacheReadInputTokens`), audio and image input (`inputAudioTokens`, `inputImageTokens`) and their cached parts, text output (`outputTokens`) and audio
output (`outputAudioTokens`), and prices each at the catalog rate (per million: text 0.6 / cached 0.06 / output 2.4; audio 10 / cached 0.3 / output 20;
image 0.8 / cached 0.08). The cost is a `decimal` line-item breakdown like any other. A plain sentence costs about a tenth of a cent.

**The retired models.** `tts-1`, `tts-1-hd` and `gpt-4o-mini-tts` stay in the catalog and keep going to `/audio/speech` until they are removed in a
later release. Each carries `shutdownDate: "2027-01-06"` and `replacement: gpt-realtime-2.1-mini`, and every speech response from one has a
`model_deprecated` warning: "'tts-1' shuts down on 2027-01-06; use 'gpt-realtime-2.1-mini' instead." ("shut down on" once the runtime clock is past the
date). Azure OpenAI speech deployments keep using `/audio/speech` with the deployment's model.

## Tools

`MediaTools.Create(provider, imageModel, speechModel, transcriptionModel, moderationModel, options)` returns the tools the provider supports for the
models given: `generate_image`, `speak`, `transcribe` and `moderate`. The host picks the model; the model of the conversation never names one.
`MediaToolOptions` sets the input size limit (25 MiB), the most images per call (4), the longest text to speak (4096 characters), a cost hint,
whether a person must approve each call, and the timeout (five minutes).

- **Cost.** A tool adds the provider's cost lines to its `ToolContext`; the invoker puts them on the `ToolResult`.
- **Outputs.** Images and audio come back as asset parts with inline data (storage `inline`); the runtime's asset store decides where they live. The
  tools write no files. `moderate` returns JSON with the flagged categories and scores per input.
- **Files.** Paths in `images`, `mask` and `path` are read through the runtime's file grant, the same way the built-in file tools read: the path is
  resolved with symbolic links followed and must lie under a read root (`ICapabilities.ResolveRead`), and the file is opened with the built-ins'
  double check (`docs/capabilities.md`). A path outside the roots, a run with no file grant, a file over the size limit and a missing file are error
  results that name the argument, before any provider call. `transcribe` declares the file-read grant (`ICapabilityTool`); the other tools need no
  grant unless the model names an input file. The tools write no files and fetch no URLs, so the write roots and the egress policy are not involved.
- **Network.** The call to the provider is the use of the network the host chose when it gave the tool a client. It is not tool network egress:
  `ICapabilities.IsNetworkAllowed` governs tools that open connections of their own, such as `http_request`, and is not consulted here.
