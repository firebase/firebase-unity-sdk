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
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Firebase.Internal;

namespace Firebase.Storage.Internal {
  /// <summary>
  /// Implements the Google Cloud Storage resumable upload protocol. A source of known length
  /// that can be re-read from an offset (byte array, file, seekable stream) is sent as one
  /// streamed request after the start request (start -> upload, finalize); any other stream is
  /// sent in adaptive chunks (start -> chunked upload with 256KB..32MB chunks -> finalize).
  /// Either way a failed request is followed by a query for the committed offset.
  /// </summary>
  internal sealed class ResumableUploadTask {
    // Chunk scaling bounds (256 KB -> 32 MB) match the Firebase Android SDK's UploadTask
    // (PREFERRED_CHUNK_SIZE, MAXIMUM_CHUNK_SIZE); retry timing comes from RetryBackoff.
    internal const int PreferredChunkSize = 256 * 1024;
    internal const int MaxChunkSize = 32 * 1024 * 1024;

    private readonly StorageReference _reference;
    private readonly Func<Stream> _streamFactory;
    private Stream _stream;
    private readonly bool _ownsStream;
    private readonly StorageMetadata _metadata;
    private readonly StorageTask _storageTask;
    private readonly UploadState _uploadState;
    private readonly TransferStateUpdater<UploadState> _transferStateUpdater;
    // Position of the stream when the upload started; server offsets are relative to this.
    private long _streamBaseOffset;
    private readonly ModuleLogger _logger;
    private readonly FirebaseApp _app;
    private readonly TimeSpan _maxRetryTime;
    private Uri _sessionUri;
    // Chunk buffer, grown as the chunk size scales up. Chunks are sequential, so one buffer per
    // upload suffices; ArrayPool<byte>.Shared would not pool anything above 1 MB on Unity's BCL.
    // The single-request path reads the source through it 256 KB at a time.
    private byte[] _chunkBuffer;
    // The caller's array for PutBytesAsync, which the single-request path writes from directly.
    private byte[] _sourceBytes;
    // Resolved local file path for PutFileAsync, enabling direct native file streaming.
    private string _localFilePath;
    // Held by a single-request body while it reads the source: the HTTP stack may still be
    // unwinding the body of an abandoned request when the next request starts, and both would
    // otherwise move _stream and fill _chunkBuffer at the same time.
    private readonly SemaphoreSlim _sourceGate = new SemaphoreSlim(1, 1);

    internal ResumableUploadTask(
        StorageReference reference,
        Stream stream,
        long totalByteCount,
        bool ownsStream,
        StorageMetadata metadata,
        IProgress<UploadState> progressHandler,
        CancellationToken cancelToken,
        Uri previousSessionUri = null,
        StorageController controller = null,
        Func<Stream> streamFactory = null) {
      _reference = Preconditions.CheckNotNull(reference, nameof(reference));
      if (streamFactory == null) {
        _stream = Preconditions.CheckNotNull(stream, nameof(stream));
        _streamBaseOffset = stream.CanSeek ? stream.Position : 0;
      } else {
        _streamFactory = streamFactory;
      }
      _ownsStream = ownsStream;
      _metadata = metadata;
      _sessionUri = previousSessionUri;
      _logger = reference.Logger;
      FirebaseStorage storage = reference.Storage;
      _app = storage?.App;
      _maxRetryTime = storage?.MaxUploadRetryTime ?? FirebaseStorage.DefaultMaxTransferRetryTime;
      _storageTask = StorageTask.CreateForTransfer(reference, cancelToken, controller);
      _uploadState = new UploadState(reference, totalByteCount, previousSessionUri);
      _transferStateUpdater = new TransferStateUpdater<UploadState>(progressHandler, _uploadState);
    }

    internal static Task<StorageMetadata> PutBytesAsync(
        StorageReference reference,
        byte[] bytes,
        MetadataChange customMetadata = null,
        IProgress<UploadState> progressHandler = null,
        CancellationToken cancelToken = default,
        Uri previousSessionUri = null,
        StorageController controller = null) {
      Preconditions.CheckNotNull(reference, nameof(reference));
      Preconditions.CheckArgument(bytes != null, "bytes cannot be null");

      var uploadTask = new ResumableUploadTask(
          reference,
          new MemoryStream(bytes, writable: false),
          bytes.Length,
          ownsStream: true,
          MetadataChange.Build(customMetadata),
          progressHandler,
          cancelToken,
          previousSessionUri,
          controller);
      uploadTask._sourceBytes = bytes;
      return uploadTask.RunAsync();
    }

