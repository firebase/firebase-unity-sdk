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
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.MiniJSON;

namespace Firebase.AI
{
  using ClientWebSocketFactory = Func<SessionResumptionConfig, CancellationToken, Task<ClientWebSocket>>;

  /// <summary>
  /// Manages asynchronous communication with Gemini model over a WebSocket
  /// connection.
  ///
  /// > Warning: This API
  /// is in Public Preview, which means that the feature is not subject to any SLA
  /// or deprecation policy and could change in backwards-incompatible ways.
  /// </summary>
  public class LiveSession : IDisposable
  {
    private ClientWebSocket _clientWebSocket;
    // Used for session resumption
    private readonly ClientWebSocketFactory _clientWebSocketFactory;

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private bool _disposed = false;
    private readonly object _disposeLock = new();

    /// <summary>
    /// Intended for internal use only.
    /// Use `LiveGenerativeModel.ConnectAsync` instead to ensure proper initialization.
    /// </summary>
    internal LiveSession(ClientWebSocket clientWebSocket,
        ClientWebSocketFactory webSocketFactory)
    {
      if (clientWebSocket.State != WebSocketState.Open)
      {
        throw new InvalidOperationException(
          $"ClientWebSocket failed to connect, can't create LiveSession. Current state: {clientWebSocket.State}");
      }

      _clientWebSocket = clientWebSocket;
      _clientWebSocketFactory = webSocketFactory;
    }

    protected virtual void Dispose(bool disposing)
    {
      if (!disposing) return;

      lock (_disposeLock)
      {
        if (!_disposed)
        {
          if (_clientWebSocket.State == WebSocketState.Open)
          {
            _clientWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "LiveSession disposed", CancellationToken.None);
          }
          _clientWebSocket.Dispose();
          _sendLock.Dispose();

          _disposed = true;
        }
      }
    }

    public void Dispose()
    {
      Dispose(true);
      GC.SuppressFinalize(this);
    }

    ~LiveSession()
    {
      Dispose(false);
    }

    private async Task InternalSendBytesAsync(
        ArraySegment<byte> bytes,
        CancellationToken cancellationToken)
    {
      // WebSockets should only have a single Send active at once, so lock around it.
      await _sendLock.WaitAsync(cancellationToken);
      try
      {
        cancellationToken.ThrowIfCancellationRequested();

        if (_clientWebSocket.State != WebSocketState.Open)
        {
          throw new InvalidOperationException("WebSocket is not open, cannot send message.");
        }

        await _clientWebSocket.SendAsync(bytes,
            WebSocketMessageType.Binary, true,
            cancellationToken);
      }
      finally
      {
        _sendLock.Release();
      }
    }

