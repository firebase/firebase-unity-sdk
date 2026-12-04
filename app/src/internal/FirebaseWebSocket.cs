/*
 * Copyright 2026 Google LLC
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
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Firebase.Internal {
  /// <summary>
  /// <see cref="WebSocket" /> over the native WebSocket transport of <c>firebase-cpp-sdk</c>'s
  /// <c>firebase_http_transport</c>, with the semantics callers of
  /// <see cref="ClientWebSocket" /> rely on. Created connected by
  /// <see cref="HttpHelpers.ConnectWebSocketAsync" />.
  ///
  /// <para>
  /// Native WebSocket handles share the id space and the event queue of HTTP operations, so the
  /// socket registers with <see cref="FirebaseHttpMessageHandler" />'s event pump and never
  /// polls: every wait is released by a native event, a cancellation, or the socket being
  /// aborted.
  /// </para>
  /// </summary>
  internal sealed class FirebaseWebSocket : WebSocket, FirebaseHttpMessageHandler.INativeEventTarget {
    private const int EventOpen = 4;
    private const int EventReceive = 5;
    private const int EventSendSpace = 6;

    private const int NativeMessageText = 1;
    private const int NativeMessageBinary = 2;

    // WebSocketTryReceiveInternal results below zero, and the flags of the others.
    private const long ReceiveNothingBuffered = -2;
    private const long ReceiveClosed = -3;
    private const int ReceiveFlagEndOfMessage = 1;
    private const int ReceiveFlagBinary = 2;

    // WebSocketGetStateInternal values this class reads.
    private const int NativeStateOpen = 1;
    private const int NativeStateAborted = 5;

    // A close frame is a control frame: 125 payload bytes, two of them the status code.
    private const int MaxCloseReasonBytes = 123;

    private readonly object _handleLock = new object();
    private readonly FirebaseHttpMessageHandler.OperationSlot _slot;
    private readonly FirebaseHttpMessageHandler.AsyncSignal _openSignal =
        new FirebaseHttpMessageHandler.AsyncSignal();
    private readonly FirebaseHttpMessageHandler.AsyncSignal _sendSignal =
        new FirebaseHttpMessageHandler.AsyncSignal();
    private readonly FirebaseHttpMessageHandler.AsyncSignal _receiveSignal =
        new FirebaseHttpMessageHandler.AsyncSignal();

    private long _handle;
    // While a caller awaits a native event the slot roots this socket (see OperationSlot), so a
    // receive loop nobody else references is not collected in the middle of a wait.
    private int _waiterPinCount;
    private int _sending;
    private int _receiving;

    // What this side has done or observed. State is derived from these, as ClientWebSocket
    // derives it from the frames it has sent and delivered.
    private volatile bool _closeSent;
    private volatile bool _closeReceived;
    private volatile bool _aborted;
    private volatile bool _disposed;
    private WebSocketCloseStatus? _closeStatus;
    private string _closeStatusDescription;
    private string _subProtocol;

    private FirebaseWebSocket(long handle) {
      _handle = handle;
      _slot = new FirebaseHttpMessageHandler.OperationSlot(this);
      if (handle != 0) {
        FirebaseHttpMessageHandler.RegisterEventTarget(handle, _slot);
      }
    }

    ~FirebaseWebSocket() {
      Release(cancel: true);
    }

    /// <summary>
    /// Opens a WebSocket to <paramref name="uri" /> (<c>ws</c> or <c>wss</c>) on the native
    /// transport and returns it once the opening handshake has completed.
    /// </summary>
    internal static async Task<FirebaseWebSocket> ConnectAsync(
        Uri uri,
        IEnumerable<KeyValuePair<string, string>> headers,
        IEnumerable<string> subProtocols,
        CancellationToken cancellationToken) {
      if (uri == null) {
        throw new ArgumentNullException(nameof(uri));
      }
      bool secure = uri.IsAbsoluteUri &&
          string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
      if (!secure && !(uri.IsAbsoluteUri &&
                       string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase))) {
        throw new ArgumentException("Only 'ws' and 'wss' URI schemes are supported.", nameof(uri));
      }
      cancellationToken.ThrowIfCancellationRequested();

      // Proxy settings are keyed by the http and https schemes.
      var proxyLookup = new UriBuilder(uri) {
        Scheme = secure ? Uri.UriSchemeHttps : Uri.UriSchemeHttp
      };
      if (uri.IsDefaultPort) {
        proxyLookup.Port = -1;
      }

      var socket = new FirebaseWebSocket(AppUtil.WebSocketCreateInternal(
          uri.AbsoluteUri,
          PackHeaders(headers),
          subProtocols == null ? string.Empty : string.Join(",", subProtocols),
          FirebaseHttpMessageHandler.ResolveProxyUrl(proxyLookup.Uri)));
      try {
        await socket.OpenAsync(cancellationToken).ConfigureAwait(false);
        return socket;
      } catch (Exception) {
        socket.Abort();
        throw;
      }
    }

    public override WebSocketState State {
      get {
        if (_closeSent && _closeReceived) {
          return WebSocketState.Closed;
        }
        if (_aborted) {
          return WebSocketState.Aborted;
        }
        if (_disposed) {
          return WebSocketState.Closed;
        }
        if (_closeReceived) {
          return WebSocketState.CloseReceived;
        }
        if (_closeSent) {
          return WebSocketState.CloseSent;
        }
        // A close frame from the peer shows only once a receive has delivered it; a transport
        // failure shows at once.
        return GetNativeState() == NativeStateAborted ? WebSocketState.Aborted : WebSocketState.Open;
      }
    }

    public override WebSocketCloseStatus? CloseStatus => _closeStatus;

    public override string CloseStatusDescription => _closeStatusDescription;

    public override string SubProtocol => _subProtocol;

    public override async Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken) {
      if (messageType != WebSocketMessageType.Text && messageType != WebSocketMessageType.Binary) {
        throw new ArgumentException(
            "Only Text and Binary messages can be sent; use CloseOutputAsync to send a close.",
            nameof(messageType));
      }
      ThrowIfNotInState(WebSocketState.Open, WebSocketState.CloseReceived);
      cancellationToken.ThrowIfCancellationRequested();
      if (Interlocked.CompareExchange(ref _sending, 1, 0) != 0) {
        throw new InvalidOperationException(
            "There is already one outstanding SendAsync call for this WebSocket.");
      }
      PinWaiter();
      try {
        int nativeType = messageType == WebSocketMessageType.Text
            ? NativeMessageText
            : NativeMessageBinary;
        while (true) {
          Task spaceAvailable = _sendSignal.PrepareWait();
          int result = TrySend(nativeType, buffer, endOfMessage);
          if (result > 0) {
            return;
          }
          if (result < 0) {
            throw CreateSendFailureException(cancellationToken);
          }
          await WaitAsync(spaceAvailable, cancellationToken).ConfigureAwait(false);
        }
      } finally {
        UnpinWaiter();
        Volatile.Write(ref _sending, 0);
      }
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer,
        CancellationToken cancellationToken) {
      ThrowIfNotInState(WebSocketState.Open, WebSocketState.CloseSent);
      cancellationToken.ThrowIfCancellationRequested();
      if (Interlocked.CompareExchange(ref _receiving, 1, 0) != 0) {
        throw new InvalidOperationException(
            "There is already one outstanding ReceiveAsync call for this WebSocket.");
      }
      PinWaiter();
      try {
        while (true) {
          Task dataAvailable = _receiveSignal.PrepareWait();
          long result = TryReceive(buffer);
          if (result >= 0) {
            int flags = (int)(result & 0xFF);
            return new WebSocketReceiveResult(
                (int)(result >> 8),
                (flags & ReceiveFlagBinary) != 0
                    ? WebSocketMessageType.Binary
                    : WebSocketMessageType.Text,
                (flags & ReceiveFlagEndOfMessage) != 0);
          }
          if (result == ReceiveClosed) {
            return new WebSocketReceiveResult(
                0, WebSocketMessageType.Close, true, _closeStatus, _closeStatusDescription);
          }
          if (result != ReceiveNothingBuffered) {
            throw CreateFailureException(
                WebSocketError.ConnectionClosedPrematurely, cancellationToken);
          }
          await WaitAsync(dataAvailable, cancellationToken).ConfigureAwait(false);
        }
      } finally {
        UnpinWaiter();
        Volatile.Write(ref _receiving, 0);
        // A CloseAsync that waited behind this receive takes over reading.
        _receiveSignal.Signal();
      }
    }

    public override async Task CloseAsync(
        WebSocketCloseStatus closeStatus,
        string statusDescription,
        CancellationToken cancellationToken) {
      ThrowIfNotInState(
          WebSocketState.Open, WebSocketState.CloseReceived, WebSocketState.CloseSent);
      cancellationToken.ThrowIfCancellationRequested();
      SendClose(closeStatus, statusDescription);

      PinWaiter();
      try {
        // Like ClientWebSocket, read and discard until the peer's close arrives. If a ReceiveAsync
        // is outstanding it delivers the close to its caller instead.
        byte[] discard = null;
        while (!_closeReceived) {
          Task dataAvailable = _receiveSignal.PrepareWait();
          if (Interlocked.CompareExchange(ref _receiving, 1, 0) == 0) {
            long result;
            try {
              discard = discard ?? new byte[4096];
              result = TryReceive(new ArraySegment<byte>(discard));
            } finally {
              Volatile.Write(ref _receiving, 0);
            }
            if (result >= 0 || result == ReceiveClosed) {
              continue;
            }
            if (result != ReceiveNothingBuffered) {
              if (_disposed) {
                // Disposed while closing: there is nothing left to wait for.
                return;
              }
              throw CreateFailureException(
                  WebSocketError.ConnectionClosedPrematurely, cancellationToken);
            }
          }
          await WaitAsync(dataAvailable, cancellationToken).ConfigureAwait(false);
        }
      } finally {
        UnpinWaiter();
      }
    }

    public override Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus,
        string statusDescription,
        CancellationToken cancellationToken) {
      ThrowIfNotInState(
          WebSocketState.Open, WebSocketState.CloseReceived, WebSocketState.CloseSent);
      cancellationToken.ThrowIfCancellationRequested();
      SendClose(closeStatus, statusDescription);
      return Task.CompletedTask;
    }

    public override void Abort() {
      // Aborting a socket whose closing handshake completed leaves it Closed.
      _aborted = true;
      Release(cancel: true);
    }

    public override void Dispose() {
      _disposed = true;
      // No cancel: a close this side already queued is left to the transport to deliver.
      Release(cancel: false);
    }

    bool FirebaseHttpMessageHandler.INativeEventTarget.IsLive {
      get {
        lock (_handleLock) {
          return _handle != 0;
        }
      }
    }

    void FirebaseHttpMessageHandler.INativeEventTarget.OnNativeEvent(int kind) {
      switch (kind) {
        case EventOpen:
          _openSignal.Signal();
          break;
        case EventReceive:
          _receiveSignal.Signal();
          break;
        case EventSendSpace:
          _sendSignal.Signal();
          break;
        default:
          SignalAll();
          break;
      }
    }

    // Domain unload.
    void FirebaseHttpMessageHandler.INativeEventTarget.AbortAndRelease() {
      Abort();
    }

    private async Task OpenAsync(CancellationToken cancellationToken) {
      PinWaiter();
      try {
        lock (_handleLock) {
          if (_handle != 0) {
            AppUtil.WebSocketConnectInternal(_handle);
          }
        }
        while (true) {
          Task opened = _openSignal.PrepareWait();
          int result;
          lock (_handleLock) {
            result = _handle == 0 ? -1 : AppUtil.WebSocketPollOpenInternal(_handle);
            if (result > 0) {
              string subProtocol = AppUtil.WebSocketGetSubprotocolInternal(_handle);
              _subProtocol = string.IsNullOrEmpty(subProtocol) ? null : subProtocol;
            }
          }
          if (result > 0) {
            return;
          }
          if (result < 0) {
            throw CreateFailureException(WebSocketError.Faulted, cancellationToken);
          }
          await WaitAsync(opened, cancellationToken).ConfigureAwait(false);
        }
      } finally {
        UnpinWaiter();
      }
    }

    // Waits for a native event. A cancellation aborts the socket, as it does for ClientWebSocket.
    private async Task WaitAsync(Task signal, CancellationToken cancellationToken) {
      if (!cancellationToken.CanBeCanceled) {
        await signal.ConfigureAwait(false);
        return;
      }
      var cancelTcs = new TaskCompletionSource<bool>(
          TaskCreationOptions.RunContinuationsAsynchronously);
      using (cancellationToken.Register(
          s => ((TaskCompletionSource<bool>)s).TrySetResult(true), cancelTcs)) {
        await Task.WhenAny(signal, cancelTcs.Task).ConfigureAwait(false);
      }
      if (cancellationToken.IsCancellationRequested) {
        Abort();
        throw new OperationCanceledException(cancellationToken);
      }
    }

    private int TrySend(int nativeType, ArraySegment<byte> buffer, bool endOfMessage) {
      byte[] array = buffer.Array;
      int offset = buffer.Offset;
      if (buffer.Count == 0) {
        // An empty fragment still needs an address to pass.
        array = new byte[1];
        offset = 0;
      }
      lock (_handleLock) {
        if (_handle == 0) {
          return -1;
        }
        GCHandle pin = GCHandle.Alloc(array, GCHandleType.Pinned);
        try {
          IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
          return AppUtil.WebSocketTrySendInternal(
              _handle, nativeType, ptr, buffer.Count, endOfMessage);
        } finally {
          pin.Free();
        }
      }
    }

    // Also records the peer's close when the transport reports the connection closed.
    private long TryReceive(ArraySegment<byte> buffer) {
      byte[] array = buffer.Array;
      int offset = buffer.Offset;
      if (buffer.Count == 0) {
        array = new byte[1];
        offset = 0;
      }
      lock (_handleLock) {
        if (_handle == 0) {
          return -1;
        }
        long result;
        GCHandle pin = GCHandle.Alloc(array, GCHandleType.Pinned);
        try {
          IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
          result = AppUtil.WebSocketTryReceiveInternal(_handle, ptr, buffer.Count);
        } finally {
          pin.Free();
        }
        if (result == ReceiveClosed && !_closeReceived) {
          int code = AppUtil.WebSocketGetCloseCodeInternal(_handle);
          _closeStatus = code == 0 ? WebSocketCloseStatus.Empty : (WebSocketCloseStatus)code;
          _closeStatusDescription = AppUtil.WebSocketGetCloseReasonInternal(_handle) ?? string.Empty;
          _closeReceived = true;
        }
        return result;
      }
    }

    private void SendClose(WebSocketCloseStatus closeStatus, string statusDescription) {
      string reason = statusDescription ?? string.Empty;
      if (Encoding.UTF8.GetByteCount(reason) > MaxCloseReasonBytes) {
        throw new ArgumentException(
            $"The close status description is longer than {MaxCloseReasonBytes} UTF-8 bytes.",
            nameof(statusDescription));
      }
      lock (_handleLock) {
        if (_handle != 0) {
          AppUtil.WebSocketCloseInternal(_handle, (int)closeStatus, reason);
        }
      }
      _closeSent = true;
    }

    private int GetNativeState() {
      lock (_handleLock) {
        return _handle == 0 ? NativeStateAborted : AppUtil.WebSocketGetStateInternal(_handle);
      }
    }

    private void ThrowIfNotInState(params WebSocketState[] validStates) {
      if (_disposed) {
        throw new ObjectDisposedException(nameof(FirebaseWebSocket));
      }
      WebSocketState state = State;
      if (Array.IndexOf(validStates, state) < 0) {
        throw new WebSocketException(
            WebSocketError.InvalidState,
            $"The WebSocket is in an invalid state ('{state}') for this operation.");
      }
    }

    // For a failure result from the transport: the socket is unusable from here on.
    private Exception CreateFailureException(
        WebSocketError error,
        CancellationToken cancellationToken) {
      string message;
      int errorClass;
      lock (_handleLock) {
        if (_handle == 0) {
          if (_disposed) {
            return new ObjectDisposedException(nameof(FirebaseWebSocket));
          }
          return new WebSocketException(WebSocketError.InvalidState, "The WebSocket was aborted.");
        }
        message = AppUtil.WebSocketGetErrorInternal(_handle);
        errorClass = AppUtil.WebSocketGetErrorClassInternal(_handle);
      }
      Abort();
      Exception transportException = FirebaseHttpMessageHandler.CreateTransportException(
          errorClass,
          string.IsNullOrEmpty(message) ? "The WebSocket connection failed." : message,
          cancellationToken);
      return new WebSocketException(error, transportException.Message, transportException);
    }

    private Exception CreateSendFailureException(CancellationToken cancellationToken) {
      int nativeState = GetNativeState();
      if (nativeState == NativeStateOpen) {
        // The connection is intact: the transport refused this message only, which it does when
        // a message grows past its size limit.
        return new WebSocketException(
            WebSocketError.Faulted,
            "The WebSocket transport refused the message; it is larger than the transport allows.");
      }
      if (nativeState != NativeStateAborted) {
        // Closing or closed cleanly (the peer's close may not have been received here yet).
        return new WebSocketException(
            WebSocketError.InvalidState, "The WebSocket is closing or closed; cannot send.");
      }
      return CreateFailureException(
          WebSocketError.ConnectionClosedPrematurely, cancellationToken);
    }

    private static string PackHeaders(IEnumerable<KeyValuePair<string, string>> headers) {
      if (headers == null) {
        return string.Empty;
      }
      var sb = new StringBuilder(256);
      foreach (KeyValuePair<string, string> header in headers) {
        string name = FirebaseHttpMessageHandler.SanitizeHeaderToken(header.Key);
        if (string.IsNullOrEmpty(name)) {
          continue;
        }
        sb.Append(name).Append('\t')
            .Append(FirebaseHttpMessageHandler.SanitizeHeaderToken(header.Value)).Append('\n');
      }
      return sb.ToString();
    }

    private void PinWaiter() {
      lock (_handleLock) {
        if (_handle == 0) {
          return;
        }
        if (++_waiterPinCount == 1) {
          Volatile.Write(ref _slot.StrongPin, this);
        }
      }
    }

    private void UnpinWaiter() {
      lock (_handleLock) {
        if (_waiterPinCount > 0 && --_waiterPinCount == 0) {
          Volatile.Write(ref _slot.StrongPin, null);
        }
      }
    }

    private void SignalAll() {
      _openSignal.Signal();
      _sendSignal.Signal();
      _receiveSignal.Signal();
    }

    // Releases the native socket and completes every pending wait; each waiter then finds the
    // handle gone and fails.
    private void Release(bool cancel) {
      long handle;
      lock (_handleLock) {
        handle = _handle;
        _handle = 0;
        _waiterPinCount = 0;
        Volatile.Write(ref _slot.StrongPin, null);
      }
      if (handle != 0) {
        FirebaseHttpMessageHandler.UnregisterEventTarget(handle);
        try {
          if (cancel) {
            AppUtil.WebSocketCancelInternal(handle);
          }
          AppUtil.WebSocketDestroyInternal(handle);
        } catch (Exception) {
        }
        GC.SuppressFinalize(this);
      }
      SignalAll();
    }
  }
}
