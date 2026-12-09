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
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Firebase.Platform;

namespace Firebase.Internal {
  /// <summary>
  /// Optional internal contract implemented by request <see cref="HttpContent" /> that follows
  /// its own upload. When the native transport sends the request,
  /// <see cref="FirebaseHttpMessageHandler" /> reports how many body bytes it has handed to the
  /// network. The managed fallback handler never calls it: there the content has only its own
  /// writes to go by.
  /// </summary>
  internal interface INativeUploadProgress {
    /// <summary>
    /// Called with the total number of body bytes handed to the network so far: about four
    /// times a second while that number grows, and once more when the response headers arrive.
    /// When the body is streamed from the content, a first call with 0 is made before the
    /// content is asked for any bytes.
    /// </summary>
    void OnNativeBytesSent(long bytesSent);
  }

  /// <summary>
  /// Optional internal contract implemented by file-backed <see cref="HttpContent" /> so
  /// <see cref="FirebaseHttpMessageHandler" /> can stream a local file directly in the native
  /// transport (<c>NSURLSession uploadTaskWithRequest:fromFile:</c> on Apple, native file reads on
  /// <c>libcurl</c>) without copying through managed memory. When the managed fallback handler is
  /// active, or the native backend rejects the file range, the content serializes normally.
  /// </summary>
  internal interface INativeFileUploadContent : INativeUploadProgress {
    string FilePath { get; }
    long Offset { get; }
    long Length { get; }
  }

  /// <summary>
  /// Optional internal contract implemented by <see cref="FirebaseHttpMessageHandler" />'s
  /// response stream so buffered download loops (<c>GetFileAsync</c>) can drain chunks across one
  /// async state machine and one cancellation registration without per-chunk <c>Task&lt;int&gt;</c>
  /// allocations. A pump that ends with an exception, including one thrown by
  /// <c>onBytesRead</c>, aborts the response.
  /// </summary>
  internal interface INativeReadableStream {
    Task PumpAsync(
        byte[] buffer,
        int offset,
        int count,
        Action<int> onBytesRead,
        CancellationToken cancellationToken);
  }
  /// <summary>
  /// Shared <see cref="HttpMessageHandler" /> for pure-C# Firebase Unity libraries (Storage,
  /// Functions, and Firebase AI Logic) backed by <c>firebase-cpp-sdk</c>'s cross-platform native
  /// HTTP transport (<c>firebase_http_transport</c>, linked into <c>FirebaseCppApp</c>:
  /// <c>libcurl</c> on Desktop and Android, <c>NSURLSession</c> on iOS/tvOS) with zero
  /// <c>UnityEngine.Networking</c> dependency.
  ///
  /// <para>
  /// Why we use platform-native HTTP instead of managed <see cref="HttpClientHandler" /> or
  /// <c>UnityEngine.Networking</c>:
  /// <list type="bullet">
  ///   <item>
  ///     On Unity 2022.3 through Unity 6.x (legacy Mono and IL2CPP BCL), managed
  ///     <see cref="HttpClientHandler" /> routes TLS through <c>Mono.Unity.UnityTlsStream</c>
  ///     (mbedTLS with ~16 KB record framing), which caps single-stream download throughput around
  ///     ~10-12 MiB/s regardless of link speed.
  ///   </item>
  ///   <item>
  ///     We intentionally avoid <c>UnityEngine.Networking</c> (<c>UnityWebRequest</c> and
  ///     <c>UnityHttpMessageHandler</c>) to keep the C# transport Unity-free, avoid main-thread
  ///     dispatch hops, and preserve true upload/download streaming backpressure and immediate SSE
  ///     chunk delivery (for Storage <c>GetStreamAsync()</c>, Functions <c>StreamAsync()</c>, and
  ///     Firebase AI <c>GenerateContentStreamAsync()</c>). In addition,
  ///     <c>UnityHttpMessageHandler</c> does not exist on supported LTS releases (2022.3 / 6000.0 /
  ///     6000.3), and on Unity 6000.6.2f1 its internal <c>UploadHandlerStream</c> silently
  ///     truncates uploads of 256 KiB or more.
  ///   </item>
  /// </list>
  /// Routing <see cref="HttpClient" /> through <c>firebase-cpp-sdk</c>'s platform-native stacks
  /// restores native wire-speed transfers and consistent redirect/TLS behavior while preserving
  /// standard <see cref="HttpRequestMessage" />, <see cref="HttpResponseMessage" />, streaming
  /// uploads, <see cref="HttpCompletionOption.ResponseHeadersRead" />, SSE incremental reads, and
  /// <see cref="CancellationToken" /> semantics.
  /// </para>
  ///
  /// <para>
  /// When to revisit: Re-evaluate retiring this native HTTP bridge once the Firebase Unity SDK's
  /// minimum supported Unity version adopts Unity 7+ with CoreCLR and production .NET 10+ BCL
  /// support across desktop and mobile/IL2CPP, where standard <see cref="HttpClient" />
  /// (<c>SocketsHttpHandler</c> + native OS TLS) delivers native throughput with zero
  /// <c>UnityEngine</c> dependency.
  /// </para>
  /// </summary>
#if UNITY_6000_6_OR_NEWER
  [global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
  internal sealed class FirebaseHttpMessageHandler : HttpMessageHandler {
    private const long NoRequestContent = -2;
    private const long ChunkedRequestContent = -1;
    private const int ReadWouldBlock = -2;
    private const int ReadErrorOrCanceled = -1;
    // HttpTryWriteRequestBodyInternal result: the transport stopped consuming the request body
    // (early or completed response). Not an error: the writer stops and the response headers
    // report the outcome. Any other negative result is a failure or cancellation.
    private const int WriteClosed = -2;

    private const int EventRequestSpaceAvailable = 1;
    private const int EventResponseHeadersReady = 2;
    private const int EventResponseBodyAvailable = 3;

    // Structured native error classes returned by HttpGetErrorClassInternal.
    private const int ErrorClassNone = 0;
    private const int ErrorClassCanceled = 1;
    // DNS, refused, reset, unreachable, TLS handshake or record failure, mid-transfer drop.
    private const int ErrorClassConnect = 2;
    // Peer certificate or host name verification failed.
    private const int ErrorClassCertificate = 3;
    private const int ErrorClassTimeout = 4;
    private const int ErrorClassOther = 5;
    // Rejected before any network I/O: bad header, method, URL scheme, content length, proxy URL.
    private const int ErrorClassInvalidRequest = 6;

    private const int FallbackMaxConnectionsPerServer = 16;
    private const int CopyBufferSize = 64 * 1024;
    private const int MaxRedirects = 10;
    private const int NativeUploadProgressPollIntervalMs = 250;
    private const int NativePumpCoalesceTimeoutMs = 50;

    // Request headers that are not forwarded when a redirect changes scheme, host or port.
    private static readonly HashSet<string> CredentialHeaders =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
          "Authorization",
          "Proxy-Authorization",
          "Cookie",
          "X-Firebase-AppCheck",
          "x-goog-api-key"
        };

    // Store an OperationSlot holding a WeakReference to the operation plus a waiter-refcounted
    // StrongPin. While an async caller is actively awaiting EventPumpLoop (SendNativeAsync,
    // NativeRequestWriteStream.WriteAsync, or NativeResponseStream.ReadSlowPathAsync), StrongPin
    // roots NativeOperationState and its suspended async continuation chain even for unreferenced
    // `async void` callers. Once no awaiter is suspended, StrongPin drops back to null so callers
    // that omit `using` on HttpResponseMessage do not stay permanently rooted in static memory and
    // GC finalization reclaims the native C++ HttpOperation handle.
    // WebSockets (FirebaseWebSocket) share the native handle space and event queue with HTTP
    // operations and register a slot of the same kind: the pump delivers their events, keeps
    // running while a socket is live, and domain unload aborts them.
    private static readonly ConcurrentDictionary<long, OperationSlot>
        ActiveOperations = new ConcurrentDictionary<long, OperationSlot>();

    private static readonly object PumpLock = new object();
    private static Thread _pumpThread;
    private static volatile bool _domainUnloading;
    private static int _domainUnloadHooked;
    // 0 = unprobed, 1 = native available, -1 = latched to the managed fallback (HttpClientHandler
    // and ClientWebSocket) for the rest of the app domain.
    private static int _nativeAvailability;

    private HttpClientHandler _fallbackHandler;
    private readonly object _fallbackLock = new object();
    private int _disposed;

    internal FirebaseHttpMessageHandler() {
    }

    /// <summary>
    /// Test hook. When true, sends use the managed <see cref="HttpClientHandler" /> fallback even
    /// if the native library is present.
    /// </summary>
    internal static volatile bool ForceManagedForTesting;

    internal static bool IsNativeTransportActive =>
        !ForceManagedForTesting && EnsureNativeTransportAvailable();

    /// <summary>
    /// Returns true if <paramref name="ex" /> is or wraps a failure reported by the native
    /// transport that a retry cannot fix: the peer certificate or host name did not verify
    /// (<see cref="FirebaseHttpCertificateException" />), or the request was rejected before any
    /// network I/O (<see cref="FirebaseHttpInvalidRequestException" />).
    /// </summary>
    internal static bool IsNonRetryableFailure(Exception ex) {
      Exception current = ex;
      while (current != null) {
        if (current is FirebaseHttpCertificateException ||
            current is FirebaseHttpInvalidRequestException) {
          return true;
        }
        if (current is AggregateException agg) {
          foreach (Exception inner in agg.InnerExceptions) {
            if (IsNonRetryableFailure(inner)) {
              return true;
            }
          }
          return false;
        }
        current = current.InnerException;
      }
      return false;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) {
      if (request == null) {
        throw new ArgumentNullException(nameof(request));
      }
      if (request.RequestUri == null || !request.RequestUri.IsAbsoluteUri) {
        throw new InvalidOperationException("An absolute request URI is required.");
      }
      string scheme = request.RequestUri.Scheme;
      if (!string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
          !string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
        throw new ArgumentException(
            "Only 'http' and 'https' URI schemes are supported.", nameof(request));
      }
      if (!string.IsNullOrEmpty(request.RequestUri.UserInfo)) {
        // Same rule as for a redirect Location, enforced here so no backend sends credentials
        // taken from a URL.
        throw CreateInvalidRequestException(
            "A request URI with user information ('user:password@') is not supported.");
      }
      if (Volatile.Read(ref _disposed) != 0) {
        throw new ObjectDisposedException(nameof(FirebaseHttpMessageHandler));
      }
      cancellationToken.ThrowIfCancellationRequested();

      return SendFollowingRedirectsAsync(request, cancellationToken);
    }

    protected override void Dispose(bool disposing) {
      if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing) {
        HttpClientHandler fallback;
        lock (_fallbackLock) {
          fallback = _fallbackHandler;
          _fallbackHandler = null;
        }
        fallback?.Dispose();
      }
      base.Dispose(disposing);
    }