    internal static Task<StorageMetadata> PutStreamAsync(
        StorageReference reference,
        Stream stream,
        MetadataChange customMetadata = null,
        IProgress<UploadState> progressHandler = null,
        CancellationToken cancelToken = default,
        Uri previousSessionUri = null,
        StorageController controller = null) {
      Preconditions.CheckNotNull(reference, nameof(reference));
      Preconditions.CheckArgument(stream != null, "stream cannot be null");

      // Note: UIHandlerAutomated.cs explicitly asserts that uploadState.TotalByteCount == -1
      // when uploading from a stream via PutStreamAsync.
      var uploadTask = new ResumableUploadTask(
          reference,
          stream,
          totalByteCount: -1,
          ownsStream: false,
          MetadataChange.Build(customMetadata),
          progressHandler,
          cancelToken,
          previousSessionUri,
          controller);
      return uploadTask.RunAsync();
    }

    internal static Task<StorageMetadata> PutFileAsync(
        StorageReference reference,
        string filePath,
        MetadataChange customMetadata = null,
        IProgress<UploadState> progressHandler = null,
        CancellationToken cancelToken = default,
        Uri previousSessionUri = null,
        StorageController controller = null) {
      Preconditions.CheckNotNull(reference, nameof(reference));
      Preconditions.CheckArgument(filePath != null, "filePath cannot be null");

      string localPath = IoUtil.ResolveLocalFilePath(filePath);
      var uploadTask = new ResumableUploadTask(
          reference,
          stream: null,
          totalByteCount: -1,
          ownsStream: true,
          MetadataChange.Build(customMetadata),
          progressHandler,
          cancelToken,
          previousSessionUri,
          controller,
          streamFactory: () => {
            if (!File.Exists(localPath)) {
              throw new FileNotFoundException($"{localPath} not found", filePath);
            }
            return new FileStream(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                IoUtil.FileStreamBufferSize,
                useAsync: false);
          });
      uploadTask._localFilePath = localPath;
      return uploadTask.RunAsync();
    }

    internal Task<StorageMetadata> RunAsync() {
      return _storageTask.RunTransferAsync(
          () => {
            StorageHttpClient.EnsureObjectReference(_reference, "Upload");
            return StorageTaskScheduler.RunUploadAsync(
                slot => {
                  _storageTask.Slot = slot;
                  return ExecuteUploadAsync();
                },
                _storageTask.CancellationToken);
          },
          onCanceled: FireAndForgetCancelSession,
          cleanupAsync: () => {
            if (_ownsStream && _stream != null) {
              try {
                _stream.Dispose();
              } catch (Exception) {
              }
            }
            return _transferStateUpdater.FlushAsync();
          });
    }

