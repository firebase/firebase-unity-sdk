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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Firebase.AI.Internal;
using Google.MiniJSON;

namespace Firebase.AI
{
  /// <summary>
  /// A live, generative AI model for real-time interaction.
  ///
  /// See the [Cloud
  /// documentation](https://cloud.google.com/vertex-ai/generative-ai/docs/model-reference/multimodal-live)
  /// for more details about the low-latency, two-way interactions that use text,
  /// audio, and video input, with audio and text output.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public class LiveGenerativeModel
  {
    private readonly FirebaseApp _firebaseApp;

    // Various setting fields provided by the user.
    private readonly FirebaseAI.Backend _backend;
    private readonly string _modelName;
    private readonly LiveGenerationConfig? _liveConfig;
    private readonly Tool[] _tools;
    private readonly ModelContent? _systemInstruction;
    private readonly RequestOptions? _requestOptions;
    private readonly bool _useLimitedUseAppCheckTokens;

    /// <summary>
    /// Intended for internal use only.
    /// Use `FirebaseAI.GetLiveModel` instead to ensure proper initialization and configuration of the `LiveGenerativeModel`.
    /// </summary>
    internal LiveGenerativeModel(FirebaseApp firebaseApp,
                                 FirebaseAI.Backend backend,
                                 string modelName,
                                 LiveGenerationConfig? liveConfig = null,
                                 Tool[] tools = null,
                                 ModelContent? systemInstruction = null,
                                 RequestOptions? requestOptions = null,
                                 bool useLimitedUseAppCheckTokens = false)
    {
      _firebaseApp = firebaseApp;
      _backend = backend;
      _modelName = modelName;
      _liveConfig = liveConfig;
      _tools = tools;
      _systemInstruction = systemInstruction;
      _requestOptions = requestOptions;
      _useLimitedUseAppCheckTokens = useLimitedUseAppCheckTokens;
    }

    private string GetURL()
    {
      if (_backend.Provider == FirebaseAI.Backend.InternalProvider.AgentPlatform)
      {
        return "wss://firebasevertexai.googleapis.com/ws" +
               "/google.firebase.vertexai.v1beta.LlmBidiService/BidiGenerateContent" +
               $"/locations/{_backend.Location}" +
               $"?key={_firebaseApp.Options.ApiKey}";
      }
      else if (_backend.Provider == FirebaseAI.Backend.InternalProvider.GoogleAI)
      {
        return "wss://firebasevertexai.googleapis.com/ws" +
               "/google.firebase.vertexai.v1beta.GenerativeService/BidiGenerateContent" +
               $"?key={_firebaseApp.Options.ApiKey}";
      }
      else
      {
        throw new NotSupportedException($"Missing support for backend: {_backend.Provider}");
      }
    }

    private string GetModelName()
    {
      if (_backend.Provider == FirebaseAI.Backend.InternalProvider.AgentPlatform)
      {
        return $"projects/{_firebaseApp.Options.ProjectId}/locations/{_backend.Location}" +
               $"/publishers/google/models/{_modelName}";
      }
      else if (_backend.Provider == FirebaseAI.Backend.InternalProvider.GoogleAI)
      {
        return $"projects/{_firebaseApp.Options.ProjectId}" +
               $"/models/{_modelName}";
      }
      else
      {
        throw new NotSupportedException($"Missing support for backend: {_backend.Provider}");
      }
    }

    // Create the initial WebSocket with the appropriate headers.
    // Note: Gemini Live uses bidirectional WebSockets. HttpHelpers.ConnectWebSocketAsync opens them
    // on the same native transport as REST and SSE calls (FirebaseHttpMessageHandler), or with
    // ClientWebSocket when the native transport is not available.
    private async Task<WebSocket> CreateClientWebSocketAsync(CancellationToken cancellationToken)
    {
      string endpoint = GetURL();

      // Set initial headers
      Dictionary<string, string> headers = new();
      string version = Firebase.Internal.FirebaseInterops.GetVersionInfoSdkVersion();
      headers["x-goog-api-client"] = $"gl-csharp/8.0 fire/{version}";
      if (Firebase.Internal.FirebaseInterops.GetIsDataCollectionDefaultEnabled(_firebaseApp))
      {
        headers["X-Firebase-AppId"] = _firebaseApp.Options.AppId;
        headers["X-Firebase-AppVersion"] = Firebase.Internal.FirebaseInterops.GetApplicationVersion();
      }
      // Add additional Firebase tokens to the header.
      await Firebase.Internal.FirebaseInterops.AddFirebaseTokensAsync(headers, _firebaseApp, limitedUseAppCheckTokens: _useLimitedUseAppCheckTokens);

      // Add a timeout to the initial connection, using the RequestOptions.
      using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      TimeSpan connectionTimeout = _requestOptions?.Timeout ?? RequestOptions.DefaultTimeout;
      connectionCts.CancelAfter(connectionTimeout);

      WebSocket clientWebSocket = await Firebase.Internal.HttpHelpers.ConnectWebSocketAsync(
          new Uri(endpoint), headers, null, connectionCts.Token);

      if (clientWebSocket.State != WebSocketState.Open)
      {
        throw new WebSocketException("ClientWebSocket failed to connect, can't create LiveSession.");
      }

      return clientWebSocket;
    }

    // Given an initialized WebSocket, handles the initial setup message.
    private async Task SendSetupMessageAsync(
        WebSocket clientWebSocket,
        SessionResumptionConfig sessionResumption,
        CancellationToken cancellationToken)
    {
      try
      {
        // Send the initial setup message
        Dictionary<string, object> setupDict = new()
        {
          { "model", GetModelName() }
        };
        if (_liveConfig != null)
        {
          setupDict["generationConfig"] = _liveConfig?.ToJson();

          // Input/Output Transcriptions are defined on the config, but need to be set here.
          setupDict.AddIfHasValue("inputAudioTranscription", _liveConfig?.InputAudioTranscription?.ToJson());
          setupDict.AddIfHasValue("outputAudioTranscription", _liveConfig?.OutputAudioTranscription?.ToJson());
          // Similarly for the Context Window Compression.
          setupDict.AddIfHasValue("contextWindowCompression", _liveConfig?.ContextWindowCompression?.ToJson());
          // And Realtime Input Config
          setupDict.AddIfHasValue("realtimeInputConfig", _liveConfig?.RealtimeInputConfig?.ToJson());
        }
        setupDict.AddIfHasValue("systemInstruction", _systemInstruction?.ToJson());
        if (_tools != null && _tools.Length > 0)
        {
          setupDict["tools"] = _tools.Select(t => t.ToJson()).ToList();
        }
        setupDict.AddIfHasValue("sessionResumption", sessionResumption?.ToJson());
        Dictionary<string, object> jsonDict = new()
        {
          { "setup", setupDict }
        };

        var serializedSetup = Json.Serialize(jsonDict);
#if FIREBASEAI_DEBUG_LOGGING
        UnityEngine.Debug.Log($"[LiveGenerativeModel] Sending setup message: {serializedSetup}");
#endif
        var byteArray = Encoding.UTF8.GetBytes(serializedSetup);
        await clientWebSocket.SendAsync(new ArraySegment<byte>(byteArray), WebSocketMessageType.Binary, true, cancellationToken);
      }
      catch (Exception)
      {
        if (clientWebSocket.State == WebSocketState.Open)
        {
          // Try to clean up the WebSocket, to avoid leaking connections.
          await clientWebSocket.CloseAsync(WebSocketCloseStatus.EndpointUnavailable,
              "Failed to send initial setup message.", CancellationToken.None);
        }
        throw;
      }
    }

    /// <summary>
    /// Establishes a connection to a live generation service.
    ///
    /// This function handles the WebSocket connection setup and returns an `LiveSession`
    /// object that can be used to communicate with the service.
    /// </summary>
    /// <param name="cancellationToken">The token that can be used to cancel the creation of the session.</param>
    /// <returns>The LiveSession, once it is established.</returns>
    public async Task<LiveSession> ConnectAsync(
        SessionResumptionConfig sessionResumption = null,
        CancellationToken cancellationToken = default)
    {
      async Task<WebSocket> getClientWebSocket(
          SessionResumptionConfig innerSessionResumption, CancellationToken innerCancellationToken)
      {
        WebSocket clientWebSocket = await CreateClientWebSocketAsync(innerCancellationToken);

        await SendSetupMessageAsync(clientWebSocket, innerSessionResumption, innerCancellationToken);

        return clientWebSocket;
      }

      var initialWebSocket = await getClientWebSocket(sessionResumption, cancellationToken);

      return new LiveSession(initialWebSocket, getClientWebSocket);
    }
  }

}