    // One request/response exchange on the managed fallback handler, which is configured not to
    // follow redirects (see CreateFallbackHandler).
    private async Task<Hop> SendManagedOnceAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) {
      HttpClientHandler fallback;
      lock (_fallbackLock) {
        if (_disposed != 0) {
          throw new ObjectDisposedException(nameof(FirebaseHttpMessageHandler));
        }
        if (_fallbackHandler == null) {
          _fallbackHandler = CreateFallbackHandler(FallbackMaxConnectionsPerServer);
        }
        fallback = _fallbackHandler;
      }
      var invoker = new HttpMessageInvoker(fallback, disposeHandler: false);
      var hop = new Hop();
      hop.Response = await invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (hop.Response.Headers.TryGetValues("Location", out IEnumerable<string> locations)) {
        foreach (string location in locations) {
          hop.Location = location;
          break;
        }
      }
      return hop;
    }

    internal static HttpClientHandler CreateFallbackHandler(int maxConnectionsPerServer) {
      try {
        if (ServicePointManager.DefaultConnectionLimit < maxConnectionsPerServer) {
          ServicePointManager.DefaultConnectionLimit = maxConnectionsPerServer;
        }
      } catch (Exception) {
        // Ignore on runtimes where ServicePointManager is unsupported.
      }
      var handler = new HttpClientHandler();
      // Redirects are followed by SendFollowingRedirectsAsync, under the same rules as on the
      // native transport.
      handler.AllowAutoRedirect = false;
      try {
        handler.MaxConnectionsPerServer = maxConnectionsPerServer;
      } catch (Exception) {
        // MonoWebRequestHandler throws NotImplementedException; ServicePointManager covers it.
      }
      return handler;
    }

    internal static bool IsNativeLibraryUnavailable(Exception ex) {
      Exception current = ex;
      while (current != null) {
        if (current is DllNotFoundException ||
            current is EntryPointNotFoundException ||
            current is BadImageFormatException) {
          return true;
        }
        // Only walk through TypeInitializationException wrappers (e.g. SWIG's
        // AppUtilPINVOKE -> SWIGExceptionHelper -> DllNotFoundException).
        if (current is TypeInitializationException) {
          current = current.InnerException;
          continue;
        }
        return false;
      }
      return false;
    }

    private static bool EnsureNativeTransportAvailable() {
      int state = Volatile.Read(ref _nativeAvailability);
      if (state != 0) {
        return state > 0;
      }
      try {
        // Probe P/Invoke symbol resolution with a harmless handle=0 poll so we do not arm
        // CompletionQueue.wake_requested before ActiveOperations has registered a request.
        AppUtil.HttpPollResponseHeadersInternal(0);
        // Never overwrites a fallback latched meanwhile by a request on another thread.
        return Interlocked.CompareExchange(ref _nativeAvailability, 1, 0) >= 0;
      } catch (Exception ex) when (IsNativeLibraryUnavailable(ex)) {
        LatchManagedFallback(ex);
        return false;
      }
    }

    // Switches every later request and WebSocket to managed networking, and says so once.
    private static void LatchManagedFallback(Exception cause) {
      if (Interlocked.Exchange(ref _nativeAvailability, -1) != -1) {
        Log(PlatformLogLevel.Warning,
            "Firebase: the native HTTP transport is unavailable (" + cause.GetType().Name + ": " +
            cause.Message + "). Storage, Functions and Firebase AI now use managed .NET " +
            "networking (HttpClientHandler and ClientWebSocket).");
      }
    }

    internal static bool TryLatchManagedFallback(Exception cause) {
      if (!IsNativeLibraryUnavailable(cause)) {
        return false;
      }
      LatchManagedFallback(cause);
      return true;
    }

    // Logging never fails a request: outside a running Unity player (tests, shutdown) the
    // logger itself can throw.
    private static void Log(PlatformLogLevel level, string message) {
      try {
        FirebaseLogger.LogMessage(level, message);
      } catch (Exception) {
      }
    }

    private static void EnsureEventPumpStarted() {
      if (Interlocked.CompareExchange(ref _domainUnloadHooked, 1, 0) == 0) {
        AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
        AppDomain.CurrentDomain.ProcessExit += OnDomainUnload;
      }

      lock (PumpLock) {
        if (_domainUnloading || _pumpThread != null) {
          return;
        }
        _pumpThread = new Thread(EventPumpLoop) {
          Name = "FirebaseHttpEventPump",
          IsBackground = true
        };
        _pumpThread.Start();
      }
    }

    private static bool PruneAndCheckLiveOperations() {
      bool anyLive = false;
      foreach (KeyValuePair<long, OperationSlot> entry in ActiveOperations) {
        if (entry.Value.TryGetTarget(out INativeEventTarget op) && op.IsLive) {
          anyLive = true;
        } else {
          ActiveOperations.TryRemove(entry.Key, out _);
        }
      }
      return anyLive;
    }

    private static void OnDomainUnload(object sender, EventArgs e) {
      _domainUnloading = true;
      foreach (KeyValuePair<long, OperationSlot> entry in ActiveOperations) {
        if (entry.Value.TryGetTarget(out INativeEventTarget op)) {
          op.AbortAndRelease();
        }
      }
      ActiveOperations.Clear();
      try {
        AppUtil.HttpCancelAllRequestsInternal();
      } catch (Exception) {
      }
      try {
        AppUtil.HttpWakeEventPumpInternal();
      } catch (Exception) {
      }
      Thread pump;
      lock (PumpLock) {
        pump = _pumpThread;
      }
      if (pump != null && pump != Thread.CurrentThread) {
        try {
          pump.Join(250);
        } catch (Exception) {
        }
      }
    }

    private static void EventPumpLoop() {
      Thread selfThread = Thread.CurrentThread;
      int waitFailures = 0;
      try {
        while (!_domainUnloading) {
          long packed;
          try {
            packed = AppUtil.HttpWaitNextEventInternal(5000);
            waitFailures = 0;
          } catch (Exception) {
            // The wait itself failed. Pause before the next try (10 ms, doubling up to 640 ms)
            // so that a call that keeps failing cannot spin this thread; the idle check below
            // still ends the pump once nothing is live.
            if (waitFailures < 7) {
              waitFailures++;
            }
            Thread.Sleep(5 << waitFailures);
            packed = 0;
          }
          if (packed == 0) {
            if (!PruneAndCheckLiveOperations()) {
              lock (PumpLock) {
                if (!PruneAndCheckLiveOperations()) {
                  if (_pumpThread == selfThread) {
                    _pumpThread = null;
                  }
                  return;
                }
              }
            }
            continue;
          }

          long handle = packed >> 8;
          int kind = (int)(packed & 0xFF);
          if (ActiveOperations.TryGetValue(handle, out OperationSlot slot)) {
            if (slot.TryGetTarget(out INativeEventTarget op)) {
              try {
                op.OnNativeEvent(kind);
              } catch (Exception) {
                // One target failing to take its event must not end the pump for all others.
              }
            } else {
              ActiveOperations.TryRemove(handle, out _);
            }
          }
        }
      } finally {
        lock (PumpLock) {
          if (_pumpThread == selfThread) {
            _pumpThread = null;
            if (!_domainUnloading && PruneAndCheckLiveOperations()) {
              _pumpThread = new Thread(EventPumpLoop) {
                Name = "FirebaseHttpEventPump",
                IsBackground = true
              };
              _pumpThread.Start();
            }
          }
        }
      }
    }

    // One request/response exchange. Response is null when the native transport turned out to
    // be unavailable before anything was sent.
    private struct Hop {
      public HttpResponseMessage Response;
      // Raw value of the first Location response header, or null. On the native transport it is
      // taken from the native header block so that redirect resolution does not depend on
      // System.Net.Http's typed header parsing.
      public string Location;
    }

    // Neither the native transport nor the managed fallback handler follows redirects: both
    // deliver a 3xx as an ordinary response, and it is followed here under one set of rules.
    private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) {
      int redirects = 0;
      while (true) {
        Hop hop = default(Hop);
        if (IsNativeTransportActive) {
          hop = await SendNativeOnceAsync(request, cancellationToken).ConfigureAwait(false);
        }
        if (hop.Response == null) {
          hop = await SendManagedOnceAsync(request, cancellationToken).ConfigureAwait(false);
        }
        HttpRequestMessage next = CreateRedirectRequest(
            request, (int)hop.Response.StatusCode, hop.Location);
        if (next == null) {
          return hop.Response;
        }
        // Releases the abandoned hop's connection or native operation together with its unread
        // response body.
        hop.Response.Dispose();
        if (++redirects > MaxRedirects) {
          // Reported as an invalid request so that retry loops (Storage) treat it as final:
          // sending the request again would follow the same redirects.
          throw CreateInvalidRequestException(
              $"Too many redirects: the HTTP request was redirected more than {MaxRedirects} times.");
        }
        request = next;
      }
    }

    /// <summary>
    /// Returns the request for the next hop when a response with <paramref name="statusCode" />
    /// and <paramref name="location" /> is a redirect that may be followed, or null when the
    /// response must be returned to the caller as it is. <paramref name="request" /> is never
    /// modified.
    /// </summary>
    internal static HttpRequestMessage CreateRedirectRequest(
        HttpRequestMessage request,
        int statusCode,
        string location) {
      bool keepMethodAndBody = statusCode == 307 || statusCode == 308;
      if (!keepMethodAndBody && statusCode != 301 && statusCode != 302 && statusCode != 303) {
        return null;
      }
      HttpContent content = request.Content;
      if (keepMethodAndBody && content != null && content.Headers.ContentLength != 0) {
        // The body has been consumed and cannot be sent again.
        return null;
      }
      Uri origin = request.RequestUri;
      if (string.IsNullOrWhiteSpace(location) ||
          !Uri.TryCreate(origin, location, out Uri target)) {
        return null;
      }
      bool targetIsHttps = string.Equals(
          target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
      if (!targetIsHttps &&
          !string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) {
        return null;
      }
      if (!targetIsHttps &&
          string.Equals(origin.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
        return null;
      }
      if (!string.IsNullOrEmpty(target.UserInfo)) {
        return null;
      }

      HttpMethod method = request.Method;
      if (!keepMethodAndBody && method != HttpMethod.Get && method != HttpMethod.Head) {
        if (statusCode != 303 && method != HttpMethod.Post) {
          // 301 and 302 turn only POST into GET. Any other method would have to be repeated as
          // it is, so, like a 307 or 308 with a body, the response is returned to the caller.
          return null;
        }
        // 303 turns every method but HEAD into GET.
        method = HttpMethod.Get;
      }
      bool originChanged =
          !string.Equals(origin.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) ||
          !string.Equals(origin.Host, target.Host, StringComparison.OrdinalIgnoreCase) ||
          origin.Port != target.Port;

      var next = new HttpRequestMessage(method, target) {
        Version = request.Version,
        // 301, 302 and 303 continue without a body; 307 and 308 get here only with an absent or
        // zero-length one.
        Content = keepMethodAndBody ? content : null
      };
      foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers) {
        if (originChanged &&
            (CredentialHeaders.Contains(header.Key) ||
             string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))) {
          // A Host header set by the caller names the origin that was left.
          continue;
        }
        if (!keepMethodAndBody &&
            string.Equals(header.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) {
          continue;
        }
        next.Headers.TryAddWithoutValidation(header.Key, header.Value);
      }
      foreach (KeyValuePair<string, object> property in request.Properties) {
        next.Properties[property.Key] = property.Value;
      }
      return next;
    }

    private static async Task<Hop> SendNativeOnceAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) {
      HttpContent requestContent = request.Content;
      long contentLength = NoRequestContent;
      if (requestContent != null) {
        long? computed = requestContent.Headers.ContentLength;
        contentLength = computed.HasValue ? computed.Value : ChunkedRequestContent;
      }

      string packedHeaders = PackRequestHeaders(request, requestContent);
      string proxyUrl = ResolveProxyUrl(request.RequestUri);
      string method = request.Method?.Method ?? "GET";

      long handle;
      try {
        handle = AppUtil.HttpCreateRequestInternal(
            method,
            request.RequestUri.AbsoluteUri,
            packedHeaders,
            proxyUrl,
            contentLength);
      } catch (Exception ex) when (IsNativeLibraryUnavailable(ex)) {
        // The probe only proved that its own entry point resolves; this one does not (a native
        // library older than this assembly). Nothing was sent, so the caller sends the request
        // with the managed handler instead.
        LatchManagedFallback(ex);
        return default(Hop);
      }

      var opState = new NativeOperationState(handle);
      // Strongly pin opState across SendNativeOnceAsync so suspended async continuations stay
      // rooted while awaiting headers even for unreferenced `async void` callers.
      opState.PinWaiter();
      // Register in ActiveOperations BEFORE starting or checking the event pump so EventPumpLoop's
      // idle exit under PumpLock can never race past an active request.
      ActiveOperations[handle] = opState.Slot;

      CancellationTokenRegistration sendCancelReg = default;
      Task uploadTask = null;
      UploadProgressMonitor progressMonitor = null;
      try {
        try {
          EnsureEventPumpStarted();

          if (cancellationToken.CanBeCanceled) {
            sendCancelReg = cancellationToken.Register(state => {
              ((NativeOperationState)state).CancelNativeOnly();
            }, opState);
          }

          INativeFileUploadContent fileUpload = requestContent as INativeFileUploadContent;
          bool usingNativeFileUpload = false;
          if (fileUpload != null) {
            string refused = null;
            if (string.IsNullOrEmpty(fileUpload.FilePath)) {
              refused = "the content is not backed by a local file";
            } else if (fileUpload.Length <= 0 || fileUpload.Length != contentLength) {
              refused = "the file range is empty or differs from the content length";
            } else if (AppUtil.HttpSetRequestBodyFileInternal(
                handle, fileUpload.FilePath, fileUpload.Offset, fileUpload.Length) != 1) {
              refused = "the native transport could not use the file range";
            }
            usingNativeFileUpload = refused == null;
            Log(PlatformLogLevel.Debug, usingNativeFileUpload
                ? $"Firebase HTTP: uploading {fileUpload.Length} bytes from offset " +
                  $"{fileUpload.Offset} of a local file directly in the native transport."
                : $"Firebase HTTP: streaming a {contentLength}-byte upload through managed " +
                  $"code: {refused}.");
          }

          AppUtil.HttpStartRequestInternal(handle);

          INativeUploadProgress uploadProgress = requestContent as INativeUploadProgress;
          if (usingNativeFileUpload) {
            progressMonitor = new UploadProgressMonitor(opState, uploadProgress);
          } else if (requestContent != null && contentLength != 0) {
            if (uploadProgress != null) {
              // Before the content is asked for any bytes, so it knows that progress is reported
              // by the transport and not by its own writes.
              uploadProgress.OnNativeBytesSent(0);
              progressMonitor = new UploadProgressMonitor(opState, uploadProgress);
            }
            uploadTask = StreamRequestBodyAsync(opState, requestContent, cancellationToken);
          }

          int statusCode = await WaitForResponseHeadersAsync(opState, uploadTask, cancellationToken)
              .ConfigureAwait(false);

          // The body is out, or the server answered before it was: report where it ended.
          progressMonitor?.Stop(finalSample: true);

          // If the upload task is still winding down or faulted after early server error headers,
          // observe its exception asynchronously so UnobservedTaskException is never raised.
          if (uploadTask != null) {
            ObserveBackgroundUploadTask(uploadTask);
          }

          // Detach the send-phase registration before returning; under ResponseHeadersRead the
          // caller governs stream lifetime via Stream.ReadAsync(token) & Dispose(), while under
          // ResponseContentRead NativeResponseContent.SerializeToStreamAsync forwards
          // cancellationToken directly into _stream.ReadAsync.
          sendCancelReg.Dispose();
          cancellationToken.ThrowIfCancellationRequested();

          string rawHeaders = AppUtil.HttpGetResponseHeadersInternal(handle);
          var hop = new Hop();
          hop.Response = BuildHttpResponseMessage(
              request, opState, statusCode, rawHeaders, cancellationToken, out hop.Location);
          GC.KeepAlive(opState);
          return hop;
        } catch (Exception ex) {
          sendCancelReg.Dispose();
          progressMonitor?.Stop(finalSample: false);
          opState.AbortAndRelease();
          if (uploadTask != null) {
            ObserveBackgroundUploadTask(uploadTask);
          }
          if (cancellationToken.IsCancellationRequested) {
            throw new TaskCanceledException("The HTTP request was canceled.", ex, cancellationToken);
          }
          if (ex is HttpRequestException || ex is OperationCanceledException) {
            throw;
          }
          throw new HttpRequestException(ex.Message, ex);
        }
      } finally {
        opState.UnpinWaiter();
      }
    }

    private static void ObserveBackgroundUploadTask(Task uploadTask) {
      if (uploadTask.IsCompleted) {
        _ = uploadTask.Exception;
        return;
      }
      _ = uploadTask.ContinueWith(
          t => { _ = t.Exception; },
          CancellationToken.None,
          TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);
    }

    // Faults only when the caller's own content throws (stream I/O, watchdog). When the transport
    // stops taking the body (early response, failure, released operation) the upload just ends:
    // the response headers or the native error report the outcome.
    private static async Task StreamRequestBodyAsync(
        NativeOperationState opState,
        HttpContent content,
        CancellationToken cancellationToken) {
      using (var requestStream = new NativeRequestWriteStream(opState, cancellationToken)) {
        try {
          await content.CopyToAsync(requestStream).ConfigureAwait(false);
        } catch (Exception) when (requestStream.TransportStoppedWriting) {
          return;
        }
        requestStream.Finish();
      }
    }

    private static async Task<int> WaitForResponseHeadersAsync(
        NativeOperationState opState,
        Task uploadTask,
        CancellationToken cancellationToken) {
      while (true) {
        cancellationToken.ThrowIfCancellationRequested();
        Task waitTask = opState.HeadersSignal.PrepareWait();
        int status = opState.PollResponseHeaders();
        if (status > 0) {
          return status;
        }
        if (status < 0) {
          cancellationToken.ThrowIfCancellationRequested();
          // If the request body stream itself threw (e.g. WatchdogByteArrayContent timeout or
          // caller stream I/O error), surface that exception directly.
          if (uploadTask != null && uploadTask.IsFaulted && uploadTask.Exception != null) {
            throw uploadTask.Exception.GetBaseException();
          }
          string err = opState.GetErrorMessage();
          int errorClass = opState.GetErrorClass();
          throw CreateTransportException(errorClass, err, cancellationToken);
        }

        if (uploadTask == null || uploadTask.Status == TaskStatus.RanToCompletion) {
          // No upload, or it ended (complete, or the transport closed the write side): keep
          // waiting for headers or a native failure.
          await waitTask.ConfigureAwait(false);
          continue;
        }
        if (!uploadTask.IsCompleted) {
          await Task.WhenAny(waitTask, uploadTask).ConfigureAwait(false);
        }
        if (uploadTask.IsFaulted && uploadTask.Exception != null) {
          opState.CancelNativeOnly();
          throw uploadTask.Exception.GetBaseException();
        }
        if (uploadTask.IsCanceled) {
          opState.CancelNativeOnly();
          cancellationToken.ThrowIfCancellationRequested();
          throw new TaskCanceledException(uploadTask);
        }
      }
    }

    // Exception that identifies a native error class, or null when the class has none.
    private static Exception CreateErrorClassException(int errorClass, string message) {
      switch (errorClass) {
        case ErrorClassCertificate:
          return new FirebaseHttpCertificateException(message);
        case ErrorClassInvalidRequest:
          return new FirebaseHttpInvalidRequestException(message);
        case ErrorClassTimeout:
          return new TimeoutException(message);
        case ErrorClassConnect:
          return new IOException(message);
        default:
          return null;
      }
    }

    /// <summary>
    /// The exception for a request that is refused before any network I/O, as the native
    /// transport reports one (see <see cref="IsNonRetryableFailure" />).
    /// </summary>
    internal static HttpRequestException CreateInvalidRequestException(string message) {
      return new HttpRequestException(
          message, CreateErrorClassException(ErrorClassInvalidRequest, message));
    }

    internal static Exception CreateTransportException(
        int errorClass,
        string errorMessage,
        CancellationToken cancellationToken) {
      string msg = string.IsNullOrEmpty(errorMessage)
          ? "Native HTTP transport request failed."
          : errorMessage;
      if (errorClass == ErrorClassCanceled) {
        return new TaskCanceledException(msg, null, cancellationToken);
      }
      return new HttpRequestException(msg, CreateErrorClassException(errorClass, msg));
    }

    private static HttpResponseMessage BuildHttpResponseMessage(
        HttpRequestMessage request,
        NativeOperationState opState,
        int statusCode,
        string packedHeaders,
        CancellationToken sendCancellationToken,
        out string location) {
      location = null;
      var response = new HttpResponseMessage((HttpStatusCode)statusCode) {
        RequestMessage = request
      };
      var responseStream = new NativeResponseStream(opState);
      var responseContent = new NativeResponseContent(responseStream, sendCancellationToken);
      response.Content = responseContent;

      if (!string.IsNullOrEmpty(packedHeaders)) {
        int lineStart = 0;
        int firstNewline = packedHeaders.IndexOf('\n');
        if (firstNewline >= 0) {
          string reason = packedHeaders.Substring(0, firstNewline).Trim('\r');
          if (!string.IsNullOrEmpty(reason)) {
            response.ReasonPhrase = reason;
          }
          lineStart = firstNewline + 1;
        }

        while (lineStart < packedHeaders.Length) {
          int nextNewline = packedHeaders.IndexOf('\n', lineStart);
          int lineEnd = nextNewline >= 0 ? nextNewline : packedHeaders.Length;
          int tab = packedHeaders.IndexOf('\t', lineStart, lineEnd - lineStart);
          if (tab > lineStart) {
            string name = packedHeaders.Substring(lineStart, tab - lineStart).Trim();
            string value = packedHeaders.Substring(tab + 1, lineEnd - (tab + 1)).Trim('\r', ' ');
            if (!string.IsNullOrEmpty(name)) {
              if (location == null &&
                  string.Equals(name, "Location", StringComparison.OrdinalIgnoreCase)) {
                location = value;
              }
              if (!response.Headers.TryAddWithoutValidation(name, value)) {
                responseContent.Headers.TryAddWithoutValidation(name, value);
              }
            }
          }
          lineStart = nextNewline >= 0 ? nextNewline + 1 : packedHeaders.Length;
        }
      }

      return response;
    }

    private static string PackRequestHeaders(HttpRequestMessage request, HttpContent content) {
      var sb = new StringBuilder(256);
      AppendHeaders(sb, request.Headers, skipContentLength: false,
                    suppressExpectContinue: request.Headers.ExpectContinue == false);
      if (content != null) {
        // Content-Length is passed explicitly via contentLength so native backends configure
        // fixed-length streaming without emitting duplicate Content-Length headers.
        AppendHeaders(sb, content.Headers, skipContentLength: true, suppressExpectContinue: false);
      }
      return sb.ToString();
    }

    private static void AppendHeaders(
        StringBuilder sb,
        System.Net.Http.Headers.HttpHeaders headers,
        bool skipContentLength,
        bool suppressExpectContinue) {
      if (headers == null) {
        return;
      }
      foreach (KeyValuePair<string, IEnumerable<string>> kv in headers) {
        string key = SanitizeHeaderToken(kv.Key);
        if (string.IsNullOrEmpty(key)) {
          continue;
        }
        if (skipContentLength &&
            string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) {
          continue;
        }
        string separator = string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase)
            ? " "
            : ", ";
        string joined = SanitizeHeaderToken(string.Join(separator, kv.Value));
        if (suppressExpectContinue &&
            string.Equals(key, "Expect", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(joined) ||
             string.Equals(joined, "100-continue", StringComparison.OrdinalIgnoreCase))) {
          continue;
        }
        sb.Append(key).Append('\t').Append(joined).Append('\n');
      }
    }

    /// <summary>
    /// Returns a request header name or value as it is packed for the native transport: a tab
    /// (the separator of the packed form) becomes a space. Throws the invalid-request exception
    /// (see <see cref="IsNonRetryableFailure" />) for NUL, CR, LF and every other control
    /// character. None of them can be sent in a header, removing one would send a different
    /// header than the caller set, and a NUL would end the packed header block early.
    /// </summary>
    internal static string SanitizeHeaderToken(string value) {
      if (string.IsNullOrEmpty(value)) {
        return string.Empty;
      }
      bool hasTab = false;
      foreach (char c in value) {
        if (c == '\t') {
          hasTab = true;
        } else if (c < ' ' || c == '\u007F') {
          throw CreateInvalidRequestException(
              "A request header contains the control character U+" +
              ((int)c).ToString("X4") + ", which cannot be sent.");
        }
      }
      return hasTab ? value.Replace('\t', ' ') : value;
    }

    internal static string ResolveProxyUrl(Uri requestUri) {
      try {
        IWebProxy proxy = WebRequest.DefaultWebProxy;
        if (proxy == null || proxy.IsBypassed(requestUri)) {
          return string.Empty;
        }
        Uri proxyUri = proxy.GetProxy(requestUri);
        if (proxyUri == null || Uri.Equals(proxyUri, requestUri)) {
          return string.Empty;
        }
        return proxyUri.AbsoluteUri.TrimEnd('/');
      } catch (Exception) {
        return string.Empty;
      }
    }

    /// <summary>
    /// Race-free async signal used between <see cref="EventPumpLoop" /> and awaiting operations.
    /// Calling <see cref="PrepareWait" /> before polling native state guarantees that a wakeup
    /// arriving while the P/Invoke is still returning completes the prepared task immediately.
    /// </summary>
    internal sealed class AsyncSignal {
      private readonly object _lock = new object();
      private TaskCompletionSource<bool> _tcs;

      public Task PrepareWait() {
        lock (_lock) {
          if (_tcs == null || _tcs.Task.IsCompleted) {
            _tcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
          }
          return _tcs.Task;
        }
      }

      public void Signal() {
        TaskCompletionSource<bool> tcs;
        lock (_lock) {
          if (_tcs == null) {
            _tcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
          }
          tcs = _tcs;
        }
        tcs.TrySetResult(true);
      }
    }

    /// <summary>
    /// Reusable, allocation-free single-waiter async signal for streaming request/response loops
    /// (<see cref="NativeRequestWriteStream" /> and <see cref="NativeResponseStream" />).
    /// Call <see cref="PrepareWait" /> before polling native state; any <see cref="Signal" />
    /// arriving concurrently either completes the awaiter synchronously or schedules the
    /// continuation on the ThreadPool without allocating a <c>TaskCompletionSource</c>.
    /// </summary>
    internal sealed class ResettableSignal : ICriticalNotifyCompletion {
      private static readonly Action SentinelSignaled = () => { };
      private static readonly WaitCallback RunContinuation = state => ((Action)state)();
      private Action _continuation;

      public ResettableSignal PrepareWait() {
        Volatile.Write(ref _continuation, null);
        return this;
      }

      public ResettableSignal GetAwaiter() => this;

      public bool IsCompleted =>
          ReferenceEquals(Volatile.Read(ref _continuation), SentinelSignaled);

      public void GetResult() {
      }

      public void OnCompleted(Action continuation) {
        UnsafeOnCompleted(continuation);
      }

      public void UnsafeOnCompleted(Action continuation) {
        if (Interlocked.CompareExchange(ref _continuation, continuation, null) != null) {
          ThreadPool.UnsafeQueueUserWorkItem(RunContinuation, continuation);
        }
      }

      public void Signal() {
        Action prev = Interlocked.Exchange(ref _continuation, SentinelSignaled);
        if (prev != null && !ReferenceEquals(prev, SentinelSignaled)) {
          ThreadPool.UnsafeQueueUserWorkItem(RunContinuation, prev);
        }
      }
    }

    /// <summary>
    /// Owner of one native handle (an HTTP operation or a WebSocket) as the event pump sees it.
    /// </summary>
    internal interface INativeEventTarget {
      /// <summary>True until the native handle is released.</summary>
      bool IsLive { get; }

      /// <summary>Called on the pump thread with the kind of a native event for the handle.</summary>
      void OnNativeEvent(int kind);

      /// <summary>Releases the native handle and completes every pending wait.</summary>
      void AbortAndRelease();
    }

    internal sealed class OperationSlot {
      public readonly WeakReference<INativeEventTarget> Weak;
      public INativeEventTarget StrongPin;

      public OperationSlot(INativeEventTarget op) {
        Weak = new WeakReference<INativeEventTarget>(op);
      }

      public bool TryGetTarget(out INativeEventTarget op) {
        INativeEventTarget strong = Volatile.Read(ref StrongPin);
        if (strong != null) {
          op = strong;
          return true;
        }
        return Weak.TryGetTarget(out op);
      }
    }

    /// <summary>
    /// Routes native events for <paramref name="handle" /> to the target of
    /// <paramref name="slot" /> until <see cref="UnregisterEventTarget" /> is called, and makes
    /// sure the event pump runs.
    /// </summary>
    internal static void RegisterEventTarget(long handle, OperationSlot slot) {
      // Register before starting or checking the pump, as SendNativeOnceAsync does.
      ActiveOperations[handle] = slot;
      EnsureEventPumpStarted();
    }

    internal static void UnregisterEventTarget(long handle) {
      ActiveOperations.TryRemove(handle, out _);
    }

    private sealed class NativeOperationState : INativeEventTarget {
      private readonly object _handleLock = new object();
      private readonly OperationSlot _slot;
      private long _handle;
      private int _waiterPinCount;

      public readonly ResettableSignal WriteSignal = new ResettableSignal();
      public readonly AsyncSignal HeadersSignal = new AsyncSignal();
      public readonly ResettableSignal ReadSignal = new ResettableSignal();

      public NativeOperationState(long handle) {
        _handle = handle;
        _slot = new OperationSlot(this);
      }

      ~NativeOperationState() {
        AbortAndRelease();
      }

      public OperationSlot Slot => _slot;

      public void PinWaiter() {
        lock (_handleLock) {
          if (_handle == 0) {
            return;
          }
          if (++_waiterPinCount == 1) {
            Volatile.Write(ref _slot.StrongPin, this);
          }
        }
      }

      public void UnpinWaiter() {
        lock (_handleLock) {
          if (_waiterPinCount > 0 && --_waiterPinCount == 0) {
            Volatile.Write(ref _slot.StrongPin, null);
          }
        }
      }

      public bool IsLive {
        get {
          lock (_handleLock) {
            return _handle != 0;
          }
        }
      }

      public void OnNativeEvent(int kind) {
        switch (kind) {
          case EventRequestSpaceAvailable:
            WriteSignal.Signal();
            break;
          case EventResponseHeadersReady:
            HeadersSignal.Signal();
            break;
          case EventResponseBodyAvailable:
            ReadSignal.Signal();
            break;
          default:
            WriteSignal.Signal();
            HeadersSignal.Signal();
            ReadSignal.Signal();
            break;
        }
      }

      public int TryWriteRequestBody(byte[] buffer, int offset, int count) {
        lock (_handleLock) {
          if (_handle == 0) {
            return -1;
          }
          GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
          try {
            IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
            return AppUtil.HttpTryWriteRequestBodyInternal(_handle, ptr, count);
          } finally {
            pin.Free();
          }
        }
      }

      public void FinishRequestBody() {
        lock (_handleLock) {
          if (_handle != 0) {
            AppUtil.HttpFinishRequestBodyInternal(_handle);
          }
        }
      }

      public int PollResponseHeaders() {
        lock (_handleLock) {
          return _handle == 0 ? -1 : AppUtil.HttpPollResponseHeadersInternal(_handle);
        }
      }

      public long GetUploadBytesSent() {
        lock (_handleLock) {
          return _handle == 0 ? 0 : AppUtil.HttpGetUploadBytesSentInternal(_handle);
        }
      }

      public int TryReadResponseBody(byte[] buffer, int offset, int count) {
        lock (_handleLock) {
          if (_handle == 0) {
            return ReadErrorOrCanceled;
          }
          GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
          try {
            IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
            return AppUtil.HttpTryReadResponseBodyInternal(_handle, ptr, count);
          } finally {
            pin.Free();
          }
        }
      }

      public int ReadResponseBodyWait(IntPtr destPtr, int count, int timeoutMs) {
        long h;
        lock (_handleLock) {
          h = _handle;
        }
        if (h == 0) {
          return ReadErrorOrCanceled;
        }
        return AppUtil.HttpReadResponseBodyWaitInternal(h, destPtr, count, timeoutMs);
      }

      public string GetErrorMessage() {
        lock (_handleLock) {
          return _handle == 0 ? string.Empty : AppUtil.HttpGetErrorInternal(_handle);
        }
      }

      public int GetErrorClass() {
        lock (_handleLock) {
          return _handle == 0 ? ErrorClassOther : AppUtil.HttpGetErrorClassInternal(_handle);
        }
      }

      public void CancelNativeOnly() {
        long h;
        lock (_handleLock) {
          h = _handle;
        }
        if (h != 0) {
          try {
            AppUtil.HttpCancelRequestInternal(h);
          } catch (Exception) {
          }
        }
        WriteSignal.Signal();
        HeadersSignal.Signal();
        ReadSignal.Signal();
      }

      public void AbortAndRelease() {
        long h;
        lock (_handleLock) {
          h = _handle;
          _handle = 0;
          _waiterPinCount = 0;
          Volatile.Write(ref _slot.StrongPin, null);
        }
        if (h != 0) {
          ActiveOperations.TryRemove(h, out _);
          try {
            AppUtil.HttpDestroyRequestInternal(h);
          } catch (Exception) {
          }
          GC.SuppressFinalize(this);
        }
        WriteSignal.Signal();
        HeadersSignal.Signal();
        ReadSignal.Signal();
      }
    }

    /// <summary>
    /// Samples how many request body bytes the native transport has handed to the network and
    /// reports growth to the request content. The timer is one-shot and re-armed only after a
    /// sample has been delivered, so samples never overlap or queue up behind a slow callback.
    /// </summary>
    private sealed class UploadProgressMonitor {
      private static readonly TimerCallback OnTimer =
          state => ((UploadProgressMonitor)state).Tick();

      private readonly NativeOperationState _op;
      private readonly INativeUploadProgress _target;
      private readonly object _lock = new object();
      private readonly Timer _timer;
      private long _lastReported;
      private bool _stopped;

      public UploadProgressMonitor(NativeOperationState op, INativeUploadProgress target) {
        _op = op;
        _target = target;
        _timer = new Timer(OnTimer, this, Timeout.Infinite, Timeout.Infinite);
        _timer.Change(NativeUploadProgressPollIntervalMs, Timeout.Infinite);
      }

      /// <summary>
      /// Ends sampling, after one last sample if <paramref name="finalSample" /> is set. The
      /// content is not called again once this returns.
      /// </summary>
      public void Stop(bool finalSample) {
        lock (_lock) {
          if (_stopped) {
            return;
          }
          _stopped = true;
          if (finalSample) {
            SampleLocked();
          }
        }
        _timer.Dispose();
      }

      private void Tick() {
        lock (_lock) {
          if (_stopped) {
            return;
          }
          SampleLocked();
          try {
            _timer.Change(NativeUploadProgressPollIntervalMs, Timeout.Infinite);
          } catch (ObjectDisposedException) {
          }
        }
      }

      private void SampleLocked() {
        try {
          long sent = _op.GetUploadBytesSent();
          if (sent > _lastReported) {
            _lastReported = sent;
            _target.OnNativeBytesSent(sent);
          }
        } catch (Exception) {
          // An exception from the content's callback must not escape onto a timer thread or
          // fail the request.
        }
      }
    }

    private sealed class NativeRequestWriteStream : Stream {
      private readonly NativeOperationState _op;
      private readonly CancellationToken _token;
      private bool _finished;
      private volatile bool _transportStoppedWriting;

      public NativeRequestWriteStream(NativeOperationState op, CancellationToken token) {
        _op = op;
        _token = token;
      }

      /// <summary>
      /// True once a write failed because the transport stopped taking the request body (it
      /// closed the write side, failed, or the operation was released) rather than because the
      /// caller canceled. Every write from then on throws without reaching the transport, so the
      /// content stops being pulled.
      /// </summary>
      public bool TransportStoppedWriting => _transportStoppedWriting;

      public override bool CanRead => false;
      public override bool CanSeek => false;
      public override bool CanWrite => true;
      public override long Length => throw new NotSupportedException();
      public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
      }

      public override void Flush() {
      }

      public void Finish() {
        if (!_finished) {
          _finished = true;
          _op.FinishRequestBody();
        }
      }

      public override void Write(byte[] buffer, int offset, int count) {
        WriteAsync(buffer, offset, count, _token).GetAwaiter().GetResult();
      }

      public override Task WriteAsync(
          byte[] buffer,
          int offset,
          int count,
          CancellationToken cancellationToken) {
        if (buffer == null) {
          throw new ArgumentNullException(nameof(buffer));
        }
        if (offset < 0 || count < 0 || offset > buffer.Length || count > buffer.Length - offset) {
          throw new ArgumentOutOfRangeException();
        }
        if (count == 0) {
          return Task.CompletedTask;
        }

        CancellationToken effectiveToken = cancellationToken.CanBeCanceled
            ? cancellationToken
            : _token;
        if (effectiveToken.IsCancellationRequested) {
          return Task.FromCanceled(effectiveToken);
        }
        if (_token.IsCancellationRequested) {
          return Task.FromCanceled(_token);
        }
        if (_transportStoppedWriting) {
          return Task.FromException(CreateWriteClosedException());
        }

        // Synchronous fast path: when the 1 MiB native upload pipe has space, copy directly with
        // zero async state machine, TaskCompletionSource, or cancellation-registration allocation.
        int accepted = _op.TryWriteRequestBody(buffer, offset, count);
        if (accepted == count) {
          return Task.CompletedTask;
        }
        if (accepted == WriteClosed) {
          // Not a failure of the request: this only unwinds the content's copy loop so the
          // rest of the body is not read. StreamRequestBodyAsync ends the upload quietly.
          _transportStoppedWriting = true;
          return Task.FromException(CreateWriteClosedException());
        }
        if (accepted < 0) {
          if (effectiveToken.IsCancellationRequested) {
            return Task.FromCanceled(effectiveToken);
          }
          if (_token.IsCancellationRequested) {
            return Task.FromCanceled(_token);
          }
          _transportStoppedWriting = true;
          return Task.FromException(
              CreateTransportException(_op.GetErrorClass(), _op.GetErrorMessage(), effectiveToken));
        }

        return WriteSlowPathAsync(buffer, offset + accepted, count - accepted, effectiveToken);
      }

      private async Task WriteSlowPathAsync(
          byte[] buffer,
          int offset,
          int count,
          CancellationToken effectiveToken) {
        _op.PinWaiter();
        CancellationTokenRegistration extraCancelReg = default;
        bool hasExtraReg = false;
        try {
          // `_token` is already registered by SendNativeOnceAsync to call CancelNativeOnly(),
          // which signals WriteSignal. Only register when a distinct caller token was passed.
          if (effectiveToken.CanBeCanceled && !effectiveToken.Equals(_token)) {
            extraCancelReg = effectiveToken.Register(
                state => ((NativeOperationState)state).WriteSignal.Signal(), _op);
            hasExtraReg = true;
          }

          int writtenTotal = 0;
          while (writtenTotal < count) {
            effectiveToken.ThrowIfCancellationRequested();
            _token.ThrowIfCancellationRequested();
            if (_transportStoppedWriting) {
              throw CreateWriteClosedException();
            }

            ResettableSignal waitSignal = _op.WriteSignal.PrepareWait();
            int accepted = _op.TryWriteRequestBody(
                buffer, offset + writtenTotal, count - writtenTotal);
            if (accepted == WriteClosed) {
              _transportStoppedWriting = true;
              throw CreateWriteClosedException();
            }
            if (accepted < 0) {
              effectiveToken.ThrowIfCancellationRequested();
              _token.ThrowIfCancellationRequested();
              _transportStoppedWriting = true;
              throw CreateTransportException(
                  _op.GetErrorClass(), _op.GetErrorMessage(), effectiveToken);
            }
            writtenTotal += accepted;
            if (writtenTotal < count) {
              // Re-check cancellation AFTER PrepareWait() so a cancel racing between the top of
              // the loop and PrepareWait() cannot clear the signal and hang indefinitely.
              effectiveToken.ThrowIfCancellationRequested();
              _token.ThrowIfCancellationRequested();
              await waitSignal;
            }
          }
        } finally {
          if (hasExtraReg) {
            extraCancelReg.Dispose();
          }
          _op.UnpinWaiter();
        }
      }

      private static IOException CreateWriteClosedException() {
        return new IOException("The HTTP transport stopped reading the request body.");
      }

      public override int Read(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
      }

      public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
      }

      public override void SetLength(long value) {
        throw new NotSupportedException();
      }
    }

    private sealed class NativeResponseContent : HttpContent {
      private readonly NativeResponseStream _stream;
      private readonly CancellationToken _sendCancellationToken;

      public NativeResponseContent(
          NativeResponseStream stream,
          CancellationToken sendCancellationToken) {
        _stream = stream;
        _sendCancellationToken = sendCancellationToken;
      }

      protected override Task<Stream> CreateContentReadStreamAsync() {
        return Task.FromResult<Stream>(_stream);
      }

      protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context) {
        // Under HttpCompletionOption.ResponseContentRead, Unity's HttpClient.FinishSendAsyncBuffered
        // calls LoadIntoBufferAsync -> SerializeToStreamAsync(Stream, TransportContext) without
        // forwarding its linked CancellationToken. Using _sendCancellationToken ensures
        // HttpClient.Timeout, caller CancellationTokens, and Storage's StallWatchdog cancel
        // mid-body stalls deterministically.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try {
          while (true) {
            int read = await _stream.ReadAsync(buffer, 0, buffer.Length, _sendCancellationToken)
                .ConfigureAwait(false);
            if (read <= 0) {
              break;
            }
            await stream.WriteAsync(buffer, 0, read, _sendCancellationToken).ConfigureAwait(false);
          }
        } finally {
          ArrayPool<byte>.Shared.Return(buffer);
        }
      }

      protected override bool TryComputeLength(out long length) {
        // NativeResponseStream is non-seekable; do not read Headers.ContentLength here because
        // HttpContentHeaders.ContentLength invokes TryComputeLength when Content-Length is absent
        // (e.g. chunked transfer encoding), which would recurse infinitely.
        length = 0;
        return false;
      }

      protected override void Dispose(bool disposing) {
        if (disposing) {
          _stream.Dispose();
        }
        base.Dispose(disposing);
      }
    }

    private sealed class NativeResponseStream : Stream, INativeReadableStream {
      private static readonly Task<int> ZeroResultTask = Task.FromResult(0);
      private readonly NativeOperationState _op;
      private int _disposed;
      // 1 while a ReadAsync or PumpAsync call is in progress. ReadSignal holds one waiter, so
      // a second read would replace the continuation of a parked one; it is refused instead.
      private int _reading;
      private bool _eof;
      private Task<int> _lastSyncReadTask;

      public NativeResponseStream(NativeOperationState op) {
        _op = op;
      }

      ~NativeResponseStream() {
        Dispose(false);
      }

      public override bool CanRead => Volatile.Read(ref _disposed) == 0;
      public override bool CanSeek => false;
      public override bool CanWrite => false;
      public override long Length => throw new NotSupportedException();
      public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
      }

      public override void Flush() {
      }

      public override int Read(byte[] buffer, int offset, int count) {
        return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
      }

      private Task<int> GetCompletedReadTask(int count) {
        Task<int> cached = _lastSyncReadTask;
        if (cached != null && cached.Result == count) {
          return cached;
        }
        Task<int> task = Task.FromResult(count);
        _lastSyncReadTask = task;
        return task;
      }

      public override Task<int> ReadAsync(
          byte[] buffer,
          int offset,
          int count,
          CancellationToken cancellationToken) {
        if (buffer == null) {
          throw new ArgumentNullException(nameof(buffer));
        }
        if (offset < 0 || count < 0 || offset > buffer.Length || count > buffer.Length - offset) {
          throw new ArgumentOutOfRangeException();
        }
        if (Volatile.Read(ref _disposed) != 0) {
          return Task.FromException<int>(new ObjectDisposedException(nameof(NativeResponseStream)));
        }
        if (cancellationToken.IsCancellationRequested) {
          _op.AbortAndRelease();
          return Task.FromCanceled<int>(cancellationToken);
        }
        if (count == 0 || _eof) {
          return ZeroResultTask;
        }
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0) {
          throw CreateOverlappingReadException();
        }
        bool parked = false;
        try {
          return ReadExclusiveAsync(buffer, offset, count, cancellationToken, out parked);
        } finally {
          // A read that parked releases the guard itself, when it completes.
          if (!parked) {
            Volatile.Write(ref _reading, 0);
          }
        }
      }

      private static InvalidOperationException CreateOverlappingReadException() {
        return new InvalidOperationException(
            "A read is already in progress on this response stream; wait for it to complete " +
            "before starting another.");
      }

      // The body of ReadAsync, entered by one caller at a time. Sets parked when the returned
      // task is a read waiting for the event pump.
      private Task<int> ReadExclusiveAsync(
          byte[] buffer,
          int offset,
          int count,
          CancellationToken cancellationToken,
          out bool parked) {
        parked = false;

        // Synchronous fast path: while the native engine is streaming ahead into its 2 MiB buffer,
        // copy straight out of native memory without touching ResettableSignal or allocating a
        // state machine.
        int rc = _op.TryReadResponseBody(buffer, offset, count);
        if (rc > 0) {
          return GetCompletedReadTask(rc);
        }
        if (rc == 0) {
          _eof = true;
          // Eagerly release the native operation handle at EOF so callers that omit `using` on
          // HttpResponseMessage do not retain native memory until GC finalization.
          _op.AbortAndRelease();
          return ZeroResultTask;
        }
        if (rc == ReadErrorOrCanceled) {
          return Task.FromException<int>(CreateReadFailureException(cancellationToken));
        }

        // Buffer was empty: reset the signal BEFORE re-checking native state so any concurrent
        // arrival either satisfies this second poll or wakes `waitSignal`.
        ResettableSignal waitSignal = _op.ReadSignal.PrepareWait();
        rc = _op.TryReadResponseBody(buffer, offset, count);
        if (rc > 0) {
          return GetCompletedReadTask(rc);
        }
        if (rc == 0) {
          _eof = true;
          _op.AbortAndRelease();
          return ZeroResultTask;
        }
        if (rc == ReadErrorOrCanceled) {
          return Task.FromException<int>(CreateReadFailureException(cancellationToken));
        }

        parked = true;
        return ReadSlowPathAsync(buffer, offset, count, waitSignal, cancellationToken);
      }

      private async Task<int> ReadSlowPathAsync(
          byte[] buffer,
          int offset,
          int count,
          ResettableSignal initialSignal,
          CancellationToken cancellationToken) {
        // Pin NativeOperationState in ActiveOperations while suspended on EventPumpLoop so GC
        // cannot collect the operation or its continuation chain for callers using
        // CancellationToken.None or a disposed send-phase CTS.
        _op.PinWaiter();
        CancellationTokenRegistration reg = default;
        bool registered = false;
        try {
          if (cancellationToken.CanBeCanceled) {
            try {
              reg = cancellationToken.Register(
                  state => ((NativeOperationState)state).AbortAndRelease(), _op);
              registered = true;
            } catch (ObjectDisposedException) {
              // If the caller's CTS was already disposed without cancelling (e.g. HttpClient's
              // send-phase CTS after ResponseHeadersRead), await waitSignal without registration.
            }
          }

          ResettableSignal waitSignal = initialSignal;
          while (true) {
            await waitSignal;

            if (Volatile.Read(ref _disposed) != 0) {
              throw new ObjectDisposedException(nameof(NativeResponseStream));
            }
            if (cancellationToken.IsCancellationRequested) {
              _op.AbortAndRelease();
              throw new OperationCanceledException(cancellationToken);
            }

            waitSignal = _op.ReadSignal.PrepareWait();
            int rc = _op.TryReadResponseBody(buffer, offset, count);
            if (rc > 0) {
              return rc;
            }
            if (rc == 0) {
              _eof = true;
              _op.AbortAndRelease();
              return 0;
            }
            if (rc == ReadErrorOrCanceled) {
              throw CreateReadFailureException(cancellationToken);
            }
          }
        } finally {
          if (registered) {
            reg.Dispose();
          }
          _op.UnpinWaiter();
          Volatile.Write(ref _reading, 0);
        }
      }

      public Task PumpAsync(
          byte[] buffer,
          int offset,
          int count,
          Action<int> onBytesRead,
          CancellationToken cancellationToken) {
        if (buffer == null) {
          throw new ArgumentNullException(nameof(buffer));
        }
        if (onBytesRead == null) {
          throw new ArgumentNullException(nameof(onBytesRead));
        }
        if (offset < 0 || count <= 0 || offset > buffer.Length || count > buffer.Length - offset) {
          throw new ArgumentOutOfRangeException();
        }
        if (Volatile.Read(ref _disposed) != 0) {
          return Task.FromException(new ObjectDisposedException(nameof(NativeResponseStream)));
        }
        if (cancellationToken.IsCancellationRequested) {
          _op.AbortAndRelease();
          return Task.FromCanceled(cancellationToken);
        }
        if (_eof) {
          return Task.CompletedTask;
        }
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0) {
          throw CreateOverlappingReadException();
        }

        return PumpCoreAsync(buffer, offset, count, onBytesRead, cancellationToken);
      }

      private async Task PumpCoreAsync(
          byte[] buffer,
          int offset,
          int count,
          Action<int> onBytesRead,
          CancellationToken cancellationToken) {
        // Run the coalesced blocking read loop on a dedicated LongRunning background thread
        // (bounded by StorageTaskScheduler.MaxConcurrentDownloads) so concurrent downloads
        // never starve small mobile ThreadPools while preserving zero EventPumpLoop wakeups,
        // zero per-chunk callbacks, and zero managed allocations inside the loop.
        // Awaiting via async Task ensures OperationCanceledException transitions the returned
        // Task to TaskStatus.Canceled rather than TaskStatus.Faulted.
        try {
          await Task.Factory.StartNew(() => {
            _op.PinWaiter();
            CancellationTokenRegistration reg = default;
            bool registered = false;
            GCHandle pin = default;
            try {
              pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
              IntPtr destPtr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
              if (cancellationToken.CanBeCanceled) {
                try {
                  reg = cancellationToken.Register(
                      state => ((NativeOperationState)state).AbortAndRelease(), _op);
                  registered = true;
                } catch (ObjectDisposedException) {
                }
              }

              while (true) {
                if (Volatile.Read(ref _disposed) != 0) {
                  throw new ObjectDisposedException(nameof(NativeResponseStream));
                }
                if (cancellationToken.IsCancellationRequested) {
                  throw new OperationCanceledException(cancellationToken);
                }

                int rc = _op.ReadResponseBodyWait(destPtr, count, NativePumpCoalesceTimeoutMs);
                if (rc > 0) {
                  onBytesRead(rc);
                  continue;
                }
                if (rc == 0) {
                  _eof = true;
                  _op.AbortAndRelease();
                  return;
                }
                if (rc == ReadWouldBlock) {
                  continue;
                }
                throw CreateReadFailureException(cancellationToken);
              }
            } catch (Exception) {
              // Every exit by exception ends the transfer, a throwing onBytesRead included:
              // stop the native operation now instead of letting it fill its buffer until the
              // stream is disposed.
              _op.AbortAndRelease();
              throw;
            } finally {
              if (pin.IsAllocated) {
                pin.Free();
              }
              if (registered) {
                reg.Dispose();
              }
              _op.UnpinWaiter();
            }
          }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
              .ConfigureAwait(false);
        } finally {
          Volatile.Write(ref _reading, 0);
        }
      }

      private Exception CreateReadFailureException(CancellationToken cancellationToken) {
        if (Volatile.Read(ref _disposed) != 0) {
          return new ObjectDisposedException(nameof(NativeResponseStream));
        }
        if (cancellationToken.IsCancellationRequested) {
          _op.AbortAndRelease();
          return new OperationCanceledException(cancellationToken);
        }
        string err = _op.GetErrorMessage();
        int errorClass = _op.GetErrorClass();
        _op.AbortAndRelease();
        string msg = string.IsNullOrEmpty(err) ? "Native HTTP response stream aborted." : err;
        if (errorClass == ErrorClassCanceled) {
          return new OperationCanceledException(msg, cancellationToken);
        }
        // Same class mapping as CreateTransportException, under the IOException a stream read
        // reports.
        Exception classException = CreateErrorClassException(errorClass, msg);
        return classException as IOException ?? new IOException(msg, classException);
      }

      public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
      }

      public override void SetLength(long value) {
        throw new NotSupportedException();
      }

      public override void Write(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
      }

      protected override void Dispose(bool disposing) {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) {
          _op.AbortAndRelease();
          GC.SuppressFinalize(this);
        }
        base.Dispose(disposing);
      }
    }
  }

  /// <summary>
  /// Inner exception of a native transport failure caused by the peer certificate or host name
  /// not verifying. Retrying cannot succeed.
  /// </summary>
  internal sealed class FirebaseHttpCertificateException :
      System.Security.Authentication.AuthenticationException {
    internal FirebaseHttpCertificateException(string message) : base(message) {
    }
  }

  /// <summary>
  /// Inner exception of a request the native transport rejected before any network I/O (bad
  /// header, method, URL scheme, content length, or proxy URL). Retrying cannot succeed.
  /// </summary>
  internal sealed class FirebaseHttpInvalidRequestException : InvalidOperationException {
    internal FirebaseHttpInvalidRequestException(string message) : base(message) {
    }
  }
}