    private async Task<StorageMetadata> ExecuteUploadAsync() {
      _storageTask.ThrowIfCanceled();
      if (_stream == null && _streamFactory != null) {
        _stream = _streamFactory();
        _streamBaseOffset = _stream.CanSeek ? _stream.Position : 0;
        if (_stream.CanSeek) {
          _uploadState.TotalByteCount = Math.Max(0, _stream.Length - _streamBaseOffset);
        }
      }
      _storageTask.TransitionToInProgress();

      // The retry budget measures time spent failing, not wall-clock time (see RetryBackoff), and
      // is reset whenever a chunk commits or a pause ends, so a slow but healthy upload (or a long
      // pause) never exhausts MaxUploadRetryTime on its own.
      var backoff = new RetryBackoff(_maxRetryTime);
      long bytesUploaded = 0;

      if (_sessionUri == null) {
        _sessionUri = await StartSessionAsync(backoff).ConfigureAwait(false);
        _uploadState.UploadSessionUri = _sessionUri;
        _logger.LogMessage(LogLevel.Debug, $"Started resumable upload session {_sessionUri}");
        ReportProgress();
      } else {
        _logger.LogMessage(LogLevel.Debug, $"Resuming upload session {_sessionUri}");
        SessionQueryResult queryResult = await QuerySessionAsync(backoff).ConfigureAwait(false);
        if (queryResult.IsFinal) {
          // The previous session already finished; report its size and hand back its metadata.
          StorageMetadata completedMetadata = await ResolveFinalizedMetadataAsync(
              queryResult.ResponseBody).ConfigureAwait(false);
          _uploadState.BytesTransferred = queryResult.ServerOffset > 0
              ? queryResult.ServerOffset
              : Math.Max(completedMetadata?.SizeBytes ?? 0, _uploadState.TotalByteCount);
          return Complete(completedMetadata);
        }
        bytesUploaded = await AdvanceStreamToOffsetAsync(0, queryResult.ServerOffset)
            .ConfigureAwait(false);
        if (bytesUploaded < queryResult.ServerOffset) {
          throw new StorageException(
              StorageException.ErrorUnknown,
              0,
              "Upload stream ended before reaching the server-reported offset.");
        }
        _uploadState.BytesTransferred = bytesUploaded;
        ReportProgress();
      }

      if (_stream.CanSeek) {
        // The length is known and the source can be re-read from any offset, so everything that
        // is left goes out as one request.
        return await UploadRemainderAsync(
            backoff, bytesUploaded, Math.Max(0, _stream.Length - _streamBaseOffset))
            .ConfigureAwait(false);
      }

      int currentChunkSize = PreferredChunkSize;
      byte[] lookaheadByte = new byte[1];
      bool hasLookahead = false;
      bool reachedEof = false;
      bool syncFileRead = _stream is FileStream;

      while (true) {
        byte[] buffer = GetChunkBuffer(currentChunkSize);
        int bytesInChunk = 0;
        long chunkStartOffset = bytesUploaded;

        {
          if (hasLookahead) {
            buffer[0] = lookaheadByte[0];
            bytesInChunk = 1;
            hasLookahead = false;
          }
          while (bytesInChunk < currentChunkSize && !reachedEof) {
            int read;
            if (syncFileRead) {
              _storageTask.ThrowIfCanceled();
              read = _stream.Read(buffer, bytesInChunk, currentChunkSize - bytesInChunk);
            } else {
              read = await _stream.ReadAsync(
                  buffer,
                  bytesInChunk,
                  currentChunkSize - bytesInChunk,
                  _storageTask.CancellationToken).ConfigureAwait(false);
            }
            if (read <= 0) {
              reachedEof = true;
              break;
            }
            bytesInChunk += read;
          }
          if (!reachedEof) {
            if (bytesInChunk == currentChunkSize) {
              // Peek one byte so a stream of unknown length can mark its last chunk as final.
              int peekRead;
              if (syncFileRead) {
                _storageTask.ThrowIfCanceled();
                peekRead = _stream.Read(lookaheadByte, 0, 1);
              } else {
                peekRead = await _stream.ReadAsync(
                    lookaheadByte, 0, 1, _storageTask.CancellationToken).ConfigureAwait(false);
              }
              if (peekRead <= 0) {
                reachedEof = true;
              } else {
                hasLookahead = true;
              }
            }
          }
        }

        bool isFinalChunk = reachedEof && !hasLookahead;
        int offsetWithinBuffer = 0;
        StorageException offsetMismatchError = null;

        // Send the buffered chunk, in slices of at most currentChunkSize, with retry, pause/resume
        // and server offset recovery. Every non-final slice is a multiple of 256 KB: the buffer
        // was filled to a 256 KB * 2^n size and the server only ever commits whole 256 KB units.
        while (true) {
          int bytesToSend = Math.Min(bytesInChunk - offsetWithinBuffer, currentChunkSize);
          bool sliceIsFinal = isFinalChunk && offsetWithinBuffer + bytesToSend == bytesInChunk;
          long uploadOffset = chunkStartOffset + offsetWithinBuffer;
          string uploadCommand = sliceIsFinal
              ? (bytesToSend > 0 ? "upload, finalize" : "finalize")
              : "upload";
          string responseBody = null;
          string uploadStatus = null;
          bool offsetMismatch = false;

          bool sent = await _storageTask.RunAttemptAsync(
              async watchdog => {
                HttpResponseMessage response;
                using (var request = new HttpRequestMessage(HttpMethod.Post, _sessionUri)) {
                  await StorageHttpClient.SetStorageRequestHeaders(request, _app).ConfigureAwait(false);
                  request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
                  request.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", uploadCommand);
                  request.Headers.TryAddWithoutValidation(
                      "X-Goog-Upload-Offset", uploadOffset.ToString());
                  request.Content = new WatchdogByteArrayContent(
                      buffer, offsetWithinBuffer, bytesToSend, watchdog);
                  response = await StorageHttpClient.Client.SendAsync(
                      request, HttpCompletionOption.ResponseContentRead, watchdog.Token)
                      .ConfigureAwait(false);
                }
                int statusCode = (int)response.StatusCode;
                _logger.LogMessage(LogLevel.Verbose,
                    $"Upload {uploadCommand} offset={uploadOffset} bytes={bytesToSend} -> {statusCode}");
                if (StorageHttpClient.IsSuccessOrResumeIncomplete(statusCode)) {
                  responseBody = await StorageHttpClient.ReadResponseContentSafeAsync(response)
                      .ConfigureAwait(false);
                  uploadStatus = StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-Status");
                  response.Dispose();
                  return;
                }
                StorageException error = await StorageHttpClient.CreateExceptionAsync(
                    response, watchdog.Token).ConfigureAwait(false);
                if (statusCode == 400 && offsetMismatchError == null) {
                  // A 400 can mean the server committed more of an aborted chunk than we think;
                  // re-synchronize with one query before treating it as fatal.
                  offsetMismatchError = error;
                  offsetMismatch = true;
                  return;
                }
                throw error;
              },
              backoff,
              _logger,
              $"Upload chunk at offset {uploadOffset}").ConfigureAwait(false);

          if (sent && !offsetMismatch) {
            bytesUploaded = uploadOffset + bytesToSend;
            _uploadState.BytesTransferred = bytesUploaded;
            ReportProgress();
            backoff.Reset();
            offsetMismatchError = null;
            if (sliceIsFinal ||
                string.Equals(uploadStatus, "final", StringComparison.OrdinalIgnoreCase)) {
              return await CompleteAsync(responseBody).ConfigureAwait(false);
            }
            // Slice committed; scale the chunk size up towards MaxChunkSize (32 MB).
            offsetWithinBuffer += bytesToSend;
            currentChunkSize = Math.Min(currentChunkSize * 2, MaxChunkSize);
            if (offsetWithinBuffer >= bytesInChunk) {
              break;
            }
            continue;
          }

          if (!sent) {
            // The attempt failed or was paused: drop back to 256 KB slices so a flaky link does
            // not keep timing out on 32 MB payloads.
            currentChunkSize = PreferredChunkSize;
          }

          // Ask the server how much it has committed and continue from there.
          SessionQueryResult recovery = await QuerySessionAsync(backoff).ConfigureAwait(false);
          if (recovery.IsFinal) {
            bytesUploaded = chunkStartOffset + bytesInChunk;
            _uploadState.BytesTransferred = bytesUploaded;
            return await CompleteAsync(recovery.ResponseBody).ConfigureAwait(false);
          }
          if (offsetMismatch && recovery.ServerOffset == uploadOffset) {
            // The offsets agree, so the 400 was a genuine rejection.
            throw offsetMismatchError;
          }

          _logger.LogMessage(LogLevel.Debug,
              $"Server reports {recovery.ServerOffset} bytes received; resynchronizing.");
          offsetWithinBuffer = await SynchronizeBufferOrStreamAsync(
              chunkStartOffset,
              bytesInChunk,
              hasLookahead,
              recovery.ServerOffset).ConfigureAwait(false);
          _uploadState.BytesTransferred = recovery.ServerOffset;
          ReportProgress();
          if (offsetWithinBuffer < 0) {
            // The stream was repositioned to the server offset; refill from there.
            bytesUploaded = recovery.ServerOffset;
            hasLookahead = false;
            reachedEof = false;
            break;
          }
          if (offsetWithinBuffer == bytesInChunk && !isFinalChunk) {
            // The server already has this whole chunk; move on to the next one.
            bytesUploaded = recovery.ServerOffset;
            break;
          }
        }
      }
    }