    /// <summary>
    /// Sends a single piece of content to the server.
    /// </summary>
    /// <param name="content">The content to send.</param>
    /// <param name="turnComplete">Indicates to the server that the client's turn is complete.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    public async Task SendAsync(
        ModelContent? content = null,
        bool turnComplete = false,
        CancellationToken cancellationToken = default)
    {
      // If the content has FunctionResponseParts, we handle those separately.
      if (content.HasValue)
      {
        var functionParts = content?.Parts.OfType<ModelContent.FunctionResponsePart>().ToList();
        if (functionParts.Count > 0)
        {
          Dictionary<string, object> toolResponse = new() {
            { "toolResponse", new Dictionary<string, object>() {
              { "functionResponses", functionParts.Select(frPart => (frPart as ModelContent.Part).ToJson()["functionResponse"]).ToList() }
            }}
          };
          var toolResponseBytes = Encoding.UTF8.GetBytes(Json.Serialize(toolResponse));

          await InternalSendBytesAsync(new ArraySegment<byte>(toolResponseBytes), cancellationToken);
          if (functionParts.Count < content?.Parts.Count)
          {
            // There are other parts to send, so send them with the other method.
            content = new ModelContent(role: content?.Role,
                parts: content?.Parts.Where(p => p is not ModelContent.FunctionResponsePart));
          }
          else
          {
            return;
          }
        }
      }

      // Prepare the message payload
      Dictionary<string, object> contentDict = new() {
        { "turnComplete", turnComplete }
      };
      if (content.HasValue)
      {
        contentDict["turns"] = new List<object>(new[] { content?.ToJson() });
      }
      Dictionary<string, object> jsonDict = new() {
        { "clientContent", contentDict }
      };
      var byteArray = Encoding.UTF8.GetBytes(Json.Serialize(jsonDict));

      await InternalSendBytesAsync(new ArraySegment<byte>(byteArray), cancellationToken);
    }

    /// <summary>
    /// Sends text data to the server in realtime.
    ///
    /// Check https://ai.google.dev/api/live#bidigeneratecontentrealtimeinput for
    /// details about the realtime input usage.
    /// </summary>
    /// <param name="text">The text data to send.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    public async Task SendTextRealtimeAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
      if (string.IsNullOrEmpty(text)) return;

      await InternalSendRealtimeInputAsync("text", text, cancellationToken);
    }

    /// <summary>
    /// Sends audio data to the server in realtime.
    ///
    /// Check https://ai.google.dev/api/live#bidigeneratecontentrealtimeinput for
    /// details about the realtime input usage.
    /// </summary>
    /// <param name="audio">The audio data to send.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    public async Task SendAudioRealtimeAsync(
        ModelContent.InlineDataPart audio,
        CancellationToken cancellationToken = default)
    {
      await InternalSendRealtimeInputAsync("audio",
          (audio as ModelContent.Part).ToJson()["inlineData"], cancellationToken);
    }

    /// <summary>
    /// Sends video data to the server in realtime.
    ///
    /// Check https://ai.google.dev/api/live#bidigeneratecontentrealtimeinput for
    /// details about the realtime input usage.
    /// </summary>
    /// <param name="video">The video data to send.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    public async Task SendVideoRealtimeAsync(
        ModelContent.InlineDataPart video,
        CancellationToken cancellationToken = default)
    {
      await InternalSendRealtimeInputAsync("video",
          (video as ModelContent.Part).ToJson()["inlineData"], cancellationToken);
    }


    private static readonly Dictionary<string, object> EmptyRealtimeData = new();

    /// <summary>
    /// Manually marks the start of user activity, using the realtime API.
    ///
    /// The start of user activity is effectively the start of a user's turn, but depending on the configuration defined
    /// in <see cref="RealtimeInputConfig"/>, it may not be interpreted as an interruption. An example of
    /// the start of user activity could be the user speaking (not silence).
    ///
    /// Should be followed with a call to <see cref="SendStopActivityRealtimeAsync(CancellationToken)"/>; after all the data
    /// has been sent for the user's turn.
    ///
    /// Only required when automatic activity detection is disabled via `ActivityDetectionConfig.Disabled()`.
    /// </summary>
    public async Task SendStartActivityRealtimeAsync(
        CancellationToken cancellationToken = default)
    {
      await InternalSendRealtimeInputAsync("activityStart", EmptyRealtimeData, cancellationToken);
    }

    /// <summary>
    /// Manually marks the end of user activity, using the realtime API.
    ///
    /// The end of user activity is effectively the end of a user's turn, and signals that the model can start
    /// sending responses.
    ///
    /// Should follow after a previous call to <see cref="SendStartActivityRealtimeAsync(CancellationToken)"/>.
    ///
    /// Only required when automatic activity detection is disabled via `ActivityDetectionConfig.Disabled()`.
    /// </summary>
    public async Task SendStopActivityRealtimeAsync(
        CancellationToken cancellationToken = default)
    {
      await InternalSendRealtimeInputAsync("activityEnd", EmptyRealtimeData, cancellationToken);
    }

    private async Task InternalSendRealtimeInputAsync(
        string key, object data, CancellationToken cancellationToken)
    {
      // Prepare the message payload.
      Dictionary<string, object> jsonDict = new() {
        {
          "realtimeInput", new Dictionary<string, object>() {
            {
              key, data
            }
          }
        }
      };
      var byteArray = Encoding.UTF8.GetBytes(Json.Serialize(jsonDict));

      await InternalSendBytesAsync(new ArraySegment<byte>(byteArray), cancellationToken);
    }

    private static byte[] ConvertTo16BitPCM(float[] samples)
    {
      short[] shortBuffer = new short[samples.Length];
      byte[] pcmBytes = new byte[samples.Length * 2];

      for (int i = 0; i < samples.Length; i++)
      {
        float sample = samples[i] * 32767.0f;
        sample = Math.Clamp(sample, -32768.0f, 32767.0f);
        shortBuffer[i] = (short)sample;
      }

      // Efficiently copy short array to byte array (respects system endianness - usually little)
      Buffer.BlockCopy(shortBuffer, 0, pcmBytes, 0, pcmBytes.Length);

      return pcmBytes;
    }

    /// <summary>
    /// Convenience function for sending audio data in a float[] to the server.
    /// </summary>
    /// <param name="audioData">The audio data to send. Expected format: 16 bit PCM audio at 16kHz little-endian.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    public Task SendAudioAsync(float[] audioData, CancellationToken cancellationToken = default)
    {
      ModelContent.InlineDataPart inlineDataPart = new("audio/pcm", ConvertTo16BitPCM(audioData));
      return SendAudioRealtimeAsync(inlineDataPart, cancellationToken);
    }

    /// <summary>
    /// Receives a stream of responses from the server. Having multiple of these ongoing will result
    /// in unexpected behavior.
    /// Ends the current stream upon receiving a <see cref="LiveSessionContent"/> with
    /// <see cref="LiveSessionContent.TurnComplete"/> set to `true` (without closing the underlying
    /// WebSocket connection), unless <see cref="LiveSessionContent.InteractionStatus"/> is
    /// <see cref="InteractionStatus.InProgress"/>. When an intermediate
    /// <see cref="LiveSessionContent.TurnComplete"/> arrives with
    /// <see cref="InteractionStatus.InProgress"/> (for example, while background reasoning or
    /// asynchronous tool execution continues), the frame is yielded and the stream continues
    /// receiving until a <see cref="LiveSessionContent.TurnComplete"/> is received whose
    /// <see cref="LiveSessionContent.InteractionStatus"/> is not
    /// <see cref="InteractionStatus.InProgress"/> (such as <see cref="InteractionStatus.Idle"/> or
    /// `null`).
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A stream of `LiveContentResponse`s from the backend.</returns>
    public async IAsyncEnumerable<LiveSessionResponse> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
      if (_clientWebSocket.State != WebSocketState.Open)
      {
        throw new InvalidOperationException("WebSocket is not open. Cannot start receiving.");
      }

      StringBuilder messageBuilder = new();
      byte[] receiveBuffer = new byte[4096];
      Memory<byte> buffer = new(receiveBuffer);
      while (!cancellationToken.IsCancellationRequested)
      {
        // Because of resumption, the clientWebSocket could potentially change, so work around that.
        ClientWebSocket currentWebSocket;

        currentWebSocket = Volatile.Read(ref _clientWebSocket);

        ValueWebSocketReceiveResult result;
        try
        {
          result = await currentWebSocket.ReceiveAsync(buffer, cancellationToken);
        }
        catch (Exception) when (currentWebSocket != _clientWebSocket && !cancellationToken.IsCancellationRequested)
        {
          // The previous socket was closed because of session resumption, so reset the loop.
          continue;
        }

        if (result.MessageType == WebSocketMessageType.Close)
        {
          // Close initiated by the server
          if (currentWebSocket != _clientWebSocket && !cancellationToken.IsCancellationRequested)
          {
            // The previous socket was closed because of session resumption, so reset the loop.
            continue;
          }

#if FIREBASEAI_DEBUG_LOGGING
          if (currentWebSocket.CloseStatus == WebSocketCloseStatus.NormalClosure)
          {
            UnityEngine.Debug.Log(
                $"WebSocket closed normally. Description: {currentWebSocket.CloseStatusDescription}");
          }
          else
          {
            UnityEngine.Debug.LogWarning(
                $"WebSocket closed abnormally. Status: {currentWebSocket.CloseStatus}, " +
                $"Description: {currentWebSocket.CloseStatusDescription}");
          }
#endif
          break;
        }
        else if (result.MessageType == WebSocketMessageType.Text)
        {
          // We shouldn't get a Text response from the backend
          throw new NotSupportedException("Text responses from the backend are not supported.");
        }
        else if (result.MessageType == WebSocketMessageType.Binary)
        {
          messageBuilder.Append(Encoding.UTF8.GetString(receiveBuffer, 0, result.Count));

          if (result.EndOfMessage)
          {
            string rawMessage = messageBuilder.ToString();
            // Reset for the next message.
            messageBuilder.Clear();

            bool turnCompleted = false;
            foreach (LiveSessionResponse response in LiveSessionResponse.FromJsonFrames(rawMessage))
            {
              yield return response;

              // End the current receive stream on TurnComplete unless the interaction is still in progress.
              if (response.Message is LiveSessionContent serverContent &&
                  serverContent.ShouldEndReceiveStream)
              {
                turnCompleted = true;
                break;
              }
            }

            if (turnCompleted)
            {
              break;
            }
          }
        }
      }
      // Check cancellation again, in case that is why it is finished.
      cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Resumes an existing live session with the server.
    ///
    /// This closes the current WebSocket connection and establishes a new one using
    /// the same configuration as the original session.
    /// </summary>
    /// <param name="sessionResumption">The configuration for session resumption.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    public async Task ResumeSessionAsync(SessionResumptionConfig sessionResumption = null, CancellationToken cancellationToken = default)
    {
      if (_clientWebSocketFactory == null)
      {
        throw new InvalidOperationException("ResumeSession is not supported on this instance.");
      }

      ClientWebSocket newSession = await _clientWebSocketFactory(sessionResumption, cancellationToken);
      ClientWebSocket oldSession = Volatile.Read(ref _clientWebSocket);
      Volatile.Write(ref _clientWebSocket, newSession);

      try
      {
        if (oldSession.State == WebSocketState.Open)
        {
          await oldSession.CloseAsync(WebSocketCloseStatus.NormalClosure, "Session resumed", CancellationToken.None);
        }
      }
      catch (Exception)
      {
        // Ignore errors when closing the old socket.
      }
      finally
      {
        oldSession.Dispose();
      }
    }

    /// <summary>
    /// Close the `LiveSession`.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
      return _clientWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure,
          "LiveSession CloseAsync called.", cancellationToken);
    }
  }

}
