using OneLlm.Media;

namespace OneLlm.Providers.OpenAI;

// The media endpoints. The request and response handling is in OpenAIMedia; this file only gives the provider the capability interfaces.
public sealed partial class OpenAIProvider : IImageProvider, IImageStreamingProvider, ITextToSpeechProvider, ISpeechStreamingProvider, ISpeechToTextProvider, ISpeechToTextStreamingProvider, IModerationProvider
{
    /// <summary>
    /// Generates images (<c>/images/generations</c>), or edits the images in <see cref="ImageRequest.Inputs"/> (<c>/images/edits</c>, with the optional
    /// <see cref="ImageRequest.Mask"/>). GPT image models return base64 images; the content type follows the requested <see cref="ImageRequest.Format"/>
    /// (PNG when the API reports none). The cost is priced from the token usage the API reports, with <c>size</c> and <c>quality</c> as price qualifiers.
    /// </summary>
    /// <param name="request">The request. <see cref="ImageRequest.Count"/> is 1 to 10; an edit takes up to 16 input images.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The images, usage and cost.</returns>
    /// <exception cref="ArgumentException">The request is missing its model or prompt, or has too many images.</exception>
    /// <exception cref="ProviderException">The API failed.</exception>
    public Task<ImageResponse> GenerateImageAsync(ImageRequest request, CancellationToken cancellationToken = default) =>
        _media.GenerateImageAsync(request, cancellationToken);

    /// <summary>Generates or edits an image as a stream: up to <see cref="ImageRequest.PartialImages"/> partial images, then the finished one with its usage and cost.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the stream.</param>
    /// <returns>The events.</returns>
    /// <exception cref="ProviderException">The API failed.</exception>
    public IAsyncEnumerable<ImageStreamEvent> StreamImageAsync(ImageRequest request, CancellationToken cancellationToken = default) =>
        _media.StreamImageAsync(request, cancellationToken);

    /// <summary>
    /// Turns text into speech. Models that <c>/audio/speech</c> serves (<c>tts-1</c>, <c>tts-1-hd</c>, <c>gpt-4o-mini-tts</c>, which OpenAI shuts down on
    /// 2027-01-06) go there: the voice defaults to <c>alloy</c>, the format to the API's own default (mp3), the API reports no usage, so only the
    /// per-character models have a cost, and the response carries a <c>model_deprecated</c> warning naming the shutdown date and the replacement.
    /// <c>gpt-realtime-2.1-mini</c> and the other models whose catalog entry says <c>speechTransport: realtime</c> are not served there; they speak over
    /// the Realtime API's WebSocket: the session is audio-only and the text is read as written. The formats are the ones <c>/audio/speech</c> offers,
    /// <c>wav</c>, <c>pcm</c>, <c>flac</c>, <c>opus</c> (Ogg Opus) and <c>aac</c> (ADTS), made here from the 24 kHz PCM the API outputs, with the same media
    /// types, and <c>pcmu</c> and <c>pcma</c> (G.711, 8 kHz) as the API makes them. <c>mp3</c> is refused until the audio codec library has an MP3 encoder, and
    /// the default is <c>wav</c> until then (<c>mp3</c> afterwards, as for <c>/audio/speech</c>). The usage the response reports is priced, a
    /// <c>transcript_mismatch</c> warning says when the model's own transcript differs from the input, and the transcript is on the response.
    /// </summary>
    /// <param name="request">The request. <see cref="SpeechRequest.Speakers"/> is not supported. On the Realtime transport <see cref="SpeechRequest.Speed"/> must be from 0.25 to 1.5,
    /// the voice one of the model's voices, and <see cref="SpeechRequest.ExtraParameters"/> are merged into the session.</param>
    /// <param name="cancellationToken">Cancels the call; a Realtime connection is closed.</param>
    /// <returns>The audio.</returns>
    /// <exception cref="ArgumentException">The request is missing its model or text, or asks for several speakers.</exception>
    /// <exception cref="Catalog.UnsupportedParameterException">A Realtime model was asked for mp3 (not yet available), or for a speed or voice it cannot produce, or on a deployment other than the direct API.</exception>
    /// <exception cref="ProviderException">The API failed.</exception>
    public Task<SpeechResponse> SynthesizeAsync(SpeechRequest request, CancellationToken cancellationToken = default) =>
        _media.SynthesizeAsync(request, cancellationToken);

    /// <summary>
    /// Starts speech synthesis and returns the audio as it arrives: the API's chunked audio body for <c>/audio/speech</c> models, or the audio deltas of a Realtime
    /// response (see <see cref="SynthesizeAsync"/>; the audio is encoded frame by frame as it arrives, and a wav stream starts with a header whose sizes say "until the end"). The cost of a Realtime stream is
    /// known only at the end and is on <see cref="SpeechAudio.Completion"/> once the audio has been read to the end.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the call and the read.</param>
    /// <returns>The audio stream; the caller disposes it.</returns>
    /// <exception cref="ProviderException">The API failed before the audio began.</exception>
    public Task<SpeechAudio> StreamSynthesisAsync(SpeechRequest request, CancellationToken cancellationToken = default) =>
        _media.StreamSynthesisAsync(request, cancellationToken);

    /// <summary>
    /// Transcribes audio with <c>/audio/transcriptions</c>, or translates it into English with <c>/audio/translations</c> when
    /// <see cref="TranscriptionRequest.Translate"/> is set. The audio is sent as <c>multipart/form-data</c>. Usage is tokens or audio seconds, whichever the model reports.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The transcript with its timed details (for <c>verbose_json</c> and <c>diarized_json</c>), usage and cost.</returns>
    /// <exception cref="ArgumentException">The request has no model or no audio.</exception>
    /// <exception cref="ProviderException">The API failed.</exception>
    public Task<TranscriptionResponse> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default) =>
        _media.TranscribeAsync(request, cancellationToken);

    /// <summary>Transcribes audio as a stream of text deltas followed by the whole transcript. Models that do not stream (<c>whisper-1</c>) answer whole; the API ignores the flag for them and this call then fails with a malformed-response error.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the stream.</param>
    /// <returns>The events.</returns>
    /// <exception cref="ProviderException">The API failed.</exception>
    public IAsyncEnumerable<TranscriptionStreamEvent> StreamTranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default) =>
        _media.StreamTranscribeAsync(request, cancellationToken);

    /// <summary>Classifies texts, and images for models that take them, with <c>/moderations</c>. The endpoint is free; the cost is zero.</summary>
    /// <param name="request">The request. With <see cref="ModerationRequest.Images"/> set, texts and images are checked together and one verdict comes back.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The verdicts.</returns>
    /// <exception cref="ArgumentException">The request has nothing to check.</exception>
    /// <exception cref="ProviderException">The API failed.</exception>
    public Task<ModerationResponse> ModerateAsync(ModerationRequest request, CancellationToken cancellationToken = default) =>
        _media.ModerateAsync(request, cancellationToken);
}