    // Known-length path: sends everything from bytesUploaded up to totalLength as one streamed
    // "upload, finalize" request. If that request fails, stalls or is cut short by a pause, asks
    // the server how much it committed and sends one more request for the remainder.
    private async Task<StorageMetadata> UploadRemainderAsync(
        RetryBackoff backoff,
        long bytesUploaded,
        long totalLength) {
      StorageException offsetMismatchError = null;
      while (true) {
        long uploadOffset = bytesUploaded;
        long bytesToSend = totalLength - uploadOffset;
        string uploadCommand = bytesToSend > 0 ? "upload, finalize" : "finalize";
        string responseBody = null;
        bool offsetMismatch = false;
        Exception sourceError = null;

        bool sent = await _storageTask.RunAttemptAsync(
            async watchdog => {
              HttpResponseMessage response;
              // Cancelled by the watchdog (stall, pause, cancel) or by the body itself when
              // reading the source fails.
              using (var abort = CancellationTokenSource.CreateLinkedTokenSource(watchdog.Token))
              using (var request = new HttpRequestMessage(HttpMethod.Post, _sessionUri)) {
                await StorageHttpClient.SetStorageRequestHeaders(request, _app).ConfigureAwait(false);
                request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
                request.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", uploadCommand);
                request.Headers.TryAddWithoutValidation(
                    "X-Goog-Upload-Offset", uploadOffset.ToString());
                var content = new SourceContent(this, uploadOffset, bytesToSend, watchdog, abort);
                request.Content = content;
                try {
                  response = await StorageHttpClient.Client.SendAsync(
                      request, HttpCompletionOption.ResponseContentRead, abort.Token)
                      .ConfigureAwait(false);
                } catch (Exception) when (content.SourceError != null) {
                  // Reading the source failed. The HTTP stack reports the aborted body as a
                  // cancellation or wraps the error in an HttpRequestException, both of which
                  // the retry step would absorb; this is a local error, so rethrow it below.
                  sourceError = content.SourceError;
                  return;
                }
              }
              int statusCode = (int)response.StatusCode;
              _logger.LogMessage(LogLevel.Verbose,
                  $"Upload {uploadCommand} offset={uploadOffset} bytes={bytesToSend} -> {statusCode}");
              if (StorageHttpClient.IsSuccessOrResumeIncomplete(statusCode)) {
                responseBody = await StorageHttpClient.ReadResponseContentSafeAsync(response)
                    .ConfigureAwait(false);
                string uploadStatus =
                    StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-Status");
                string sizeReceived =
                    StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-Size-Received");
                response.Dispose();
                if (!string.Equals(uploadStatus, "final", StringComparison.OrdinalIgnoreCase)) {
                  // Accepted, but the object does not exist yet (the server holds fewer bytes
                  // than were sent, or did not act on the finalize). Counted as a failed attempt:
                  // the query below finds the committed offset, and the retry budget bounds a
                  // server that never finalizes.
                  throw new IOException(
                      $"The server answered HTTP {statusCode} without finalizing the upload " +
                      $"(X-Goog-Upload-Status: {uploadStatus ?? "none"}).");
                }
                if (long.TryParse(sizeReceived, out long finalSize) && finalSize != totalLength) {
                  throw new StorageException(
                      StorageException.ErrorUnknown,
                      statusCode,
                      $"The server finalized the upload with {finalSize} bytes; the source has " +
                      $"{totalLength}.");
                }
                return;
              }
              StorageException error = await StorageHttpClient.CreateExceptionAsync(response)
                  .ConfigureAwait(false);
              if (statusCode == 400 && offsetMismatchError == null) {
                // A 400 can mean the server committed more of an aborted request than we think;
                // re-synchronize with one query before treating it as fatal.
                offsetMismatchError = error;
                offsetMismatch = true;
                return;
              }
              throw error;
            },
            backoff,
            _logger,
            $"Upload at offset {uploadOffset}").ConfigureAwait(false);

        if (sourceError != null) {
          ExceptionDispatchInfo.Capture(sourceError).Throw();
        }
        if (sent && !offsetMismatch) {
          _uploadState.BytesTransferred = totalLength;
          return await CompleteAsync(responseBody).ConfigureAwait(false);
        }

        // Ask the server how much it has committed and send the remainder from there.
        SessionQueryResult recovery = await QuerySessionAsync(backoff).ConfigureAwait(false);
        if (recovery.IsFinal) {
          _uploadState.BytesTransferred = totalLength;
          return await CompleteAsync(recovery.ResponseBody).ConfigureAwait(false);
        }
        if (offsetMismatch && recovery.ServerOffset == uploadOffset) {
          // The offsets agree, so the 400 was a genuine rejection.
          throw offsetMismatchError;
        }
        if (recovery.ServerOffset > totalLength) {
          throw new StorageException(
              StorageException.ErrorUnknown,
              0,
              "Upload stream ended before reaching the server-reported offset.");
        }

        _logger.LogMessage(LogLevel.Debug,
            $"Server reports {recovery.ServerOffset} bytes received; resynchronizing.");
        if (recovery.ServerOffset > uploadOffset) {
          // The request delivered bytes before it ended, so the link works: forget earlier
          // failures, as the chunked path does when a chunk commits.
          backoff.Reset();
          if (!offsetMismatch) {
            offsetMismatchError = null;
          }
        }
        bytesUploaded = recovery.ServerOffset;
      }
    }

