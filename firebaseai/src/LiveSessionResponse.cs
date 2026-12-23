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
using System.Globalization;
using Google.MiniJSON;
using Firebase.AI.Internal;
using System.Linq;
using System;
using System.Text;

namespace Firebase.AI
{
  /// <summary>
  /// Represents the response from the model for live content updates.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionResponse
  {

    /// <summary>
    /// The detailed message from the live session.
    /// </summary>
    public readonly ILiveSessionMessage Message { get; }

    /// <summary>
    /// The response's content as text, if it exists.
    /// </summary>
    public string Text
    {
      get
      {
        StringBuilder stringBuilder = new();
        if (Message is LiveSessionContent content && content.Content != null)
        {
          foreach (var part in content.Content?.Parts)
          {
            if (part is ModelContent.TextPart textPart)
            {
              stringBuilder.Append(textPart.Text);
            }
          }
        }
        return stringBuilder.ToString();
      }
    }

    /// <summary>
    /// The response's content that was audio, if it exists.
    /// </summary>
    public IReadOnlyList<byte[]> Audio
    {
      get
      {
        if (Message is LiveSessionContent content)
        {
          var parts = content.Content?.Parts ?? Enumerable.Empty<ModelContent.Part>();
          return parts
              .OfType<ModelContent.InlineDataPart>()
              .Where(part => part.MimeType != null && part.MimeType.StartsWith("audio/"))
              .Select(part => part.Data.ToArray())
              .ToList();
        }
        return null;
      }
    }

    /// <summary>
    /// The response's content that was audio, if it exists, converted into floats.
    /// </summary>
    public IReadOnlyList<float[]> AudioAsFloat
    {
      get
      {
        return Audio?.Select(AudioHelpers.ConvertPcmBytesToFloat).ToArray();
      }
    }

    /// <summary>
    /// Token usage metadata reported by the server for this response, or `null` if omitted.
    /// </summary>
    public UsageMetadata? UsageMetadata { get; }

    private LiveSessionResponse(ILiveSessionMessage liveSessionMessage, UsageMetadata? usageMetadata = null)
    {
      Message = liveSessionMessage;
      UsageMetadata = usageMetadata;
    }

    private static UsageMetadata? ParseUsageMetadata(Dictionary<string, object> jsonDict)
    {
      return jsonDict.ParseNullableObject("usageMetadata", Firebase.AI.UsageMetadata.FromJson);
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionResponse? FromJson(string jsonString)
    {
      return Json.Deserialize(jsonString) is Dictionary<string, object> jsonDict
          ? FromJson(jsonDict)
          : null;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionResponse? FromJson(Dictionary<string, object> jsonDict)
    {
      if (jsonDict == null || jsonDict.ContainsKey("setupComplete"))
      {
        // We don't want to pass this along to the user, so return null instead.
        return null;
      }

      UsageMetadata? usageMetadata = ParseUsageMetadata(jsonDict);

      if (jsonDict.TryParseValue("voiceActivity", out Dictionary<string, object> voiceActivity) &&
          (!jsonDict.TryParseValue("serverContent", out Dictionary<string, object> existingServerContent, JsonParseOptions.None) ||
           existingServerContent.Count == 0))
      {
        // Note: Some Gemini 3.x Live models (e.g. gemini-3.1-flash-live-preview) emit an empty
        // "serverContent": {} sibling alongside top-level "voiceActivity" in the same JSON frame.
        return new LiveSessionResponse(LiveSessionVoiceActivity.FromJson(voiceActivity), usageMetadata);
      }
      else if (jsonDict.TryParseValue("serverContent", out Dictionary<string, object> serverContent))
      {
        return new LiveSessionResponse(LiveSessionContent.FromJson(serverContent), usageMetadata);
      }
      else if (jsonDict.TryParseValue("toolCall", out Dictionary<string, object> toolCall))
      {
        return new LiveSessionResponse(LiveSessionToolCall.FromJson(toolCall), usageMetadata);
      }
      else if (jsonDict.TryParseValue("toolCallCancellation", out Dictionary<string, object> toolCallCancellation))
      {
        return new LiveSessionResponse(LiveSessionToolCallCancellation.FromJson(toolCallCancellation), usageMetadata);
      }
      else if (jsonDict.TryParseValue("goAway", out Dictionary<string, object> goAway))
      {
        return new LiveSessionResponse(LiveSessionGoingAway.FromJson(goAway), usageMetadata);
      }
      else if (jsonDict.TryParseValue("sessionResumptionUpdate", out Dictionary<string, object> sessionResumptionUpdate))
      {
        return new LiveSessionResponse(LiveSessionResumptionUpdate.FromJson(sessionResumptionUpdate), usageMetadata);
      }
      else if (usageMetadata.HasValue)
      {
#if FIREBASE_LOG_REST_CALLS
        if (jsonDict.Count > 1)
        {
          UnityEngine.Debug.Log($"Unrecognized LiveSessionResponse payload alongside usageMetadata, keys: {string.Join(',', jsonDict.Keys)}");
        }
#endif
        return new LiveSessionResponse(new LiveSessionUnknownMessage(), usageMetadata);
      }
      else
      {
        // TODO: Determine if we want to log this, or just ignore it?
#if FIREBASE_LOG_REST_CALLS
        UnityEngine.Debug.Log($"Failed to parse LiveSessionResponse from JSON, with keys: {string.Join(',', jsonDict.Keys)}");
#endif
        return null;
      }
    }

    /// <summary>
    /// Intended for internal use only.
    /// Deserializes a WebSocket JSON frame that may contain both `voiceActivity` and a non-empty
    /// `serverContent` payload in the same `BidiGenerateContentServerMessage`.
    /// </summary>
    internal static IEnumerable<LiveSessionResponse> FromJsonFrames(string jsonString)
    {
      if (Json.Deserialize(jsonString) is not Dictionary<string, object> jsonDict ||
          jsonDict.ContainsKey("setupComplete"))
      {
        yield break;
      }

      if (jsonDict.TryParseValue("voiceActivity", out Dictionary<string, object> voiceActivity) &&
          jsonDict.TryParseValue("serverContent", out Dictionary<string, object> serverContent) &&
          serverContent.Count > 0)
      {
        UsageMetadata? usageMetadata = ParseUsageMetadata(jsonDict);
        yield return new LiveSessionResponse(LiveSessionVoiceActivity.FromJson(voiceActivity));
        yield return new LiveSessionResponse(LiveSessionContent.FromJson(serverContent), usageMetadata);
        yield break;
      }

      if (FromJson(jsonDict) is LiveSessionResponse singleResponse)
      {
        yield return singleResponse;
      }
    }
  }

  internal readonly struct LiveSessionUnknownMessage : ILiveSessionMessage { }

  /// <summary>
  /// Represents a message received from a live session.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public interface ILiveSessionMessage { }

  /// <summary>
  /// The activity status of a Live session, sent alongside
  /// <see cref="LiveSessionContent.TurnComplete"/> to indicate whether background reasoning or
  /// asynchronous tool execution is still in progress.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public enum InteractionStatus
  {
    /// <summary>
    /// Unspecified interaction status.
    /// </summary>
    Unspecified = 0,
    /// <summary>
    /// The server is still actively processing user input, running extended thinking, or awaiting
    /// asynchronous tool execution. More model output may follow even if
    /// <see cref="LiveSessionContent.TurnComplete"/> is `true`.
    /// </summary>
    InProgress = 1,
    /// <summary>
    /// The server has completed all processing, tool execution, and background reasoning.
    /// </summary>
    Idle = 2,
  }

  /// <summary>
  /// Content generated by the model in a live session.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionContent : ILiveSessionMessage
  {
    /// <summary>
    /// The main content data of the response. This can be `null` if there was no content.
    /// </summary>
    public readonly ModelContent? Content { get; }

    /// <summary>
    /// Whether the turn is complete. If true, indicates that the model has finished
    /// generating the current turn. When using extended thinking or non-blocking tool calls, the
    /// server may emit an intermediate `TurnComplete` with <see cref="InteractionStatus"/> set to
    /// <see cref="Firebase.AI.InteractionStatus.InProgress"/> while background work continues,
    /// followed by a final `TurnComplete` with <see cref="Firebase.AI.InteractionStatus.Idle"/>
    /// once the entire interaction finishes.
    /// </summary>
    public readonly bool TurnComplete { get; }

    /// <summary>
    /// Whether generation was interrupted. If true, indicates that a
    /// client message has interrupted current model.
    /// </summary>
    public readonly bool Interrupted { get; }

    /// <summary>
    /// The input transcription. Note that the transcription is independent to
    /// the Content, and doesn't imply any ordering between them.
    /// </summary>
    public readonly Transcription? InputTranscription { get; }

    /// <summary>
    /// The output transcription. Note that the transcription is independent to
    /// the Content, and doesn't imply any ordering between them.
    /// </summary>
    public readonly Transcription? OutputTranscription { get; }

    /// <summary>
    /// The current activity status of the live session, sent alongside
    /// <see cref="TurnComplete"/>. Returns `null` when absent from the server message.
    /// </summary>
    public readonly InteractionStatus? InteractionStatus { get; }

    // Returns true when this frame should end an ongoing LiveSession.ReceiveAsync stream.
    internal readonly bool ShouldEndReceiveStream =>
        TurnComplete && InteractionStatus != Firebase.AI.InteractionStatus.InProgress;

    private LiveSessionContent(ModelContent? content, bool turnComplete, bool interrupted,
        Transcription? input, Transcription? output, InteractionStatus? interactionStatus)
    {
      Content = content;
      TurnComplete = turnComplete;
      Interrupted = interrupted;
      InputTranscription = input;
      OutputTranscription = output;
      InteractionStatus = interactionStatus;
    }

    private static InteractionStatus ParseInteractionStatus(string value)
    {
      return value switch
      {
        "INTERACTION_STATUS_UNSPECIFIED" => Firebase.AI.InteractionStatus.Unspecified,
        "IN_PROGRESS" => Firebase.AI.InteractionStatus.InProgress,
        "IDLE" => Firebase.AI.InteractionStatus.Idle,
        _ => Firebase.AI.InteractionStatus.Unspecified,
      };
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionContent FromJson(Dictionary<string, object> jsonDict)
    {
      return new LiveSessionContent(
        jsonDict.ParseNullableObject("modelTurn", ModelContent.FromJson),
        jsonDict.ParseValue<bool>("turnComplete"),
        jsonDict.ParseValue<bool>("interrupted"),
        jsonDict.ParseNullableObject("inputTranscription", Transcription.FromJson),
        jsonDict.ParseNullableObject("outputTranscription", Transcription.FromJson),
        jsonDict.ParseNullableEnum("interactionStatus", ParseInteractionStatus)
      );
    }
  }

  /// <summary>
  /// A request to use a tool from the live session.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionToolCall : ILiveSessionMessage
  {
    private readonly IReadOnlyList<ModelContent.FunctionCallPart> _functionCalls;

    /// <summary>
    /// A list of `ModelContent.FunctionCallPart` included in the response, if any.
    ///
    /// This will be empty if no function calls are present.
    /// </summary>
    public IReadOnlyList<ModelContent.FunctionCallPart> FunctionCalls
    {
      get
      {
        return _functionCalls ?? new List<ModelContent.FunctionCallPart>();
      }
    }

    private LiveSessionToolCall(List<ModelContent.FunctionCallPart> functionCalls)
    {
      _functionCalls = functionCalls;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionToolCall FromJson(Dictionary<string, object> jsonDict)
    {
      return new LiveSessionToolCall(
          jsonDict.ParseObjectList("functionCalls",
            innerDict => ModelContentJsonParsers.FunctionCallPartFromJson(innerDict, null, null)));
    }
  }

  /// <summary>
  /// A request to cancel using a tool from the live session.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionToolCallCancellation : ILiveSessionMessage
  {
    private readonly IReadOnlyList<string> _functionIds;

    /// <summary>
    /// The list of Function IDs to cancel.
    /// </summary>
    public IReadOnlyList<string> FunctionIds
    {
      get
      {
        return _functionIds ?? new List<string>();
      }
    }

    private LiveSessionToolCallCancellation(List<string> functionIds)
    {
      _functionIds = functionIds;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionToolCallCancellation FromJson(Dictionary<string, object> jsonDict)
    {
      return new LiveSessionToolCallCancellation(
          jsonDict.ParseStringList("ids"));
    }
  }

  /// <summary>
  /// A server message indicating that the server will not be able to service the
  /// client soon.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionGoingAway : ILiveSessionMessage
  {
    /// <summary>
    /// The remaining time before the connection will be terminated as ABORTED.
    /// </summary>
    public readonly TimeSpan TimeLeft { get; }

    private LiveSessionGoingAway(TimeSpan timeLeft)
    {
      TimeLeft = timeLeft;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionGoingAway FromJson(Dictionary<string, object> jsonDict)
    {
      double seconds = 0;

      // The expected format of the Go Away message is:
      //
      // "goAway": {
      //  "timeLeft": "50s"
      // }
      //
      // What is passed to this method should already be the underlying dictionary,
      // so we just need to parse the timeLeft string.
      // If for some reason we fail to parse the string, we want to default to 0.
      try
      {
        if (jsonDict.TryParseValue("timeLeft", out string timeLeft))
        {
          // Strip off the ending 's'
          if (timeLeft != null && timeLeft.EndsWith('s'))
          {
            seconds = double.Parse(timeLeft.TrimEnd('s'));
          }
        }
      }
      catch (Exception e)
      {
        UnityEngine.Debug.LogError("Failed to properly parse GoingAwayNotice: " + e);
      }

      return new LiveSessionGoingAway(
          TimeSpan.FromSeconds(seconds));
    }
  }

  /// <summary>
  /// A transcription of the audio sent in a live session.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct Transcription
  {
    /// <summary>
    /// The transcribed text.
    /// </summary>
    public readonly string Text { get; }

    private Transcription(string text)
    {
      Text = text;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static Transcription FromJson(Dictionary<string, object> jsonDict)
    {
      return new Transcription(jsonDict.ParseValue<string>("text"));
    }
  }

  /// <summary>
  /// An update of the session resumption state.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionResumptionUpdate : ILiveSessionMessage
  {
    /// <summary>
    /// The new handle that represents the state that can be resumed. Empty if
    /// `resumable` is false.
    /// </summary>
    public readonly string NewHandle { get; }

    /// <summary>
    /// Indicates if the session can be resumed at this point.
    /// </summary>
    public readonly bool? Resumable { get; }

    /// <summary>
    /// The index of the last client message that is included in the state
    /// represented by this update.
    /// </summary>
    public readonly int? LastConsumedClientMessageIndex { get; }

    private LiveSessionResumptionUpdate(string newHandle, bool? resumable, int? lastConsumedClientMessageIndex)
    {
      NewHandle = newHandle;
      Resumable = resumable;
      LastConsumedClientMessageIndex = lastConsumedClientMessageIndex;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionResumptionUpdate FromJson(Dictionary<string, object> jsonDict)
    {
      return new LiveSessionResumptionUpdate(
        jsonDict.ParseValue<string>("newHandle"),
        jsonDict.ParseNullableValue<bool>("resumable"),
        jsonDict.ParseNullableValue<int>("lastConsumedClientMessageIndex")
      );
    }
  }

  /// <summary>
  /// A server message indicating that voice activity was detected in the audio stream.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public readonly struct LiveSessionVoiceActivity : ILiveSessionMessage
  {
    /// <summary>
    /// The type of server-detected voice activity signal.
    /// </summary>
    public enum VoiceActivityType
    {
      /// <summary>
      /// Unspecified or unknown voice activity signal.
      /// </summary>
      Unspecified = 0,
      /// <summary>
      /// Start of user speech signal.
      /// </summary>
      ActivityStart = 1,
      /// <summary>
      /// End of user speech signal.
      /// </summary>
      ActivityEnd = 2,
    }

    /// <summary>
    /// Whether user speech started or stopped.
    /// </summary>
    public readonly VoiceActivityType Type { get; }

    /// <summary>
    /// The time the activity was detected relative to the start of the audio stream.
    /// </summary>
    public readonly TimeSpan? AudioOffset { get; }

    private LiveSessionVoiceActivity(VoiceActivityType type, TimeSpan? audioOffset)
    {
      Type = type;
      AudioOffset = audioOffset;
    }

    /// <summary>
    /// Intended for internal use only.
    /// This method is used for deserializing JSON responses and should not be called directly.
    /// </summary>
    internal static LiveSessionVoiceActivity FromJson(Dictionary<string, object> jsonDict)
    {
      return new LiveSessionVoiceActivity(
        ParseVoiceActivityType(jsonDict),
        jsonDict.TryParseValue("audioOffset", out string offsetStr)
            ? ParseProtoDuration(offsetStr)
            : null
      );
    }

    private static VoiceActivityType ParseVoiceActivityType(Dictionary<string, object> jsonDict)
    {
      if (!jsonDict.TryParseValue("type", out string typeStr, JsonParseOptions.None))
      {
        return VoiceActivityType.Unspecified;
      }

      switch (typeStr)
      {
        case "ACTIVITY_START":
          return VoiceActivityType.ActivityStart;
        case "ACTIVITY_END":
          return VoiceActivityType.ActivityEnd;
        case "TYPE_UNSPECIFIED":
          return VoiceActivityType.Unspecified;
        default:
          UnityEngine.Debug.LogWarning($"Ignoring unrecognized VoiceActivityType: {typeStr}");
          return VoiceActivityType.Unspecified;
      }
    }

    // Parses a protobuf JSON duration string (e.g., "2.520s") into a TimeSpan.
    // Returns null when the string is not a finite number of seconds ending in 's',
    // or when that value does not fit in a TimeSpan.
    internal static TimeSpan? ParseProtoDuration(string value)
    {
      string trimmed = value.Trim();
      if (!trimmed.EndsWith("s", StringComparison.Ordinal))
      {
        return null;
      }

      string numberPart = trimmed.Substring(0, trimmed.Length - 1);
      const NumberStyles numberStyles =
          NumberStyles.AllowLeadingSign |
          NumberStyles.AllowDecimalPoint |
          NumberStyles.AllowExponent;

      if (decimal.TryParse(numberPart, numberStyles, CultureInfo.InvariantCulture, out decimal decSeconds))
      {
        try
        {
          decimal ticks = Math.Round(decSeconds * TimeSpan.TicksPerSecond, MidpointRounding.AwayFromZero);
          if (ticks < TimeSpan.MinValue.Ticks || ticks > TimeSpan.MaxValue.Ticks)
          {
            return null;
          }
          return TimeSpan.FromTicks((long)ticks);
        }
        catch (OverflowException)
        {
          return null;
        }
      }

      if (double.TryParse(numberPart, numberStyles, CultureInfo.InvariantCulture, out double dblSeconds) &&
          !double.IsNaN(dblSeconds) && !double.IsInfinity(dblSeconds))
      {
        double ticks = dblSeconds * TimeSpan.TicksPerSecond;
        if (double.IsNaN(ticks) || double.IsInfinity(ticks) ||
            ticks < TimeSpan.MinValue.Ticks || ticks >= 9223372036854775808.0)
        {
          return null;
        }
        try
        {
          return TimeSpan.FromTicks(checked((long)Math.Round(ticks, MidpointRounding.AwayFromZero)));
        }
        catch (OverflowException)
        {
          return null;
        }
      }

      return null;
    }
  }

}
