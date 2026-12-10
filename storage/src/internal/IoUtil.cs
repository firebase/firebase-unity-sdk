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
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Firebase.Storage.Internal {
  /// <summary>
  /// Local file and stream helpers shared by the upload and download engines.
  /// </summary>
  internal static class IoUtil {
    // Buffer size for the FileStreams the engines open (256 KB, matching ResumableDownloadTask
    // and ResumableUploadTask transfer blocks) so disk reads and writes batch cleanly without
    // per-record syscalls. Opened with useAsync: false because Mono/IL2CPP POSIX emulates async
    // FileStream I/O via ThreadPool BeginRead/BeginWrite bounces, and transfers already run on
    // background worker threads.
    internal const int FileStreamBufferSize = 256 * 1024;

    // Scratch buffer for SkipAsync: the same 256 KB block size the engines transfer in, and
    // under the 1 MB above which ArrayPool<byte>.Shared stops pooling on Unity's BCL.
    private const int SkipBufferSize = 256 * 1024;

    /// <summary>
    /// Converts a <c>file://</c> URI into a local file system path; any other input is returned
    /// unchanged.
    /// </summary>
    internal static string ResolveLocalFilePath(string filePath) {
      if (string.IsNullOrEmpty(filePath) ||
          !filePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) {
        return filePath;
      }
      try {
        // Uri.LocalPath is already unescaped; do not unescape again or literal '%' sequences
        // in filenames will be corrupted. A local file has no query or fragment, so a '?' or
        // '#' that was not escaped belongs to the file name: Uri splits the path there, and
        // the rest is put back.
        var uri = new Uri(filePath);
        return uri.LocalPath +
            Uri.UnescapeDataString(uri.Query) + Uri.UnescapeDataString(uri.Fragment);
      } catch (UriFormatException) {
        return filePath.Substring("file://".Length);
      }
    }

    /// <summary>
    /// Reads and discards up to <paramref name="count" /> bytes from a forward-only
    /// <paramref name="stream" /> through a pooled buffer, invoking <paramref name="onProgress" />
    /// (if any) after each read. Returns the number of bytes actually skipped, which is smaller
    /// than <paramref name="count" /> only if the stream ended first.
    /// </summary>
    internal static async Task<long> SkipAsync(
        Stream stream,
        long count,
        CancellationToken cancellationToken,
        Action onProgress = null) {
      long skipped = 0;
      if (count <= 0) {
        return skipped;
      }
      byte[] buffer = ArrayPool<byte>.Shared.Rent(SkipBufferSize);
      try {
        while (skipped < count) {
          int toRead = (int)Math.Min(count - skipped, buffer.Length);
          int read = await stream.ReadAsync(buffer, 0, toRead, cancellationToken)
              .ConfigureAwait(false);
          if (read <= 0) {
            break;
          }
          skipped += read;
          onProgress?.Invoke();
        }
        return skipped;
      } finally {
        ArrayPool<byte>.Shared.Return(buffer);
      }
    }
  }
}