    // Progress of the single-request path, reported as bytes leave: handed to the network on
    // the native transport, or written to the request when using a custom test handler. It only
    // moves forward: after a resync to a lower committed offset the reported value holds until
    // the upload passes it again.
    private void ReportBytesWritten(long bytesWritten) {
      if (bytesWritten > _uploadState.BytesTransferred) {
        _uploadState.BytesTransferred = bytesWritten;
        ReportProgress();
      }
    }

    private byte[] GetChunkBuffer(int size) {
      if (_chunkBuffer == null || _chunkBuffer.Length < size) {
        _chunkBuffer = new byte[size];
      }
      return _chunkBuffer;
    }

    private async Task<Uri> StartSessionAsync(RetryBackoff backoff) {
      string bucketObjectsUrl = StorageHttpClient.GetBucketObjectsUrl(_reference);
      string startUrl = $"{bucketObjectsUrl}?name=" +
          $"{StoragePath.EscapePath(_reference.StoragePath.ObjectPath)}&uploadType=resumable";

      string contentType = !string.IsNullOrEmpty(_metadata?.ContentType)
          ? _metadata.ContentType
          : "application/octet-stream";
      string metadataJson = _metadata?.ToJson();
      if (string.IsNullOrEmpty(metadataJson)) {
        metadataJson = "{}";
      }

      using (HttpResponseMessage response = await StorageHttpClient.SendAsync(
          _storageTask,
          async () => {
            var request = new HttpRequestMessage(HttpMethod.Post, startUrl);
            await StorageHttpClient.SetStorageRequestHeaders(request, _app).ConfigureAwait(false);
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "start");
            request.Headers.TryAddWithoutValidation(
                "X-Goog-Upload-Header-Content-Type",
                contentType);
            if (_uploadState.TotalByteCount >= 0) {
              request.Headers.TryAddWithoutValidation(
                  "X-Goog-Upload-Header-Content-Length",
                  _uploadState.TotalByteCount.ToString());
            }
            request.Content = new StringContent(metadataJson, Encoding.UTF8, "application/json");
            return request;
          },
          backoff,
          HttpCompletionOption.ResponseContentRead,
          _logger,
          "Upload session start").ConfigureAwait(false)) {
        string uploadUrl = StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-URL");
        if (string.IsNullOrEmpty(uploadUrl)) {
          throw new StorageException(
              StorageException.ErrorUnknown,
              (int)response.StatusCode,
              "Resumable upload start response did not include an X-Goog-Upload-URL header.");
        }
        return new Uri(uploadUrl);
      }
    }

