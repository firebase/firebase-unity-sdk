/*
 * Copyright 2025 Google LLC
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *      http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Collections.Generic;
using System.Linq;
using Firebase.AI.Internal;

namespace Firebase.AI
{
  /// <summary>
  /// A struct used to configure speech generation settings.
  ///
  /// Note: Multi-speaker configurations are not supported by the Live API (e.g.,
  /// <see cref="LiveGenerationConfig"/>).
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct SpeechConfig
  {
    internal readonly string voice;
    internal readonly MultiSpeakerVoiceConfig? multiSpeakerVoiceConfig;
    internal readonly string languageCode;

    private SpeechConfig(string voice, MultiSpeakerVoiceConfig? multiSpeakerVoiceConfig, string languageCode)
    {
      this.voice = voice;
      this.multiSpeakerVoiceConfig = multiSpeakerVoiceConfig;
      this.languageCode = languageCode;
    }

    /// <summary>
    /// See https://cloud.google.com/text-to-speech/docs/chirp3-hd for the list of available voices.
    /// </summary>
    /// <param name="voice"></param>
    /// <param name="languageCode"></param>
    /// <returns></returns>
    public static SpeechConfig UsePrebuiltVoice(string voice, string languageCode = null)
    {
      return new SpeechConfig(voice, null, languageCode);
    }

    /// <summary>
    /// Configure speech synthesis with multiple speakers.
    ///
    /// Note: Multi-speaker configurations are not supported by the Live API (e.g.,
    /// <see cref="LiveGenerationConfig"/>).
    /// </summary>
    /// <param name="multiSpeakerVoiceConfig"></param>
    /// <param name="languageCode"></param>
    /// <returns></returns>
    public static SpeechConfig UseMultiSpeakerVoice(MultiSpeakerVoiceConfig multiSpeakerVoiceConfig, string languageCode = null)
    {
      return new SpeechConfig(null, multiSpeakerVoiceConfig, languageCode);
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for serializing the object to JSON for the API request.
    /// </summary>
    internal Dictionary<string, object> ToJson()
    {
      Dictionary<string, object> dict = new();

      if (!string.IsNullOrWhiteSpace(voice))
      {
        dict["voiceConfig"] = new Dictionary<string, object>() {
          { "prebuiltVoiceConfig" , new Dictionary<string, object>() {
            { "voiceName", voice }
          } }
        };
      }
      else if (multiSpeakerVoiceConfig.HasValue && multiSpeakerVoiceConfig.Value.SpeakerVoiceConfigs != null)
      {
        dict["multiSpeakerVoiceConfig"] = multiSpeakerVoiceConfig.Value.ToJson();
      }

      if (!string.IsNullOrWhiteSpace(languageCode))
      {
        dict["languageCode"] = languageCode;
      }

      return dict;
    }
  }

  /// <summary>
  /// Configuration for a multi-speaker audio generation setup.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct MultiSpeakerVoiceConfig
  {
    /// <summary>
    /// The speaker voice configurations.
    /// </summary>
    public IEnumerable<SpeakerVoiceConfig> SpeakerVoiceConfigs { get; }

    /// <summary>
    /// Create a new `MultiSpeakerVoiceConfig` value.
    /// </summary>
    /// <param name="speakerVoiceConfigs"></param>
    public MultiSpeakerVoiceConfig(IEnumerable<SpeakerVoiceConfig> speakerVoiceConfigs)
    {
      SpeakerVoiceConfigs = speakerVoiceConfigs ?? throw new System.ArgumentNullException(nameof(speakerVoiceConfigs));
    }

    internal Dictionary<string, object> ToJson()
    {
      Dictionary<string, object> dict = new();
      if (SpeakerVoiceConfigs != null)
      {
        var list = new List<object>();
        foreach (var svc in SpeakerVoiceConfigs)
        {
          list.Add(svc.ToJson());
        }
        dict["speakerVoiceConfigs"] = list;
      }
      return dict;
    }
  }

  /// <summary>
  /// Configures a participating speaker within a multi-speaker setup.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct SpeakerVoiceConfig
  {
    /// <summary>
    /// The name of the speaker.
    /// </summary>
    public string Speaker { get; }

    /// <summary>
    /// The name of the voice.
    /// </summary>
    public string VoiceName { get; }

    private SpeakerVoiceConfig(string speaker, string voiceName)
    {
      Speaker = speaker;
      VoiceName = voiceName;
    }

    /// <summary>
    /// Create a new `SpeakerVoiceConfig` using a prebuilt voice.
    /// </summary>
    /// <param name="speaker"></param>
    /// <param name="voiceName"></param>
    /// <returns></returns>
    public static SpeakerVoiceConfig UsePrebuiltVoice(string speaker, string voiceName)
    {
      if (string.IsNullOrWhiteSpace(speaker))
      {
        throw new System.ArgumentException("Speaker name cannot be null or empty.", nameof(speaker));
      }
      if (string.IsNullOrWhiteSpace(voiceName))
      {
        throw new System.ArgumentException("Voice name cannot be null or empty.", nameof(voiceName));
      }
      return new SpeakerVoiceConfig(speaker, voiceName);
    }

    internal Dictionary<string, object> ToJson()
    {
      return new Dictionary<string, object>() {
        { "speaker", Speaker },
        { "voiceConfig", new Dictionary<string, object>() {
          { "prebuiltVoiceConfig" , new Dictionary<string, object>() {
            { "voiceName", VoiceName }
          } }
        } }
      };
    }
  }

  /// <summary>
  /// Structured speech metadata associated with a `ModelContent.TextPart`.
  ///
  /// Used to guide speech generation for a specific piece of text, such as identifying which speaker
  /// says it and the vocal style they should use.
  /// </summary>
  public readonly struct SpeechMetadata
  {
    /// <summary>
    /// Identifies which speaker is speaking this turn. When using a
    /// `MultiSpeakerVoiceConfig`, this should match the `SpeakerVoiceConfig.Speaker` of one of the
    /// configured speakers.
    /// </summary>
    public readonly string Speaker { get; }

    /// <summary>
    /// A natural language description of the vocal style (such as "cheerful").
    /// </summary>
    public readonly string Style { get; }

    /// <summary>
    /// Create a new `SpeechMetadata` object.
    /// </summary>
    /// <param name="speaker">Identifies which speaker is speaking this turn.</param>
    /// <param name="style">A natural language description of the vocal style.</param>
    public SpeechMetadata(string speaker = null, string style = null)
    {
      Speaker = speaker;
      Style = style;
    }

    internal Dictionary<string, object> ToJson()
    {
      Dictionary<string, object> dict = new();
      dict.AddIfHasValue("speaker", Speaker);
      dict.AddIfHasValue("style", Style);
      return dict;
    }
  }

  /// <summary>
  /// A struct used to configure speech transcription settings.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct AudioTranscriptionConfig
  {
    /// <summary>
    /// Intended for internal use only.
    /// This method is used for serializing the object to JSON for the API request.
    /// </summary>
    internal Dictionary<string, object> ToJson()
    {
      Dictionary<string, object> dict = new();
      return dict;
    }
  }

  /// <summary>
  /// Configures the sliding window context compression mechanism.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct SlidingWindow
  {
    /// <summary>
    /// The session reduction target, i.e., how many tokens we should keep.
    /// </summary>
    public int? TargetTokens { get; }

    public SlidingWindow(int? targetTokens = null)
    {
      TargetTokens = targetTokens;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for serializing the object to JSON for the API request.
    /// </summary>
    internal Dictionary<string, object> ToJson()
    {
      var dict = new Dictionary<string, object>();
      dict.AddIfHasValue("targetTokens", TargetTokens);
      return dict;
    }
  }

  /// <summary>
  /// Enables context window compression to manage the model's context window.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct ContextWindowCompressionConfig
  {
    /// <summary>
    /// The number of tokens (before running a turn) that triggers the context
    /// window compression.
    /// </summary>
    public int? TriggerTokens { get; }

    /// <summary>
    /// The sliding window compression mechanism.
    /// </summary>
    public SlidingWindow? SlidingWindow { get; }

    public ContextWindowCompressionConfig(int? triggerTokens = null, SlidingWindow? slidingWindow = null)
    {
      TriggerTokens = triggerTokens;
      SlidingWindow = slidingWindow;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for serializing the object to JSON for the API request.
    /// </summary>
    internal Dictionary<string, object> ToJson()
    {
      var dict = new Dictionary<string, object>();
      dict.AddIfHasValue("triggerTokens", TriggerTokens);
      dict.AddIfHasValue("slidingWindow", SlidingWindow?.ToJson());
      return dict;
    }
  }

  /// <summary>
  /// A struct defining model parameters to be used when generating live session content.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveGenerationConfig
  {
    private readonly SpeechConfig? _speechConfig;
    private readonly List<ResponseModality> _responseModalities;
    private readonly float? _temperature;
    private readonly float? _topP;
    private readonly float? _topK;
    private readonly int? _maxOutputTokens;
    private readonly float? _presencePenalty;
    private readonly float? _frequencyPenalty;
    private readonly AudioTranscriptionConfig? _inputAudioTranscription;
    private readonly AudioTranscriptionConfig? _outputAudioTranscription;
    private readonly ContextWindowCompressionConfig? _contextWindowCompression;
    private readonly RealtimeInputConfig? _realtimeInputConfig;
    private readonly ThinkingConfig? _thinkingConfig;

    internal readonly AudioTranscriptionConfig? InputAudioTranscription => _inputAudioTranscription;
    internal readonly AudioTranscriptionConfig? OutputAudioTranscription => _outputAudioTranscription;
    internal readonly ContextWindowCompressionConfig? ContextWindowCompression => _contextWindowCompression;
    internal readonly RealtimeInputConfig? RealtimeInputConfig => _realtimeInputConfig;

    /// <summary>
    /// Creates a new `LiveGenerationConfig` value.
    ///
    /// See the
    /// [Configure model parameters](https://firebase.google.com/docs/vertex-ai/model-parameters)
    /// guide and the
    /// [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// for more details.
    /// </summary>
    /// 
    /// <param name="speechConfig">The speech configuration to use if generating audio output.</param>
    /// 
    /// <param name="responseModalities">A list of response types to receive from the model.
    /// Note: Currently only supports being provided one type, despite being a list.</param>
    /// 
    /// <param name="temperature">Deprecated: Not supported in Gemini 3.x and later models. The model will ignore this parameter if it's included in a request. Omit this parameter and let the model manage sampling automatically.
    ///
    /// Controls the randomness of the language model's output. Higher values (for
    /// example, 1.0) make the text more random and creative, while lower values (for example,
    /// 0.1) make it more focused and deterministic.
    ///
    /// > Note: A temperature of 0 means that the highest probability tokens are always selected.
    /// > In this case, responses for a given prompt are mostly deterministic, but a small amount
    /// > of variation is still possible.
    ///
    /// > Important: The range of supported temperature values depends on the model; see the
    /// > [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// > for more details.</param>
    /// 
    /// <param name="topP">Deprecated: Not supported in Gemini 3.x and later models. The model will ignore this parameter if it's included in a request. Omit this parameter and let the model manage sampling automatically.
    ///
    /// Controls diversity of generated text. Higher values (e.g., 0.9) produce more diverse
    /// text, while lower values (e.g., 0.5) make the output more focused.
    ///
    /// The supported range is 0.0 to 1.0.
    ///
    /// > Important: The default `topP` value depends on the model; see the
    /// [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// for more details.</param>
    /// 
    /// <param name="topK">Deprecated: Not supported in Gemini 3.x and later models. The model will ignore this parameter if it's included in a request. Omit this parameter and let the model manage sampling automatically.
    ///
    /// Limits the number of highest probability words the model considers when generating
    /// text. For example, a topK of 40 means only the 40 most likely words are considered for the
    /// next token. A higher value increases diversity, while a lower value makes the output more
    /// deterministic.
    ///
    /// The supported range is 1 to 40.
    ///
    /// > Important: Support for `topK` and the default value depends on the model; see the
    /// [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// for more details.</param>
    /// 
    /// <param name="maxOutputTokens">Maximum number of tokens that can be generated in the response.
    /// See the configure model parameters [documentation](https://firebase.google.com/docs/vertex-ai/model-parameters?platform=ios#max-output-tokens)
    /// for more details.</param>
    /// 
    /// <param name="presencePenalty">Deprecated: Not supported in Gemini 3.x and later models. Requests that include this parameter will fail with a 400 error. Omit this parameter.
    ///
    /// Controls the likelihood of repeating the same words or phrases already
    /// generated in the text. Higher values increase the penalty of repetition, resulting in more
    /// diverse output.
    ///
    /// > Note: While both `presencePenalty` and `frequencyPenalty` discourage repetition,
    /// > `presencePenalty` applies the same penalty regardless of how many times the word/phrase
    /// > has already appeared, whereas `frequencyPenalty` increases the penalty for *each*
    /// > repetition of a word/phrase.
    ///
    /// > Important: The range of supported `presencePenalty` values depends on the model; see the
    /// > [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// > for more details.</param>
    /// 
    /// <param name="frequencyPenalty">Deprecated: Not supported in Gemini 3.x and later models. Requests that include this parameter will fail with a 400 error. Omit this parameter.
    ///
    /// Controls the likelihood of repeating words or phrases, with the penalty
    /// increasing for each repetition. Higher values increase the penalty of repetition,
    /// resulting in more diverse output.
    ///
    /// > Note: While both `frequencyPenalty` and `presencePenalty` discourage repetition,
    /// > `frequencyPenalty` increases the penalty for *each* repetition of a word/phrase, whereas
    /// > `presencePenalty` applies the same penalty regardless of how many times the word/phrase
    /// > has already appeared.
    ///
    /// > Important: The range of supported `frequencyPenalty` values depends on the model; see
    /// > the
    /// > [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// > for more details.</param>
    /// 
    /// <param name="stopSequences">A set of up to 5 `String`s that will stop output generation. If specified,
    /// the API will stop at the first appearance of a stop sequence. The stop sequence will not
    /// be included as part of the response. See the
    /// [Cloud documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/inference#generationconfig)
    /// for more details.</param>
    /// <param name="realtimeInputConfig">Configures model input behavior in the Live API (e.g. voice activity detection).</param>
    /// <param name="thinkingConfig">Configures thinking behavior for compatible models in a Live API
    /// session (Public Preview). Leave `null` to omit from session setup when targeting models that
    /// do not support thinking configuration.</param>
    public LiveGenerationConfig(
        SpeechConfig? speechConfig = null,
        IEnumerable<ResponseModality> responseModalities = null,
        float? temperature = null,
        float? topP = null,
        float? topK = null,
        int? maxOutputTokens = null,
        float? presencePenalty = null,
        float? frequencyPenalty = null,
        AudioTranscriptionConfig? inputAudioTranscription = null,
        AudioTranscriptionConfig? outputAudioTranscription = null,
        ContextWindowCompressionConfig? contextWindowCompression = null,
        RealtimeInputConfig? realtimeInputConfig = null,
        ThinkingConfig? thinkingConfig = null)
    {
      _speechConfig = speechConfig;
      _responseModalities = responseModalities != null ?
          new List<ResponseModality>(responseModalities) : new List<ResponseModality>();
      _temperature = temperature;
      _topP = topP;
      _topK = topK;
      _maxOutputTokens = maxOutputTokens;
      _presencePenalty = presencePenalty;
      _frequencyPenalty = frequencyPenalty;
      _inputAudioTranscription = inputAudioTranscription;
      _outputAudioTranscription = outputAudioTranscription;
      _contextWindowCompression = contextWindowCompression;
      _realtimeInputConfig = realtimeInputConfig;
      _thinkingConfig = thinkingConfig;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for serializing the object to JSON for the API request.
    /// </summary>
    internal Dictionary<string, object> ToJson()
    {
      Dictionary<string, object> jsonDict = new();
      jsonDict.AddIfHasValue("speechConfig", _speechConfig?.ToJson());
      if (_responseModalities != null && _responseModalities.Any())
      {
        jsonDict["responseModalities"] =
            _responseModalities.Select(EnumConverters.ResponseModalityToString).ToList();
      }
      jsonDict.AddIfHasValue("temperature", _temperature);
      jsonDict.AddIfHasValue("topP", _topP);
      jsonDict.AddIfHasValue("topK", _topK);
      jsonDict.AddIfHasValue("maxOutputTokens", _maxOutputTokens);
      jsonDict.AddIfHasValue("presencePenalty", _presencePenalty);
      jsonDict.AddIfHasValue("frequencyPenalty", _frequencyPenalty);
      jsonDict.AddIfHasValue("thinkingConfig", _thinkingConfig?.ToJson());

      return jsonDict;
    }
  }

  /// <summary>
  /// Configuration for the session resumption mechanism.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public class SessionResumptionConfig
  {
    /// <summary>
    /// The session resumption handle of the previous session to restore.
    /// </summary>
    public string Handle { get; }

    /// <summary>
    /// Create a new, resumable Session.
    /// </summary>
    public SessionResumptionConfig()
    {
      Handle = null;
    }

    /// <summary>
    /// Resume a previous Session with the given handle.
    /// </summary>
    public SessionResumptionConfig(string handle)
    {
      Handle = handle;
    }


    internal Dictionary<string, object> ToJson()
    {
      var dict = new Dictionary<string, object>();
      dict.AddIfHasValue("handle", Handle);
      return dict;
    }
  }
}