    private struct SessionQueryResult {
      public long ServerOffset;
      public bool IsFinal;
      public string ResponseBody;
    }

    // Asks the server how many bytes of the session it has committed, retrying within backoff.
    private async Task<SessionQueryResult> QuerySessionAsync(RetryBackoff backoff) {
      using (HttpResponseMessage response = await StorageHttpClient.SendAsync(
          _storageTask,
          async () => {
            var request = new HttpRequestMessage(HttpMethod.Post, _sessionUri);
            await StorageHttpClient.SetStorageRequestHeaders(request, _app).ConfigureAwait(false);
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "query");
            request.Content = new ByteArrayContent(Array.Empty<byte>());
            return request;
          },
          backoff,
          HttpCompletionOption.ResponseContentRead,
          _logger,
          "Upload session query").ConfigureAwait(false)) {
        string body = await StorageHttpClient.ReadResponseContentSafeAsync(response)
            .ConfigureAwait(false);
        string uploadStatus = StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-Status");
        bool isFinal = string.Equals(uploadStatus, "final", StringComparison.OrdinalIgnoreCase);
        if (!long.TryParse(
                StorageHttpClient.GetHeaderFirstValue(response, "X-Goog-Upload-Size-Received"),
                out long serverOffset) || serverOffset < 0) {
          if (!isFinal) {
            throw new StorageException(
                StorageException.ErrorUnknown,
                (int)response.StatusCode,
                "Resumable upload query response did not include a valid " +
                "X-Goog-Upload-Size-Received header.");
          }
          serverOffset = 0;
        }
        return new SessionQueryResult {
          ServerOffset = serverOffset,
          IsFinal = isFinal,
          ResponseBody = body
        };
      }
    }

    private async Task<StorageMetadata> ResolveFinalizedMetadataAsync(string responseBody) {
      if (!string.IsNullOrEmpty(responseBody)) {
        return StorageMetadata.FromJson(responseBody, _reference);
      }
      return await StorageHttpClient.GetMetadataAsync(
          _reference,
          _storageTask.CancellationToken).ConfigureAwait(false);
    }

    // Publishes the finalized metadata to the progress handler and completes the task.
    private StorageMetadata Complete(StorageMetadata metadata) {
      _uploadState.Metadata = metadata;
      ReportProgress();
      _storageTask.MarkCompleted();
      return metadata;
    }

    private async Task<StorageMetadata> CompleteAsync(string finalizeResponseBody) {
      return Complete(await ResolveFinalizedMetadataAsync(finalizeResponseBody).ConfigureAwait(false));
    }

    // Repositions the upload after the server reported serverOffset committed bytes. Returns the
    // offset within the current chunk buffer to resume from, or -1 if the stream itself was moved
    // to serverOffset and the chunk must be refilled.
    private async Task<int> SynchronizeBufferOrStreamAsync(
        long chunkStartOffset,
        int bytesInChunk,
        bool hasLookahead,
        long serverOffset) {
      if (serverOffset >= chunkStartOffset && serverOffset <= chunkStartOffset + bytesInChunk) {
        return (int)(serverOffset - chunkStartOffset);
      }
      long currentStreamOffset = chunkStartOffset + bytesInChunk + (hasLookahead ? 1 : 0);
      if (serverOffset >= currentStreamOffset) {
        long reachedOffset = await AdvanceStreamToOffsetAsync(currentStreamOffset, serverOffset)
            .ConfigureAwait(false);
        if (reachedOffset < serverOffset) {
          throw new StorageException(
              StorageException.ErrorUnknown,
              0,
              "Upload stream ended before reaching the server-reported offset.");
        }
        return -1;
      }
      throw new StorageException(
          StorageException.ErrorUnknown,
          0,
          "Cannot rewind non-seekable upload stream to earlier server offset.");
    }

    // Moves the stream to targetOffset (seeking when possible, otherwise reading forward) and
    // returns the offset actually reached, which is smaller than targetOffset only if the stream
    // is shorter than the server-committed data.
    private async Task<long> AdvanceStreamToOffsetAsync(long currentOffset, long targetOffset) {
      if (_stream.CanSeek) {
        if (targetOffset < 0) {
          return currentOffset;
        }
        long reachable = Math.Min(targetOffset, Math.Max(0, _stream.Length - _streamBaseOffset));
        _stream.Seek(_streamBaseOffset + reachable, SeekOrigin.Begin);
        return reachable;
      }
      if (targetOffset <= currentOffset) {
        return currentOffset;
      }
      return currentOffset + await IoUtil.SkipAsync(
          _stream,
          targetOffset - currentOffset,
          _storageTask.CancellationToken).ConfigureAwait(false);
    }

    // Best-effort "cancel" of the resumable session so the server discards the partial object.
    private void FireAndForgetCancelSession() {
      Uri sessionUri = _sessionUri;
      if (sessionUri == null) {
        return;
      }
      _ = Task.Run(async () => {
        try {
          using (var timeout = new CancellationTokenSource(StallWatchdog.StallTimeout))
          using (var request = new HttpRequestMessage(HttpMethod.Post, sessionUri)) {
            await StorageHttpClient.SetStorageRequestHeaders(request, _app).ConfigureAwait(false);
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
            request.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "cancel");
            request.Content = new ByteArrayContent(Array.Empty<byte>());
            using (await StorageHttpClient.Client.SendAsync(request, timeout.Token)
                .ConfigureAwait(false)) {
            }
          }
        } catch (Exception) {
        }
      });
    }

    private void ReportProgress() {
      _transferStateUpdater.Report();
    }

    /// <summary>
    /// Request body of the single-request path: <c>count</c> bytes of the source starting at
    /// upload offset <c>offset</c>, streamed into the request 256 KB at a time (written straight
    /// from the caller's array for PutBytesAsync) rather than buffered. Like
    /// <see cref="WatchdogByteArrayContent" /> it notifies the <see cref="StallWatchdog" /> as
    /// the body goes out, and it reports progress at the same points: on the native transport
    /// when the transport reports bytes handed to the network (file and streamed bodies alike),
    /// or after each slice written when using a non-native test handler (progress after every
    /// 256 KB).
    /// </summary>
    private sealed class SourceContent : HttpContent, INativeFileUploadContent {
      private readonly ResumableUploadTask _owner;
      private readonly long _offset;
      private readonly long _count;
      private readonly StallWatchdog _watchdog;
      private readonly CancellationTokenSource _abort;
      private readonly CancellationToken _token;
      // Set by the first report from the native transport, which arrives before the first write.
      private volatile bool _transportReportsProgress;
      // Held to change _readingSource, and to touch the watchdog from a transport report: a
      // report must not re-arm the watchdog while it is suspended for a read of the source.
      private readonly object _watchdogLock = new object();
      private bool _readingSource;

      internal SourceContent(
          ResumableUploadTask owner,
          long offset,
          long count,
          StallWatchdog watchdog,
          CancellationTokenSource abort) {
        _owner = owner;
        _offset = offset;
        _count = count;
        _watchdog = watchdog;
        _abort = abort;
        _token = abort.Token;
      }

      string INativeFileUploadContent.FilePath => _owner._localFilePath;
      long INativeFileUploadContent.Offset => _offset;
      long INativeFileUploadContent.Length => _count;

      void INativeUploadProgress.OnNativeBytesSent(long bytesSent) {
        _transportReportsProgress = true;
        lock (_watchdogLock) {
          if (!_readingSource) {
            _watchdog.Touch();
          }
        }
        _owner.ReportBytesWritten(_offset + bytesSent);
      }

      /// <summary>
      /// The error that reading the caller's stream or file raised, if any. It is a local
      /// failure and must reach the caller as is, never be retried as a transport failure.
      /// </summary>
      internal Exception SourceError { get; private set; }

      protected override async Task SerializeToStreamAsync(
          Stream stream,
          TransportContext context) {
        await _owner._sourceGate.WaitAsync(_token).ConfigureAwait(false);
        try {
          long sent = 0;
          while (sent < _count) {
            int pieceSize = (int)Math.Min(PreferredChunkSize, _count - sent);
            byte[] piece = _owner._sourceBytes;
            int pieceStart = 0;
            if (piece != null) {
              pieceStart = (int)(_offset + sent);
            } else {
              piece = _owner.GetChunkBuffer(pieceSize);
              await ReadSourceAsync(piece, _offset + sent, pieceSize).ConfigureAwait(false);
            }
            for (int written = 0; written < pieceSize;) {
              int slice = Math.Min(WatchdogByteArrayContent.SliceSize, pieceSize - written);
              await stream.WriteAsync(piece, pieceStart + written, slice, _token)
                  .ConfigureAwait(false);
              written += slice;
              if (!_transportReportsProgress) {
                _watchdog.Touch();
              }
            }
            sent += pieceSize;
            if (!_transportReportsProgress) {
              _owner.ReportBytesWritten(_offset + sent);
            }
          }
        } finally {
          _owner._sourceGate.Release();
        }
      }

      // Fills buffer with the count source bytes at upload offset sourceOffset. The watchdog is
      // suspended meanwhile, so a slow source is never mistaken for a stalled connection.
      private async Task ReadSourceAsync(byte[] buffer, long sourceOffset, int count) {
        Stream source = _owner._stream;
        lock (_watchdogLock) {
          _readingSource = true;
          _watchdog.Disarm();
        }
        try {
          // Each request starts at its own offset, and the HTTP stack may ask for the body again.
          long position = _owner._streamBaseOffset + sourceOffset;
          if (source.Position != position) {
            source.Seek(position, SeekOrigin.Begin);
          }
          for (int filled = 0; filled < count;) {
            int read = source is FileStream
                ? source.Read(buffer, filled, count - filled)
                : await source.ReadAsync(
                    buffer, filled, count - filled, _owner._storageTask.CancellationToken)
                    .ConfigureAwait(false);
            if (read <= 0) {
              throw new StorageException(
                  StorageException.ErrorUnknown,
                  0,
                  "Upload stream ended before reaching its reported length.");
            }
            filled += read;
          }
        } catch (Exception ex) {
          SourceError = ex;
          try {
            // Abort the request: MonoWebRequestHandler would otherwise leave it half sent on
            // its connection when the body ends early.
            _abort.Cancel();
          } catch (ObjectDisposedException) {
          }
          throw;
        } finally {
          lock (_watchdogLock) {
            _readingSource = false;
            _watchdog.Touch();
          }
        }
      }

      protected override bool TryComputeLength(out long length) {
        length = _count;
        return true;
      }
    }
  }
}
