namespace Firebase.Sample.Storage {
  using Firebase;
  using Firebase.Extensions;
  using Firebase.Storage;
  using System;
  using System.Collections;
  using System.Collections.Generic;
  using System.IO;
  using System.Text;
  using System.Threading.Tasks;
  using UnityEngine;

  // An automated version of the UIHandler that runs tests on Firebase Storage.
  public partial class UIHandlerAutomated : UIHandler {
    // Delegate which validates a completed task.
    delegate Task TaskValidationDelegate(Task task);

    private Firebase.Sample.AutomatedTestRunner testRunner;

#if !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
    // Storage bucket (without the scheme) extracted from MyStorageBucket.
    private string storageBucket;
    // Manually create the default app on desktop so that it's possible to specify the storage bucket.
    private FirebaseApp defaultApp;
#endif  // !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR

    // Metadata to upload to the test file.
    private string METADATA_STRING_NON_CUSTOM_ONLY =
      "CacheControl=no-cache\n" +
      "ContentLanguage=en\n";

    // Expected metadata if expectedMetadataTestMode is set to MetadataTestMode.Both and
    // MetadataTestMode.NonCustomOnly
    private string EXPECTED_METADATA_CACHE_CONTROL = "no-cache";
    private string EXPECTED_METADATA_CONTENT_LANGUAGE = "en";

    private string METADATA_STRING_CUSTOM_ONLY =
      "this=is\n" +
      "just=a\n" +
      "set=of\n" +
      "test=metadata\n";

    // Expected custom metadata, if expectedMetadataTestMode is set to MetadataTestMode.Both and
    // MetadataTestMode.CustomOnly
    private Dictionary<string, string> EXPECTED_CUSTOM_METADATA = new Dictionary<string, string> {
      {"this", "is"},
      {"just", "a"},
      {"set", "of"},
      {"test", "metadata"}
    };

    private enum MetadataTestMode : byte {
      Both,             // Change both custom and non-custom metadata
      CustomOnly,       // Change only custom metadata
      NonCustomOnly,    // Change only non-custom metadata
      None,             // Change no metadata
    };

    // X is replaced in this string with a different character per line.
    private string FILE_LINE = "X: a relatively large file with lots of evil exs\n";
    // File to upload (created from FILE_LINE).
    private string LARGE_FILE_CONTENTS;
    // Path to the file.
    private string LARGE_FILE_PATH = "this_is_a/test_path/to_a/large_text_file.txt";
    // Small file contents.
    private string SMALL_FILE_CONTENTS = "this is a small text file";
    // Path to a small file.
    private string SMALL_FILE_PATH = "this_is_a/test_path/to_a/small_text_file.txt";
    // Path to a metadata testing file.
    private string METADATA_TEST_FILE_PATH = "this_is_a/test_path/to_a/metadata_test_file.txt";
    // Path to non-existant file.
    private string NON_EXISTANT_FILE_PATH = "this_is_a/path_to_a/non_existant_file.txt";
    // Time to wait before canceling an operation.
    private float CANCELATION_DELAY_SECONDS = 0.05f;

    // Content type for text file uploads
    const string ContentTypePlainText = "text/plain";

    // Expected total file size in bytes during upload / download.
    private int expectedFileSize;
    // Expected storage reference during upload / download.
    private StorageReference expectedStorageReference;
    // Expected metadata test mode (none, non-customized only, customized only or both)
    private MetadataTestMode expectedMetadataTestMode;
    // Expected metadata value for CacheControl
    private string expectedMetadataCacheControlValue;
    // Expected metadata value for ContentLanguage
    private string expectedMetadataCacheContentLanguageValue;
    // Expected custom metadata
    private Dictionary<string, string> expectedCustomMetadata;

    // Number of upload / download progress updates.
    private int progressUpdateCount;
    // Class for forcing code to run on the main thread.
    private MainThreadDispatcher mainThreadDispatcher;

    // When set to true, each download or upload callback will throw an exception.
    private bool throwExceptionsInProgressCallbacks = false;

    protected override void Start() {
      mainThreadDispatcherThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
      ConfigureChaosEnvironment();
      // Set the list of tests to run, note this is done at Start since they are
      // non-static.
      Func<Task>[] tests = {
        TestCreateDestroy,
        TestCreateDestroyRace,
        TestStorageReferenceNavigation,
        TestUrl,
        TestGetReference,
        TestGetStorageInvalidUris,
        TestGetStorageWrongBucket,
        TestUploadBytesLargeFile,
        TestUploadBytesSmallFile,
        TestUploadBytesSmallFileWithNoMetadata,
        TestUploadBytesSmallFileWithNonCustomOnlyMetadata,
        TestUploadBytesSmallFileWithCustomOnlyMetadata,
        TestUploadBytesSmallFileWithBothMetadata,
        TestUploadBytesSmallFileThenUpdateMetadata,
        TestUploadStreamLargeFile,
        TestUploadStreamSmallFile,
        TestUploadFromFileLargeFile,
        TestUploadFromFileSmallFile,
        TestUploadFromNonExistantFile,
        TestUploadBytesWithCancelation,
        TestUploadStreamWithCancelation,
        TestUploadFromFileWithCancelation,
        TestUploadSmallFileGetDownloadUrl,
        TestGetDownloadUrlNonExistantFile,
        TestUploadSmallFileGetMetadata,
        TestGetMetadataNonExistantFile,
        TestUploadSmallFileAndDelete,
        TestDeleteNonExistantFile,
        TestDownloadNonExistantFile,
        TestUploadSmallFileAndDownload,
        TestUploadSmallFileAndDownloadWithProgressExceptions,
        TestUploadLargeFileAndDownload,
        TestUploadLargeFileAndDownloadWithCancelation,
        TestUploadSmallFileAndDownloadUsingStreamCallback,
        TestUploadLargeFileAndDownloadUsingStreamCallback,
        TestUploadLargeFileAndDownloadUsingStreamCallbackWithCancelation,
        TestUploadSmallFileAndDownloadToFile,
        TestUploadLargeFileAndDownloadToFile,
        TestUploadLargeFileAndDownloadToFileWithCancelation,
        TestList,
        TestUploadSessionUriAndResume,
        TestUploadPartialSessionResume,
        TestDownloadIntoSmallBuffer,
        TestGetStreamAsyncDirect,
        TestRealMidTransferCancelation,
        TestConcurrentTransfersThrottling,
        TestRootReferenceRejected,
        TestDeleteCustomMetadataAndClearStandardFields,
        TestUndisposedGetStreamAsyncDoesNotStarveDownloads,
        TestUploadSeekableStreamFromNonZeroPosition,
        TestGetFileAsyncPreservesExistingFileOnFailure,
        TestUploadMultiChunkAdaptiveAndDownload,
        TestUploadBytesSingleRequestAndDownload,
        TestUploadFileSingleRequest,
        TestUploadSeekableStreamSingleRequest,
        TestUploadSingleRequestSessionResume,
        TestUploadZeroLength,
        TestControllerPauseResumeUpload,
        TestControllerPauseResumeDownload,
        TestControllerCancelUpload,
        TestControllerPauseBeforeStart,
        TestPausedTransfersDoNotBlockOthers,
      };

      if (ChaosEnabled) {
        // Network-chaos scenarios (see UIHandlerChaos.cs) replace the regular suite; they are
        // long-running and must not be retried.
        tests = ChaosTests();
      }
      testRunner = AutomatedTestRunner.CreateTestRunner(
        testsToRun: tests,
        logFunc: DebugLog,
        maxAttempts: ChaosEnabled ? 1 : 3
      );
      if (ChaosEnabled) {
        testRunner.TestTimeoutSeconds = 1200.0f;
      }

      mainThreadDispatcher = gameObject.AddComponent<MainThreadDispatcher>();
      if (mainThreadDispatcher == null) {
        Debug.LogError("Could not create MainThreadDispatcher component!");
        return;
      }

      Debug.Log("NOTE: Some API calls report failures using UnityEngine.Debug.LogError which will " +
                "pause execution in the editor when 'Error Pause' in the console window is " +
                "enabled.  `Error Pause` should be disabled to execute this test.");

      var largeFileSize = 512 * 1024;
      int repeatedLines = largeFileSize / FILE_LINE.Length;
      int partialLineLength = largeFileSize % FILE_LINE.Length;
      var builder = new StringBuilder();
      for (int i = 0; i < repeatedLines; ++i) {
        builder.Append(FILE_LINE.Replace('X', (i % 10).ToString()[0]));
      }
      builder.Append(FILE_LINE.Substring(0, partialLineLength));
      LARGE_FILE_CONTENTS = builder.ToString();

      UIEnabled = false;
      base.Start();
    }

    // Create the default FirebaseApp on non-mobile platforms.
    private void CreateDefaultApp() {
#if !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
      defaultApp = FirebaseApp.Create(new AppOptions { StorageBucket = storageBucket });
      Debug.Log(String.Format("Default app created with storage bucket {0}",
                              defaultApp.Options.StorageBucket));
#endif  // !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
    }

    // Remove all reference to the default FirebaseApp.
    private void DestroyDefaultApp() {
#if !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
      defaultApp = null;
#endif  // !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
    }

    protected override void InitializeFirebase() {
#if !(UNITY_IOS || UNITY_TVOS || UNITY_ANDROID) || UNITY_EDITOR
      // Without the CI secret patched in, fall back to the bucket from google-services(-desktop).json.
      storageBucket = MyStorageBucket.StartsWith("gs://")
          ? (new Uri(MyStorageBucket)).Host
          : FirebaseApp.DefaultInstance.Options.StorageBucket;
#endif
      CreateDefaultApp();
      base.InitializeFirebase();
      ConfigureChaosStorage(FirebaseStorage.DefaultInstance);
    }

    // Passes along the update call to automated test runner.
    protected override void Update() {
      base.Update();
      TrackFrameGap();
      if (testRunner != null && isFirebaseInitialized) {
        testRunner.Update();
      }
    }

    // Throw when condition is false.
    private void Assert(string message, bool condition) {
      if (!condition)
        throw new Exception(String.Format("Assertion failed ({0}): {1}",
                                          testRunner.CurrentTestDescription, message));
    }

    // Throw when value1 != value2.
    private void AssertEq<T>(string message, T value1, T value2) {
      if (!(object.Equals(value1, value2))) {
        throw new Exception(String.Format("Assertion failed ({0}): {1} != {2} ({3})",
                                          testRunner.CurrentTestDescription, value1, value2,
                                          message));
      }
    }

    // Returns a completed task.
    private Task CompletedTask(Exception exception = null) {
      TaskCompletionSource<bool> taskCompletionSource = new TaskCompletionSource<bool>();
      if (exception == null) {
        taskCompletionSource.SetResult(true);
      } else {
        taskCompletionSource.SetException(exception);
      }
      return taskCompletionSource.Task;
    }

    // Make sure it's possible to create and tear down storage instances.
    // There's some complexity here, because System.GC.WaitForPendingFinalizers()
    // can't be called on the main thread, because it blocks.  (And by blocking,
    // prevents garbage collection from happening, since that ALSO occurs on the
    // main thread, resulting in a deadlock.)
    // CreateDefaultApp(), on the other hand, HAS to run on the main thread,
    // because it internally depends on several main-thread-specific function
    // calls.  (get_IsEditor and get_IsPlaying)
    Task TestCreateDestroy() {
      return Task.Run(() => {
        storage = FirebaseStorage.DefaultInstance;
        try {
          for (int i = 0; i < 100; ++i) {
            // Dereference the default storage objects.
            storage = null;
            DestroyDefaultApp();
            // Dereference the default storage and app objects.
            System.GC.Collect();
            System.GC.WaitForPendingFinalizers();

            var task = mainThreadDispatcher.RunOnMainThread(() => {
              CreateDefaultApp();
              storage = FirebaseStorage.DefaultInstance;
            });
            task.Wait();
          }
        } finally {
          System.GC.WaitForPendingFinalizers();

          // Recreate App and Storage instance just in case.
          var task = mainThreadDispatcher.RunOnMainThread(() => {
            CreateDefaultApp();
            storage = FirebaseStorage.DefaultInstance;
          });
          task.Wait();
        }
      });
    }

    Task TestCreateDestroyRace() {
      return Task.Run(() => {
        // Dereference the default storage objects.
        storage = null;
        DestroyDefaultApp();
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();

        try {
          for (int i = 0; i < 1000; ++i) {
            {
              // Get a reference to storage and app and immediately deference both
              FirebaseStorage.DefaultInstance.GetReference("RaceTest");
            }

            System.GC.Collect();
          }
        } finally {
          System.GC.WaitForPendingFinalizers();

          // Recreate App and Storage instance
          var task = mainThreadDispatcher.RunOnMainThread(() => {
            CreateDefaultApp();
            storage = FirebaseStorage.DefaultInstance;
          });
          task.Wait();
        }
      });
    }

    // Make sure it's possible to navigate storage references.
    Task TestStorageReferenceNavigation() {
      DebugLog("TestStorageReferenceNavigation");
      var reference = FirebaseStorage.DefaultInstance.GetReference(LARGE_FILE_PATH);
      AssertEq("reference.Bucket", reference.Bucket, FirebaseApp.DefaultInstance.Options.StorageBucket);
      AssertEq("reference.Name", reference.Name, "large_text_file.txt");
      AssertEq("reference.Path", reference.Path, "/" + LARGE_FILE_PATH);
      AssertEq("reference.Root", reference.Root, FirebaseStorage.DefaultInstance.RootReference);
      AssertEq("reference.Storage", reference.Storage, FirebaseStorage.DefaultInstance);

      var parentReference = reference.Parent;
      AssertEq("parentReference.Bucket", parentReference.Bucket,
               FirebaseApp.DefaultInstance.Options.StorageBucket);
      AssertEq("parentReference.Name", parentReference.Name, "to_a");
      AssertEq("parentReference.Path", parentReference.Path,
               "/this_is_a/test_path/to_a");
      AssertEq("parentReference.Root", parentReference.Root,
               FirebaseStorage.DefaultInstance.RootReference);
      AssertEq("parentReference.Storage", parentReference.Storage, FirebaseStorage.DefaultInstance);

      var childReference = parentReference.Child("small_text_file.txt");
      AssertEq("childReference.Bucket", childReference.Bucket,
               FirebaseApp.DefaultInstance.Options.StorageBucket);
      AssertEq("childReference.Name", childReference.Name, "small_text_file.txt");
      AssertEq("childReference.Path", childReference.Path,
               "/this_is_a/test_path/to_a/small_text_file.txt");
      AssertEq("childReference.Root", childReference.Root,
               FirebaseStorage.DefaultInstance.RootReference);
      AssertEq("childReference.Storage", childReference.Storage, FirebaseStorage.DefaultInstance);

      return CompletedTask();
    }

    // Validate returning url for default and non-default storage objects.
    Task TestUrl() {
      DebugLog("TestUrl");
      // Get the storage URL on the default app.
      var expectedDefaultUrl = String.Format("gs://{0}", FirebaseApp.DefaultInstance.Options.StorageBucket);
      var defaultUrl = FirebaseStorage.DefaultInstance.Url();
      AssertEq("defaultUrl", defaultUrl, expectedDefaultUrl);

      // Get the storage URL on a custom app.
      var customApp = FirebaseApp.Create(new AppOptions { StorageBucket = "somebucket" }, "emptyapp");
      var customStorage = FirebaseStorage.GetInstance(customApp, "gs://somebucket");
      var customStorageUrl = customStorage.Url();
      AssertEq("customStorageUrl", customStorageUrl, "gs://somebucket");
      return CompletedTask();
    }

    // Validate retrieving references to different buckets and non-default storage objects.
    Task TestGetReference() {
      DebugLog("TestGetReference");
      // Get references using a path vs. URL on the default app.
      var defaultReference = FirebaseStorage.DefaultInstance.GetReference(LARGE_FILE_PATH);
      var defaultReferenceFromUrl = FirebaseStorage.DefaultInstance.GetReferenceFromUrl(
          String.Format("gs://{0}/{1}", FirebaseApp.DefaultInstance.Options.StorageBucket,
                        LARGE_FILE_PATH));
      AssertEq("defaultReference", defaultReference, defaultReferenceFromUrl);

      // Get references using a path vs. URL on a custom app.
      var customApp = FirebaseApp.Create(new AppOptions { StorageBucket = "somebucket" }, "emptyapp");
      var customStorage = FirebaseStorage.GetInstance(customApp, "gs://somebucket");
      var anotherReferenceFromUrl = customStorage.GetReferenceFromUrl(
          "gs://somebucket/somefile/path.txt");
      var anotherReference = FirebaseStorage.GetInstance(customApp, "gs://somebucket").GetReference(
          "somefile/path.txt");
      AssertEq("anotherReferenceFromUrl", anotherReferenceFromUrl, anotherReference);
      return CompletedTask();
    }

    // Should fail when using invalid storage URIs.
    Task TestGetStorageInvalidUris() {
      DebugLog("TestGetStorageInvalidUris");
      try {
        var brokenStorage = FirebaseStorage.GetInstance(
          String.Format("gs://{0}/a/b/c/d", FirebaseApp.DefaultInstance.Options.StorageBucket));
        Assert("brokenStorage == null", brokenStorage == null);
      } catch (ArgumentException) {
        // Drop through.
      }
      return CompletedTask();
    }

    // Should fail when trying to get a storage object from an app with a mismatched bucket name.
    Task TestGetStorageWrongBucket() {
      DebugLog("TestGetStorageWrongBucket");
      try {
        var reference = FirebaseStorage.DefaultInstance.GetReferenceFromUrl(
            "gs://somebucket/somefile/path.txt");
        Assert("reference == null", reference == null);
      } catch (ArgumentException) {
        // Drop through.
      }
      return CompletedTask();
    }

    // Validate metadata contains the specifeid expected custom metadata.
    private void ValidateCustomMetadata(StorageMetadata metadata,
                                        Dictionary<string, string> expected) {
      foreach (var kv in expected) {
        AssertEq(String.Format("GetCustomMetadata {0}", kv.Key), metadata.GetCustomMetadata(kv.Key),
                 kv.Value);
      }
      AssertEq("CustomMetadataKeys.Count", (new List<string>(metadata.CustomMetadataKeys)).Count,
               expected.Count);
      foreach (var key in metadata.CustomMetadataKeys) {
        Assert(String.Format("Contains key {0}", key), expected.ContainsKey(key));
      }
    }

    // Current time in the time zone reported by the StorageMetadata object.
    private DateTime MetadataTimeZoneNow() {
      return DateTime.UtcNow;
    }

    // Ensure the uploaded / downloaded file metadata matches expectations.
    private void ValidateMetadata(StorageMetadata metadata, bool uploadFromFile,
                                  string contentType) {
      var expectedName = GetStorageReference().Name;
      Assert("metadata not null", metadata != null);
      AssertEq("metadata.ContentDisposition", metadata.ContentDisposition,
               "inline; filename*=utf-8''" + expectedName);
      AssertEq("metadata.ContentEncoding", metadata.ContentEncoding, "identity");
      if (contentType != null) {
        AssertEq("metadata.ContentType", metadata.ContentType, contentType);
      }
      AssertEq("metadata.Reference", metadata.Reference, GetStorageReference());
      AssertEq("metadata.Bucket", metadata.Bucket, GetStorageReference().Bucket);
      AssertEq("metadata.Name", metadata.Name, expectedName);
      Assert("metadata.CreationTimeMillis",
             Math.Abs(MetadataTimeZoneNow().Subtract(metadata.CreationTimeMillis).TotalSeconds) > 0);
      Assert("metadata.UpdatedTimeMillis",
             Math.Abs(MetadataTimeZoneNow().Subtract(metadata.UpdatedTimeMillis).TotalMinutes) < 5);
      Assert("metadata.Generation", Int64.Parse(metadata.Generation) > 0);
      Assert("metadata.MetadataGeneration", Int64.Parse(metadata.MetadataGeneration) > 0);
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, expectedFileSize);

      // The following metadata may varies based on the MetadataTestMode
      AssertEq("metadata.CacheControl", metadata.CacheControl, expectedMetadataCacheControlValue);
      AssertEq("metadata.ContentLanguage", metadata.ContentLanguage,
        expectedMetadataCacheContentLanguageValue);
      ValidateCustomMetadata(metadata, expectedCustomMetadata);
    }

    // Track upload progress.
    protected override void DisplayUploadState(UploadState uploadState) {
      base.DisplayUploadState(uploadState);
      Assert("uploadState.BytesTransferred",
             uploadState.BytesTransferred <= expectedFileSize ||
             uploadState.BytesTransferred <= uploadState.TotalByteCount);
      if (uploadState.TotalByteCount > 0) {
        // Mobile SDKs include the metadata as part of the upload size.
        Assert("uploadState.TotalByteCount", uploadState.TotalByteCount >= expectedFileSize);
      } else {
        // When uploading a stream the C# SDK does not know the complete file size so it reports -1
        // instead.
        AssertEq("uploadState.TotalByteCount", uploadState.TotalByteCount, -1);
      }
      AssertEq("uploadState.TotalByteCount", uploadState.Reference.Path,
               expectedStorageReference.Path);
      // Assert(uploadState.Metadata != null);  // TODO: Write validator for this.
      // TODO: This is supported in the C# build, need this in the C++ version.
      //AssertEq(uploadState.UploadSessionUri != null);
      progressUpdateCount++;
      if (throwExceptionsInProgressCallbacks) {
        throw new Exception(String.Format("Upload state {0}", progressUpdateCount));
      }
    }

    // Validate an upload completed with a report of the expected metadata.
    Task ValidateUploadSuccessful(Task task, bool uploadFromFile, string contentType) {
      var storageMetadataTask = task as Task<StorageMetadata>;
      Assert("storageMetadataTask != null", storageMetadataTask != null);
      if (!(storageMetadataTask.IsFaulted || storageMetadataTask.IsCanceled)) {
        ValidateMetadata(storageMetadataTask.Result, uploadFromFile, contentType);
        // Make sure progress was reported.
        Assert("progressCount > 0", progressUpdateCount > 0);
      }
      return storageMetadataTask;
    }

    // Validate an upload completed with a report of the expected metadata when uploading from a
    // byte array or stream.
    Task ValidateUploadSuccessfulNotFile(Task task) {
      return ValidateUploadSuccessful(task, false, null);
    }

    // Validate an upload completed with a report of the expected metadata when uploading from a
    // local file.
    Task ValidateUploadSuccessfulFile(Task task) {
      return ValidateUploadSuccessful(task, true, ContentTypePlainText);
    }

    // Set the metadata when uploading a file and the expected values for validation later.
    void SetMetadataForTest(MetadataTestMode mode, String contentType) {
      switch (mode) {
        case MetadataTestMode.Both:
          fileMetadataChangeString = METADATA_STRING_NON_CUSTOM_ONLY +
                                     METADATA_STRING_CUSTOM_ONLY;

          expectedMetadataCacheControlValue = EXPECTED_METADATA_CACHE_CONTROL;
          expectedMetadataCacheContentLanguageValue = EXPECTED_METADATA_CONTENT_LANGUAGE;
          expectedCustomMetadata = EXPECTED_CUSTOM_METADATA;
          break;
        case MetadataTestMode.CustomOnly:
          fileMetadataChangeString = METADATA_STRING_CUSTOM_ONLY;

          expectedMetadataCacheControlValue = "";
          expectedMetadataCacheContentLanguageValue = "";
          expectedCustomMetadata = EXPECTED_CUSTOM_METADATA;
          break;
        case MetadataTestMode.NonCustomOnly:
          fileMetadataChangeString = METADATA_STRING_NON_CUSTOM_ONLY;

          expectedMetadataCacheControlValue = EXPECTED_METADATA_CACHE_CONTROL;
          expectedMetadataCacheContentLanguageValue = EXPECTED_METADATA_CONTENT_LANGUAGE;
          expectedCustomMetadata = new Dictionary<string, string>();
          break;
        case MetadataTestMode.None:
          fileMetadataChangeString = "";

          expectedMetadataCacheControlValue = "";
          expectedMetadataCacheContentLanguageValue = "";
          expectedCustomMetadata = new Dictionary<string, string>();
          break;
      }

      if (contentType != null) {
        fileMetadataChangeString += "ContentType="+contentType+"\n";
      }

      expectedMetadataTestMode = mode;
    }

    Task UploadToPath(string path, string contents, MetadataTestMode metadata_mode,
                      Func<Task<StorageMetadata>> uploadFunc,
                      TaskValidationDelegate taskValidationDelegate) {
      progressUpdateCount = 0;
      storageLocation = path;
      fileContents = contents;
      SetMetadataForTest(metadata_mode, null);
      expectedFileSize = contents.Length;
      expectedStorageReference = GetStorageReference();
      return uploadFunc().ContinueWithOnMainThread(task => {
        return taskValidationDelegate(task);
      }).Unwrap();
    }

    // Upload large file and ensure returned metadata is valid after upload.
    Task TestUploadBytesLargeFile() {
      return UploadToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS, MetadataTestMode.Both,
                          UploadBytesAsync, ValidateUploadSuccessfulNotFile);
    }

    // Upload small file and ensure returned metadata is valid after upload.
    Task TestUploadBytesSmallFile() {
      return UploadToPath(SMALL_FILE_PATH, SMALL_FILE_CONTENTS, MetadataTestMode.Both,
                          UploadBytesAsync, ValidateUploadSuccessfulNotFile);
    }

    Task TestUploadBytesSmallFileWithNoMetadata() {
      return UploadToPath(METADATA_TEST_FILE_PATH, SMALL_FILE_CONTENTS,
                          MetadataTestMode.None, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile);
    }

    Task TestUploadBytesSmallFileWithNonCustomOnlyMetadata() {
      return UploadToPath(METADATA_TEST_FILE_PATH, SMALL_FILE_CONTENTS,
                          MetadataTestMode.NonCustomOnly, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile);
    }

    Task TestUploadBytesSmallFileWithCustomOnlyMetadata() {
      return UploadToPath(METADATA_TEST_FILE_PATH, SMALL_FILE_CONTENTS,
                          MetadataTestMode.CustomOnly, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile);
    }

    Task TestUploadBytesSmallFileWithBothMetadata() {
      return UploadToPath(METADATA_TEST_FILE_PATH, SMALL_FILE_CONTENTS,
                          MetadataTestMode.Both, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile);
    }

    // Upload small file and update metadata after upload.
    Task TestUploadBytesSmallFileThenUpdateMetadata() {
      return TestUploadBytesSmallFile().ContinueWithOnMainThread((task) => {
        var metadataChange = new MetadataChange {
          CacheControl = "no-transform",
          ContentDisposition = "attachment; filename=\"helloworld.txt\"",
          ContentEncoding = "gzip",
          ContentLanguage = "es",
          ContentType = "text/html; charset=utf-8",
          CustomMetadata = new Dictionary<string, string> {
            {"its_different", "metadata"},
            {"this", "isnt"},
          }
        };
        return GetStorageReference().UpdateMetadataAsync(metadataChange).ContinueWithOnMainThread(
              (metadataTask) => {
                if (!(metadataTask.IsCanceled || metadataTask.IsFaulted)) {
                  var metadata = metadataTask.Result;
                  Assert("metadata != null", metadata != null);
                  AssertEq("metadata.CacheControl", metadata.CacheControl, "no-transform");
                  AssertEq("metadata.CacheControl", metadata.ContentDisposition,
                           "attachment; filename=\"helloworld.txt\"");
                  AssertEq("metadata.CacheControl", metadata.ContentEncoding, "gzip");
                  AssertEq("metadata.ContentLanguage", metadata.ContentLanguage, "es");
                  AssertEq("metadata.ContentType", metadata.ContentType, "text/html; charset=utf-8");
                  AssertEq("metadata.Reference", metadata.Reference, GetStorageReference());
                  AssertEq("metadata.Bucket", metadata.Bucket, GetStorageReference().Bucket);
                  AssertEq("metadata.Name", metadata.Name, "small_text_file.txt");
                  Assert("metadata.CreationTimeMillis",
                         Math.Abs(MetadataTimeZoneNow().Subtract(
                          metadata.CreationTimeMillis).TotalSeconds) > 0);
                  Assert("metadata.UpdatedTimeMillis",
                         Math.Abs(MetadataTimeZoneNow().Subtract(
                          metadata.UpdatedTimeMillis).TotalMinutes) < 5);
                  Assert("metadata.Generation", Int64.Parse(metadata.Generation) > 0);
                  Assert("metadata.MetadataGeneration", Int64.Parse(metadata.MetadataGeneration) > 0);
                  AssertEq("metadata.SizeBytes", metadata.SizeBytes, expectedFileSize);
                  ValidateCustomMetadata(metadata, new Dictionary<string, string> {
                  {"this", "isnt"},
                  {"just", "a"},
                  {"set", "of"},
                  {"test", "metadata"},
                  {"its_different", "metadata"}
                });
                }
                return metadataTask;
              }).Unwrap();
      }).Unwrap();
    }

    // Upload large file using stream and ensure returned metadata is valid after upload.
    Task TestUploadStreamLargeFile() {
      return UploadToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS, MetadataTestMode.Both,
                          UploadStreamAsync, ValidateUploadSuccessfulNotFile);
    }

    // Upload small file using stream and ensure returned metadata is valid after upload.
    Task TestUploadStreamSmallFile() {
      return UploadToPath(SMALL_FILE_PATH, SMALL_FILE_CONTENTS, MetadataTestMode.Both,
                          UploadStreamAsync, ValidateUploadSuccessfulNotFile);
    }

    // Write contents to a local file relative to the persistent data path.
    void WriteFile(string pathRelativeToPersistentDataPath, string contents) {
      var localDirectory = persistentDataPath;
      var localPath = Path.Combine(localDirectory, pathRelativeToPersistentDataPath);
      if (!Directory.Exists(localDirectory))
        Directory.CreateDirectory(localDirectory);
      if (File.Exists(localPath))
        File.Delete(localPath);
      File.WriteAllText(localPath, contents);
    }

    // Upload from file and ensure returned storage metadata is valid after upload.
    Task UploadFromFileToPath(string path, string contents,
                              TaskValidationDelegate taskValidationDelegate) {
      var filename = Path.GetFileName(path);
      WriteFile(filename, contents);
      // Initialize UIHandler parameters.
      localFilename = filename;
      progressUpdateCount = 0;
      storageLocation = path;
      fileContents = "";
      SetMetadataForTest(MetadataTestMode.Both, ContentTypePlainText);
      expectedFileSize = contents.Length;
      expectedStorageReference = GetStorageReference();
      return UploadFromFileAsync().ContinueWithOnMainThread((task) => {
        return taskValidationDelegate(task);
      }).Unwrap();
    }

    // Upload from large file and ensure returned metadata is valid after upload.
    Task TestUploadFromFileLargeFile() {
      return UploadFromFileToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
                                  ValidateUploadSuccessfulFile);
    }

    // Upload from small file and ensure returned metadata is valid after upload.
    Task TestUploadFromFileSmallFile() {
      return UploadFromFileToPath(SMALL_FILE_PATH, SMALL_FILE_CONTENTS,
                                  ValidateUploadSuccessfulFile);
    }

    // Try uploading from a file that doesn't exist.
    // The old C# implementation throws an exception on an internal thread when presented with an
    // invalid filename which can't be caught by the application or in this case, this test case.
    Task TestUploadFromNonExistantFile() {
      storageLocation = SMALL_FILE_PATH;
      expectedStorageReference = GetStorageReference();
      localFilename = Path.GetFileName(NON_EXISTANT_FILE_PATH);
      var expectedLocalPath = PathToPersistentDataPathUriString(localFilename);
      return UploadFromFileAsync().ContinueWithOnMainThread((uploadTask) => {
        Assert("uploadTask.IsFaulted", uploadTask.IsFaulted);
        var fileNotFoundException =
          (new List<Exception>(uploadTask.Exception.InnerExceptions))[0] as FileNotFoundException;
        Assert("fileNotFoundException", fileNotFoundException != null);
        AssertEq("fileNotFoundException.FileName", fileNotFoundException.FileName,
                  expectedLocalPath);
        return CompletedTask();
      }).Unwrap();
    }

    // Coroutine method which cancels an operation after waiting cancelationDelay seconds or until the
    // first progress update from the transfer.
    IEnumerator CancelAfterDelayInSecondsCoroutine(float cancelationDelay) {
      float startTime = UnityEngine.Time.realtimeSinceStartup;
      yield return new WaitWhile(
          () => {
            return (UnityEngine.Time.realtimeSinceStartup - startTime) < cancelationDelay &&
                progressUpdateCount == 0;
          });
      // Since it's possible for no progress updates occur before cancelation, fake one here so
      // that ValidateTaskCanceled passes.
      progressUpdateCount = 1;
      CancelOperation();
      // TODO: If a task fails prematurely or runs very quickly this could signal cancelation after
      // the task is complete.
    }

    // Cancel an operation after waiting cancelationDelay seconds.
    void CancelAfterDelayInSeconds(float cancelationDelay) {
      mainThreadDispatcher.RunOnMainThread(() => {
        StartCoroutine(CancelAfterDelayInSecondsCoroutine(cancelationDelay));
      });
    }

    // Validate a task was canceled.
    Task ValidateTaskCanceled(Task task) {
      Assert("task.IsCompleted", task.IsCompleted);
      Assert("!task.IsFaulted", !task.IsFaulted);
      if (!task.IsCanceled) {
        DebugLog("WARNING: Expected task to be canceled, but it finished before it could.");
      }
      return task;
    }

    // Start uploading from a byte array and cancel the upload.
    Task TestUploadBytesWithCancelation() {
      var task = UploadToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
                              MetadataTestMode.Both, UploadBytesAsync, ValidateTaskCanceled);
      CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS);
      return task;
    }

    // Start uploading with a stream and cancel the upload.
    Task TestUploadStreamWithCancelation() {
      var task = UploadToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
                              MetadataTestMode.Both, UploadStreamAsync, ValidateTaskCanceled);
      CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS);
      return task;
    }

    // Start uploading from a file and cancel the upload.
    Task TestUploadFromFileWithCancelation() {
      var task = UploadFromFileToPath(LARGE_FILE_PATH, LARGE_FILE_CONTENTS, ValidateTaskCanceled);
      CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS);
      return task;
    }

    // Upload small file and retrieve a download URL.
    Task TestUploadSmallFileGetDownloadUrl() {
      return TestUploadBytesSmallFile().ContinueWithOnMainThread((task) => {
        return GetStorageReference().GetDownloadUrlAsync().ContinueWithOnMainThread(
          (downloadUrlTask) => {
            if (downloadUrlTask.IsCanceled || downloadUrlTask.IsFaulted)
              return downloadUrlTask;
            var url = downloadUrlTask.Result;
            AssertEq("url.Host", url.Host, "firebasestorage.googleapis.com");
            AssertEq("url.AbsolutePath", Uri.UnescapeDataString(url.AbsolutePath),
                   String.Format("/v0/b/{0}/o/{1}",
                                 FirebaseApp.DefaultInstance.Options.StorageBucket,
                                 SMALL_FILE_PATH));
            return CompletedTask();
          }
        );
      }).Unwrap();
    }

    // Get download URL from non-existant file.
    Task TestGetDownloadUrlNonExistantFile() {
      storageLocation = NON_EXISTANT_FILE_PATH;
      return GetStorageReference().GetDownloadUrlAsync().ContinueWithOnMainThread((task) => {
        Assert("task.IsFaulted", task.IsFaulted);
        StorageException exception =
          (StorageException)(new List<Exception>(task.Exception.InnerExceptions))[0];
        AssertEq("exception.ErrorCode", exception.ErrorCode, StorageException.ErrorObjectNotFound);
        AssertEq("exception.HttpResultCode", exception.HttpResultCode, 404);
        return CompletedTask();
      }).Unwrap();
    }

    // Upload small file and retrieve metadata.
    Task TestUploadSmallFileGetMetadata() {
      return TestUploadBytesSmallFile().ContinueWithOnMainThread((task) => {
        return GetMetadataAsync().ContinueWithOnMainThread((metadataTask) => {
          if (metadataTask.IsCanceled || metadataTask.IsFaulted)
            return metadataTask;
          ValidateMetadata(metadataTask.Result, false, null);
          return CompletedTask();
        });
      }).Unwrap();
    }

    // Get metadata from a known missing file.
    Task GetMetadataNonExistantFile(string path) {
      return FirebaseStorage.DefaultInstance.GetReference(
                path).GetMetadataAsync().ContinueWithOnMainThread((task) => {
                  TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>();
                  tcs.SetResult(task.IsFaulted);
                  return tcs.Task;
                }).Unwrap();
    }

    // Get metadata from a non-existant file.
    Task TestGetMetadataNonExistantFile() {
      return GetMetadataNonExistantFile(NON_EXISTANT_FILE_PATH);
    }

    // Upload small file, delete and validate the file is inaccessible after deletion.
    Task TestUploadSmallFileAndDelete() {
      return TestUploadBytesSmallFile().ContinueWithOnMainThread((task) => {
        return DeleteAsync().ContinueWithOnMainThread((deleteTask) => {
          if (deleteTask.IsCanceled || deleteTask.IsFaulted)
            return deleteTask;
          // Try getting metadata from the reference, this should fail as the file has been
          // deleted.
          return GetMetadataNonExistantFile(SMALL_FILE_PATH);
        });
      }).Unwrap();
    }

    // Try to delete non-existant file.
    Task TestDeleteNonExistantFile() {
      storageLocation = NON_EXISTANT_FILE_PATH;
      return DeleteAsync().ContinueWithOnMainThread((task) => {
        Assert("task.IsFaulted", task.IsFaulted);
        StorageException exception =
          (StorageException)(new List<Exception>(task.Exception.InnerExceptions))[0];
        AssertEq("exception.ErrorCode", exception.ErrorCode,
                 Firebase.Storage.StorageException.ErrorObjectNotFound);
        AssertEq("exception.HttpResultCode", exception.HttpResultCode, 404);
        return CompletedTask();
      }).Unwrap();
    }

    // Try to download non-existant file.
    Task TestDownloadNonExistantFile() {
      storageLocation = NON_EXISTANT_FILE_PATH;
      return DownloadBytesAsync().ContinueWithOnMainThread((task) => {
        Assert("task.IsFaulted", task.IsFaulted);
        StorageException exception =
          (StorageException)(new List<Exception>(task.Exception.InnerExceptions))[0];
        AssertEq("exception.ErrorCode", exception.ErrorCode,
                 Firebase.Storage.StorageException.ErrorObjectNotFound);
        AssertEq("exception.ErrorCode", exception.HttpResultCode, 404);
        return CompletedTask();
      }).Unwrap();
    }


    // Track download progress.
    protected override void DisplayDownloadState(DownloadState downloadState) {
      base.DisplayDownloadState(downloadState);
      Assert("downloadState.BytesTransferred",
             downloadState.BytesTransferred <= expectedFileSize ||
             downloadState.BytesTransferred <= downloadState.TotalByteCount ||
             expectedFileSize == 0);
      AssertEq("downloadState.Reference.Path",
               downloadState.Reference.Path, expectedStorageReference.Path);
      // In mobile clients the reported total byte count includes metadata.
      // Also, if the total download size isn't yet known it will be reported as -1.
      Assert("downloadState.TotalByteCount",
             downloadState.TotalByteCount < 0 ||
             downloadState.TotalByteCount >= expectedFileSize);
      progressUpdateCount++;
      if (throwExceptionsInProgressCallbacks) {
        throw new Exception(String.Format("Download state {0}", progressUpdateCount));
      }
    }

    // Validate downloading a byte array matches the specified expected file contents.
    Task ValidateDownloadedBytes(Task downloadTask, string contents) {
      if (downloadTask.IsFaulted || downloadTask.IsCanceled)
        return downloadTask;
      var downloadTaskWithResult = downloadTask as Task<byte[]>;
      Assert("downloadTaskWithResult != null", downloadTaskWithResult != null);
      // Validate the downloaded byte array matches the expected file contents.
      var downloadedBytes = downloadTaskWithResult.Result;
      var expectedFileContents = System.Text.Encoding.ASCII.GetBytes(contents);
      AssertEq("expectedFileContents.Length", expectedFileContents.Length, downloadedBytes.Length);
      for (int i = 0; i < expectedFileContents.Length; ++i) {
        AssertEq(String.Format("expectedFileContents[{0}]", i),
                 expectedFileContents[i], downloadedBytes[i]);
      }
      // Downloading small files does not report status updates.
      if (contents.Length == LARGE_FILE_CONTENTS.Length) {
        // The large file might have downloaded too fast, so only warn.
        if (progressUpdateCount == 0) {
          DebugLog("WARNING: Expected a progress update, but none happened.");
        }
      }
      return downloadTask;
    }

    // Upload file and download as byte array.
    Task UploadAndDownloadAsByteArray(string path, string contents,
                                      TaskValidationDelegate downloadTaskValidationDelegate,
                                      Action predownloadOperation = null) {
      return UploadToPath(path, contents, MetadataTestMode.Both, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile).ContinueWithOnMainThread(
                            (task) => {
                              if (task.IsFaulted || task.IsCanceled)
                                return task;
                              expectedStorageReference = GetStorageReference();
                              expectedFileSize = contents.Length;
                              progressUpdateCount = 0;
                              if (predownloadOperation != null)
                                predownloadOperation();
                              return DownloadBytesAsync().ContinueWithOnMainThread(
                                (downloadTask) => {
                                  return downloadTaskValidationDelegate(downloadTask);
                                }
                              ).Unwrap();
                            }
                          ).Unwrap();
    }

    // Upload a small file and download.
    Task TestUploadSmallFileAndDownload() {
      return UploadAndDownloadAsByteArray(
          SMALL_FILE_PATH, SMALL_FILE_CONTENTS,
          (task) => { return ValidateDownloadedBytes(task, SMALL_FILE_CONTENTS); });
    }

    // Upload a small file and download while throwing exceptions in the progress callbacks.
    Task TestUploadSmallFileAndDownloadWithProgressExceptions() {
      throwExceptionsInProgressCallbacks = true;
      return UploadAndDownloadAsByteArray(
          SMALL_FILE_PATH, SMALL_FILE_CONTENTS,
          (task) => {
            throwExceptionsInProgressCallbacks = false;
            return ValidateDownloadedBytes(task, SMALL_FILE_CONTENTS);
          });
    }

    // Upload a large file and download.
    Task TestUploadLargeFileAndDownload() {
      return UploadAndDownloadAsByteArray(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
          (task) => { return ValidateDownloadedBytes(task, LARGE_FILE_CONTENTS); });
    }

    // Upload a large file, start downloading then cancel.
    Task TestUploadLargeFileAndDownloadWithCancelation() {
      return UploadAndDownloadAsByteArray(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS, ValidateTaskCanceled,
          predownloadOperation: () => { CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS); });
    }

    // Validate the result of a stream download operation.
    Task ValidateDownloadedStream(Task downloadTask, string contents) {
      AssertEq("fileContents.Length", fileContents.Length, contents.Length);
      AssertEq("fileContents", fileContents, contents);
      // Downloading small files does not report status updates.
      if (contents.Length == LARGE_FILE_CONTENTS.Length) {
        // The large file might have downloaded too fast, so only warn.
        if (progressUpdateCount == 0) {
          DebugLog("WARNING: Expected a progress update, but none happened.");
        }
      }
      return downloadTask;
    }

    // Upload file and download using a stream callback.
    Task UploadAndDownloadUsingStreamCallback(string path, string contents,
                                              TaskValidationDelegate downloadTaskValidationDelegate,
                                              Action predownloadOperation = null) {
      return UploadToPath(path, contents, MetadataTestMode.Both, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile).ContinueWithOnMainThread(
                            (task) => {
                              if (task.IsFaulted || task.IsCanceled)
                                return task;
                              expectedStorageReference = GetStorageReference();
                              expectedFileSize = contents.Length;
                              progressUpdateCount = 0;
                              if (predownloadOperation != null)
                                predownloadOperation();
                              return
                                DownloadStreamAsync().ContinueWithOnMainThread(
                                  (downloadTask) => {
                                    return downloadTaskValidationDelegate(task);
                                  }
                                ).Unwrap();
                            }
                          ).Unwrap();
    }

    // Upload a small file and download using a stream callback.
    Task TestUploadSmallFileAndDownloadUsingStreamCallback() {
      return UploadAndDownloadUsingStreamCallback(
          SMALL_FILE_PATH, SMALL_FILE_CONTENTS,
          (task) => { return ValidateDownloadedStream(task, SMALL_FILE_CONTENTS); });
    }

    // Upload a large file and download using a stream callback.
    Task TestUploadLargeFileAndDownloadUsingStreamCallback() {
      return UploadAndDownloadUsingStreamCallback(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
          (task) => { return ValidateDownloadedStream(task, LARGE_FILE_CONTENTS); });
    }

    // Upload a large file, start downloading using a stream callback then cancel.
    Task TestUploadLargeFileAndDownloadUsingStreamCallbackWithCancelation() {
      return UploadAndDownloadUsingStreamCallback(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS, ValidateTaskCanceled,
          predownloadOperation: () => { CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS); });
    }

    // Validate the result of a file download operation.
    Task ValidateDownloadedFile(Task downloadTask, string contents) {
      var filename = FileUriStringToPath(PathToPersistentDataPathUriString(localFilename));
      Assert(String.Format("{0} exists", filename), File.Exists(filename));
      var readFileContents = File.ReadAllText(filename);
      AssertEq(String.Format("{0} Length", filename), readFileContents.Length, contents.Length);
      AssertEq(String.Format("{0} contents", filename), readFileContents, contents);
      // Validate UIHandler has read the file contents correctly.
      AssertEq("fileContents.Length", fileContents.Length, contents.Length);
      AssertEq("fileContents", fileContents, contents);
      // Downloading small files does not report status updates.
      if (contents.Length == LARGE_FILE_CONTENTS.Length) {
        // The large file might have downloaded too fast, so only warn.
        if (progressUpdateCount == 0) {
          DebugLog("WARNING: Expected a progress update, but none happened.");
        }
      }
      return downloadTask;
    }

    // Upload file and download to a local file.
    Task UploadAndDownloadToFile(string path, string contents,
                                 TaskValidationDelegate downloadTaskValidationDelegate,
                                 Action predownloadOperation = null) {
      localFilename = Path.GetFileName(path);
      var downloadFilePath = FileUriStringToPath(PathToPersistentDataPathUriString(localFilename));
      if (File.Exists(downloadFilePath))
        File.Delete(downloadFilePath);
      return UploadToPath(path, contents, MetadataTestMode.Both, UploadBytesAsync,
                          ValidateUploadSuccessfulNotFile).ContinueWithOnMainThread(
                            (task) => {
                              if (task.IsFaulted || task.IsCanceled)
                                return task;
                              expectedStorageReference = GetStorageReference();
                              expectedFileSize = contents.Length;
                              progressUpdateCount = 0;
                              localFilename = Path.GetFileName(path);
                              if (predownloadOperation != null)
                                predownloadOperation();
                              return
                                DownloadToFileAsync().ContinueWithOnMainThread(
                                  (downloadTask) => {
                                    return downloadTaskValidationDelegate(downloadTask);
                                  }
                                ).Unwrap();
                            }
                          ).Unwrap();
    }

    // Upload a small file and download to a file.
    Task TestUploadSmallFileAndDownloadToFile() {
      return UploadAndDownloadToFile(
          SMALL_FILE_PATH, SMALL_FILE_CONTENTS,
          (task) => { return ValidateDownloadedFile(task, SMALL_FILE_CONTENTS); });
    }

    // Upload a large file and download to a file.
    Task TestUploadLargeFileAndDownloadToFile() {
      return UploadAndDownloadToFile(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS,
          (task) => { return ValidateDownloadedFile(task, LARGE_FILE_CONTENTS); });
    }

    // Upload a large file, start to download to a file then cancel.
    Task TestUploadLargeFileAndDownloadToFileWithCancelation() {
      return UploadAndDownloadToFile(
          LARGE_FILE_PATH, LARGE_FILE_CONTENTS, ValidateTaskCanceled,
          predownloadOperation: () => { CancelAfterDelayInSeconds(CANCELATION_DELAY_SECONDS); });
    }

    async Task TestList() {
      string baseFolder = "test_list_" + Guid.NewGuid().ToString() + "/";
      string file1Path = baseFolder + "file1.txt";
      string file2Path = baseFolder + "file2.txt";
      string file3Path = baseFolder + "file3.txt";
      string file4Path = baseFolder + "prefix/file4.txt";

      // Upload files
      await UploadToPath(file1Path, SMALL_FILE_CONTENTS, MetadataTestMode.None, UploadBytesAsync, ValidateUploadSuccessfulNotFile);
      await UploadToPath(file2Path, SMALL_FILE_CONTENTS, MetadataTestMode.None, UploadBytesAsync, ValidateUploadSuccessfulNotFile);
      await UploadToPath(file3Path, SMALL_FILE_CONTENTS, MetadataTestMode.None, UploadBytesAsync, ValidateUploadSuccessfulNotFile);
      await UploadToPath(file4Path, SMALL_FILE_CONTENTS, MetadataTestMode.None, UploadBytesAsync, ValidateUploadSuccessfulNotFile);

      // List with maxResultsPerPage: 2 to test pagination
      var storageRef = FirebaseStorage.DefaultInstance.GetReference(baseFolder);
      var result = await storageRef.ListAsync(maxResults: 2);
      Assert("result != null", result != null);
      
      // We should get 2 items (order is not guaranteed, but we should have exactly 2)
      AssertEq("result.Items.Count + result.Prefixes.Count", result.Items.Count + result.Prefixes.Count, 2);
      Assert("result.NextPageToken != null", !string.IsNullOrEmpty(result.NextPageToken));

      // Fetch page 2
      var result2 = await storageRef.ListAsync(maxResults: 2, pageToken: result.NextPageToken);
      AssertEq("result2.Items.Count + result2.Prefixes.Count", result2.Items.Count + result2.Prefixes.Count, 2); // 1 item remaining + 1 prefix
      
      // Verify we can find the prefix
      bool foundPrefix = false;
      foreach (var prefix in result2.Prefixes) {
        if (prefix.Name == "prefix") foundPrefix = true;
      }
      Assert("foundPrefix", foundPrefix);
    }

    // Upload a 4 MiB pseudo-random payload so the adaptive chunker grows through several chunk
    // sizes (256 KiB -> 512 KiB -> 1 MiB -> 2 MiB) rather than the two 256 KiB chunks the 512 KiB
    // "large" file produces, then download it and compare byte-for-byte. Progress must be
    // monotonic and finish at the payload length. Only a source of unknown length is chunked (a
    // byte array, file or seekable stream goes out in one request), so the payload is wrapped in
    // a non-seekable stream.
    async Task TestUploadMultiChunkAdaptiveAndDownload() {
      const int payloadSize = 4 * 1024 * 1024;
      var payload = new byte[payloadSize];
      new System.Random(0x5EED).NextBytes(payload);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/multi_chunk_binary_file.bin");

      long lastReported = -1;
      bool monotonic = true;
      var metadata = await targetRef.PutStreamAsync(
          new FaultingNonSeekableStream(payload),
          null,
          new StorageProgress<UploadState>(state => {
            if (state.BytesTransferred < lastReported) {
              monotonic = false;
            }
            lastReported = state.BytesTransferred;
          }));
      Assert("upload progress monotonic", monotonic);
      AssertEq("final reported BytesTransferred", lastReported, (long)payloadSize);
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, (long)payloadSize);

      byte[] downloaded = await targetRef.GetBytesAsync(0);
      AssertEq("downloaded.Length", downloaded.Length, payloadSize);
      bool identical = true;
      for (int i = 0; i < payloadSize; i++) {
        if (downloaded[i] != payload[i]) {
          identical = false;
          DebugLog(String.Format("Mismatch at byte {0}: expected {1}, got {2}",
                                 i, payload[i], downloaded[i]));
          break;
        }
      }
      Assert("downloaded bytes identical", identical);
      await targetRef.DeleteAsync();
    }

    // Payload for the single-request upload tests: 36 pieces of 256 KiB, which all travel in one
    // request because the length of the source is known.
    private const int SINGLE_REQUEST_PAYLOAD_SIZE = 9 * 1024 * 1024;

    // Runs upload (which must report to the progress object it is given) and verifies that
    // progress never went backwards, arrived on the main thread and ended at expected.Length,
    // then that GetBytesAsync, limited to exactly the object size, returns bytes with the same
    // SHA-256.
    private async Task UploadAndVerifyHashAsync(
        StorageReference targetRef,
        byte[] expected,
        Func<IProgress<UploadState>, Task<StorageMetadata>> upload) {
      var probe = new ProgressProbe<UploadState>(state => state.BytesTransferred, MainThreadId);
      StorageMetadata metadata = await upload(probe);
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, (long)expected.Length);
      AssertEq("upload progress regressions", probe.Regressions, 0);
      AssertEq("upload progress callbacks off the main thread", probe.OffMainThread, 0);
      AssertEq("final reported BytesTransferred", probe.Last, (long)expected.Length);

      byte[] downloaded = await targetRef.GetBytesAsync(expected.Length);
      AssertEq("downloaded.Length", downloaded.Length, expected.Length);
      AssertEq("downloaded SHA-256", Sha256(downloaded), Sha256(expected));
    }

    // Upload 9 MiB from a byte array and download it again. GetBytesAsync must still fail when
    // maxDownloadSizeBytes is smaller than the object.
    async Task TestUploadBytesSingleRequestAndDownload() {
      byte[] payload = MakePayload(0x9B17E5, SINGLE_REQUEST_PAYLOAD_SIZE);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/single_request_bytes.bin");
      await UploadAndVerifyHashAsync(
          targetRef, payload, progress => targetRef.PutBytesAsync(payload, null, progress));

      bool tooLarge = false;
      try {
        await targetRef.GetBytesAsync(payload.Length - 1);
      } catch (IndexOutOfRangeException) {
        tooLarge = true;
      }
      Assert("GetBytesAsync faults when maxDownloadSizeBytes < object size", tooLarge);
      await targetRef.DeleteAsync();
    }

    // Upload 9 MiB from a local file and download it again.
    async Task TestUploadFileSingleRequest() {
      const string filename = "single_request_file.bin";
      byte[] payload = MakePayload(0x9F11E, SINGLE_REQUEST_PAYLOAD_SIZE);
      if (!Directory.Exists(persistentDataPath)) {
        Directory.CreateDirectory(persistentDataPath);
      }
      string localPath = Path.Combine(persistentDataPath, filename);
      File.WriteAllBytes(localPath, payload);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/" + filename);
      try {
        await UploadAndVerifyHashAsync(
            targetRef, payload, progress => targetRef.PutFileAsync(
                PathToPersistentDataPathUriString(filename), null, progress));
      } finally {
        File.Delete(localPath);
      }
      await targetRef.DeleteAsync();
    }

    // Upload from a seekable stream positioned past its start: everything from that position to
    // the end (35 whole 256 KiB pieces and a partial one) must arrive, and nothing before it.
    async Task TestUploadSeekableStreamSingleRequest() {
      const int skippedBytes = 4321;
      byte[] source = MakePayload(0x95EEC, SINGLE_REQUEST_PAYLOAD_SIZE);
      byte[] expected = new byte[source.Length - skippedBytes];
      Buffer.BlockCopy(source, skippedBytes, expected, 0, expected.Length);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/single_request_stream.bin");
      using (var stream = new MemoryStream(source, writable: false)) {
        stream.Position = skippedBytes;
        await UploadAndVerifyHashAsync(
            targetRef, expected, progress => targetRef.PutStreamAsync(stream, null, progress));
      }
      await targetRef.DeleteAsync();
    }

    // Seekable read-only stream over a byte array that throws an IOException once failAfterBytes
    // have been read. Used to interrupt a single-request upload with a local read error.
    private sealed class FaultingSeekableStream : MemoryStream {
      private readonly long failAfterBytes;

      public FaultingSeekableStream(byte[] data, long failAfterBytes)
          : base(data, writable: false) {
        this.failAfterBytes = failAfterBytes;
      }

      // MemoryStream.ReadAsync is implemented on top of this virtual Read.
      public override int Read(byte[] buffer, int offset, int count) {
        if (Position >= failAfterBytes) {
          throw new IOException("Simulated upload stream failure.");
        }
        return base.Read(buffer, offset, (int)Math.Min(count, failAfterBytes - Position));
      }
    }

    // Interrupt a single-request upload with a read error from the caller's stream after 1 MiB.
    // The error must surface as the stream's own IOException (it is not a transport failure, so
    // it is not retried) and leave the session open; resuming from the captured UploadSessionUri
    // must then complete the object.
    async Task TestUploadSingleRequestSessionResume() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/single_request_resume.bin");
      byte[] payload = MakeControllerTestPayload(0x5E5510);
      const long failAfter = 4 * FIRST_CHUNK_SIZE;

      Uri capturedSessionUri = null;
      long writtenBeforeFault = 0;
      bool faulted = false;
      try {
        await targetRef.PutStreamAsync(
            new FaultingSeekableStream(payload, failAfter),
            null,
            new StorageProgress<UploadState>(state => {
              if (state.UploadSessionUri != null) {
                capturedSessionUri = state.UploadSessionUri;
              }
              writtenBeforeFault = Math.Max(writtenBeforeFault, state.BytesTransferred);
            }));
      } catch (IOException e) {
        faulted = true;
        AssertEq("IOException.Message", e.Message, "Simulated upload stream failure.");
      }
      Assert("interrupted upload faulted with the stream's IOException", faulted);
      Assert("capturedSessionUri != null", capturedSessionUri != null);
      AssertEq("bytes written before the fault", writtenBeforeFault, failAfter);

      var probe = new ProgressProbe<UploadState>(state => state.BytesTransferred, MainThreadId);
      var resumedMetadata = await targetRef.PutBytesAsync(
          payload, null, probe, default, capturedSessionUri);
      AssertEq("resumedMetadata.SizeBytes", resumedMetadata.SizeBytes, (long)payload.Length);
      AssertEq("resumed progress regressions", probe.Regressions, 0);
      AssertEq("final resumed BytesTransferred", probe.Last, (long)payload.Length);

      byte[] downloaded = await targetRef.GetBytesAsync(0);
      AssertEq("downloaded SHA-256", Sha256(downloaded), Sha256(payload));
      await targetRef.DeleteAsync();
    }

    // A zero-length upload (a start request and an empty "finalize" request) must complete from
    // a byte array and from a seekable stream, and the empty object must download.
    async Task TestUploadZeroLength() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/zero_length.bin");
      var probe = new ProgressProbe<UploadState>(state => state.BytesTransferred, MainThreadId);
      StorageMetadata metadata = await targetRef.PutBytesAsync(new byte[0], null, probe);
      AssertEq("bytes metadata.SizeBytes", metadata.SizeBytes, 0L);
      AssertEq("final reported BytesTransferred", probe.Last, 0L);
      byte[] downloaded = await targetRef.GetBytesAsync(0);
      AssertEq("downloaded.Length", downloaded.Length, 0);

      using (var empty = new MemoryStream(new byte[0], writable: false)) {
        metadata = await targetRef.PutStreamAsync(empty);
      }
      AssertEq("stream metadata.SizeBytes", metadata.SizeBytes, 0L);
      await targetRef.DeleteAsync();
    }

    // Payload for the controller tests: eight 256 KB pieces, so that the gates below fall on a
    // piece boundary inside the upload while keeping CI transfer time short.
    private const int CONTROLLER_TEST_PAYLOAD_SIZE = 2 * 1024 * 1024;

    private byte[] MakeControllerTestPayload(int seed) {
      var payload = new byte[CONTROLLER_TEST_PAYLOAD_SIZE];
      new System.Random(seed).NextBytes(payload);
      return payload;
    }

    private bool BytesIdentical(byte[] expected, byte[] actual) {
      if (expected.Length != actual.Length) {
        DebugLog(String.Format("Length mismatch: expected {0}, got {1}", expected.Length, actual.Length));
        return false;
      }
      for (int i = 0; i < expected.Length; i++) {
        if (expected[i] != actual[i]) {
          DebugLog(String.Format("Mismatch at byte {0}: expected {1}, got {2}", i, expected[i], actual[i]));
          return false;
        }
      }
      return true;
    }

    // Read-only, seekable stream over a byte array whose reads block once gateAfterBytes have been
    // handed out, until Open() is called. The upload engine streams a seekable source into one
    // request, reading it 256 KB at a time and reporting progress after each piece is written, so
    // a gate on a piece boundary lets a test act (pause, cancel) while that request is in flight
    // with exactly gateAfterBytes written and the next piece unable to start, independent of
    // network speed.
    private sealed class GatedStream : MemoryStream {
      private readonly long gateAfterBytes;
      private readonly TaskCompletionSource<bool> gate =
          new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

      public GatedStream(byte[] data, long gateAfterBytes) : base(data, writable: false) {
        this.gateAfterBytes = gateAfterBytes;
      }

      public void Open() { gate.TrySetResult(true); }

      public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                                System.Threading.CancellationToken token) {
        if (Position >= gateAfterBytes && !gate.Task.IsCompleted) {
          var canceled = new TaskCompletionSource<bool>();
          using (token.Register(() => canceled.TrySetCanceled())) {
            await Task.WhenAny(gate.Task, canceled.Task);
          }
          token.ThrowIfCancellationRequested();
        }
        // MemoryStream.ReadAsync is implemented on top of the virtual Read, so call the base
        // synchronous read directly rather than bouncing between the two overrides.
        return base.Read(buffer, offset, count);
      }

      public override int Read(byte[] buffer, int offset, int count) {
        if (Position >= gateAfterBytes && !gate.Task.IsCompleted) {
          gate.Task.Wait();
        }
        return base.Read(buffer, offset, count);
      }
    }

    private const int FIRST_CHUNK_SIZE = 256 * 1024;
    // Where TestControllerPauseResumeUpload pauses: 1 MiB into the 2 MiB payload.
    private const int PAUSE_GATE_BYTES = 4 * FIRST_CHUNK_SIZE;

    // Polls until condition holds or the timeout elapses; returns whether it held.
    private async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs) {
      var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
      while (!condition() && DateTime.UtcNow < deadline) {
        await Task.Delay(50);
      }
      return condition();
    }

    // Pause an upload once 1 MiB of it has been written (the source is gated so the next piece
    // cannot start), verify it stays parked with no further progress, resume it, and verify the
    // object round-trips byte-for-byte. Pausing cuts the request short, so the engine has to ask
    // the server what it committed and send the rest in a second request; whatever that offset
    // is, the progress seen by the caller must never go backwards.
    async Task TestControllerPauseResumeUpload() {
      var payload = MakeControllerTestPayload(0xC0FFEE);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/controller_pause_upload.bin");
      var controller = new StorageController();
      long lastReported = -1;
      bool monotonic = true;
      var progress = new StorageProgress<UploadState>(state => {
        if (state.BytesTransferred < lastReported) {
          monotonic = false;
        }
        lastReported = state.BytesTransferred;
      });

      Assert("controller.IsInProgress before start", !controller.IsInProgress);
      var source = new GatedStream(payload, PAUSE_GATE_BYTES);
      var uploadTask = targetRef.PutStreamAsync(source, null, progress, default, null, controller);
      Assert("controller.Reference", controller.Reference != null &&
             controller.Reference.Path == targetRef.Path);

      Assert("1 MiB written", await WaitUntilAsync(
          () => lastReported >= PAUSE_GATE_BYTES || uploadTask.IsCompleted, 60000));
      Assert("upload still pending at the gate", !uploadTask.IsCompleted);
      Assert("controller.Pause()", controller.Pause());
      Assert("controller.IsPaused", controller.IsPaused);
      Assert("controller.IsInProgress while paused", controller.IsInProgress);
      Assert("Pause() while paused returns false", !controller.Pause());

      // Let the engine run into the pause gate; it must not send the next piece.
      source.Open();
      long bytesWhilePaused = lastReported;
      await Task.Delay(1500);
      Assert("upload still pending while paused", !uploadTask.IsCompleted);
      AssertEq("no progress while paused", lastReported, bytesWhilePaused);
      Assert("controller.Resume()", controller.Resume());
      Assert("Resume() while running returns false", !controller.Resume());

      var metadata = await uploadTask;
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, (long)payload.Length);
      AssertEq("final BytesTransferred", lastReported, (long)payload.Length);
      Assert("upload progress monotonic across pause and resume", monotonic);
      Assert("!controller.IsPaused after completion", !controller.IsPaused);
      Assert("!controller.IsInProgress after completion", !controller.IsInProgress);
      Assert("Pause() after completion returns false", !controller.Pause());

      byte[] downloaded = await targetRef.GetBytesAsync(0);
      Assert("downloaded bytes identical", BytesIdentical(payload, downloaded));
      AssertEq("downloaded SHA-256", Sha256(downloaded), Sha256(payload));
      await targetRef.DeleteAsync();
    }

    // A download started with a paused controller must stay parked (no request, no progress) until
    // Resume() is called, then complete with identical bytes. If the network is slow enough for a
    // progress callback to arrive mid-stream, the download is additionally paused and resumed
    // there, which exercises the HTTP Range resume path.
    async Task TestControllerPauseResumeDownload() {
      var payload = MakeControllerTestPayload(0xD0C5);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/controller_pause_download.bin");
      await targetRef.PutBytesAsync(payload);

      var controller = new StorageController();
      int progressCallbacks = 0;
      long lastReported = -1;
      bool pausedMidStream = false;
      var progress = new StorageProgress<DownloadState>(state => {
        progressCallbacks++;
        lastReported = state.BytesTransferred;
        if (!pausedMidStream && state.BytesTransferred > 0 &&
            state.BytesTransferred < payload.Length) {
          pausedMidStream = controller.Pause();
        }
      });

      Assert("Pause() before start", controller.Pause());
      var downloadTask = targetRef.GetBytesAsync(0, progress, default, controller);
      Assert("controller.IsInProgress while parked", controller.IsInProgress);
      await Task.Delay(1500);
      Assert("download still pending while paused from start", !downloadTask.IsCompleted);
      AssertEq("no progress while paused from start", progressCallbacks, 0);
      Assert("controller.Resume()", controller.Resume());

      await WaitUntilAsync(() => pausedMidStream || downloadTask.IsCompleted, 60000);
      // A mid-stream Pause() is opportunistic: on a fast link it can land after the engine has
      // passed its last pause check, in which case the download simply completes. Give the engine
      // a moment to either park at the pause gate or finish, and only then assert on a parked one.
      await Task.Delay(500);
      if (pausedMidStream && !downloadTask.IsCompleted && controller.IsPaused) {
        long bytesWhilePaused = lastReported;
        await Task.Delay(1500);
        Assert("download still pending while paused mid-stream", !downloadTask.IsCompleted);
        AssertEq("no progress while paused mid-stream", lastReported, bytesWhilePaused);
        Assert("controller.Resume() mid-stream", controller.Resume());
      } else {
        DebugLog("Download finished before a mid-stream pause took effect; Range resume not " +
                 "exercised here.");
      }

      byte[] downloaded = await downloadTask;
      Assert("!controller.IsPaused after completion", !controller.IsPaused);
      Assert("!controller.IsInProgress after completion", !controller.IsInProgress);
      Assert("downloaded bytes identical", BytesIdentical(payload, downloaded));
      await targetRef.DeleteAsync();
    }

    // Cancel an upload through the controller (no CancellationToken involved) after its first
    // 256 KB were written and verify the task ends Canceled, exactly as it would with a token.
    async Task TestControllerCancelUpload() {
      var payload = MakeControllerTestPayload(0xCA7CE1);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/controller_cancel_upload.bin");
      var controller = new StorageController();
      long lastReported = -1;
      var source = new GatedStream(payload, FIRST_CHUNK_SIZE);
      var uploadTask = targetRef.PutStreamAsync(
          source,
          null,
          new StorageProgress<UploadState>(state => { lastReported = state.BytesTransferred; }),
          default,
          null,
          controller);
      Assert("first 256 KB written", await WaitUntilAsync(
          () => lastReported >= FIRST_CHUNK_SIZE || uploadTask.IsCompleted, 60000));
      Assert("upload still pending at the gate", !uploadTask.IsCompleted);
      Assert("controller.Cancel()", controller.Cancel());
      Assert("controller.IsCanceled", controller.IsCanceled);
      Assert("!controller.IsInProgress after cancel", !controller.IsInProgress);
      source.Open();
      try {
        await uploadTask;
        Assert("Expected OperationCanceledException", false);
      } catch (OperationCanceledException) {
        Assert("uploadTask.IsCanceled", uploadTask.IsCanceled);
        Assert("!uploadTask.IsFaulted", !uploadTask.IsFaulted);
        Assert("Cancel() after cancel returns false", !controller.Cancel());
        Assert("Resume() after cancel returns false", !controller.Resume());
      }
    }

    // Pause() before the controller is attached must start the transfer parked; the task stays
    // pending until Resume() is called. Also verifies a controller can be reused once its
    // previous transfer has finished, and cannot be shared by two live transfers.
    async Task TestControllerPauseBeforeStart() {
      var payload = Encoding.UTF8.GetBytes(SMALL_FILE_CONTENTS);
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(SMALL_FILE_PATH);
      var controller = new StorageController();
      Assert("Pause() before start", controller.Pause());
      Assert("IsPaused before start", controller.IsPaused);

      int progressCallbacks = 0;
      var uploadTask = targetRef.PutBytesAsync(
          payload, null, new StorageProgress<UploadState>(_ => progressCallbacks++), default, null,
          controller);
      await Task.Delay(2000);
      Assert("upload still pending while paused from start", !uploadTask.IsCompleted);
      AssertEq("no progress while paused from start", progressCallbacks, 0);
      Assert("controller.IsPaused", controller.IsPaused);
      Assert("controller.Resume()", controller.Resume());
      var metadata = await uploadTask;
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, (long)payload.Length);

      // Reuse the same controller for a second transfer now that the first has finished.
      byte[] downloaded = await targetRef.GetBytesAsync(0, null, default, controller);
      AssertEq("downloaded.Length", downloaded.Length, payload.Length);

      // A controller still attached to a live transfer cannot be handed to a second one.
      var busyController = new StorageController();
      busyController.Pause();
      var parked = targetRef.GetBytesAsync(0, null, default, busyController);
      bool threw = false;
      try {
        targetRef.GetBytesAsync(0, null, default, busyController);
      } catch (InvalidOperationException) {
        threw = true;
      }
      Assert("second attach throws InvalidOperationException", threw);
      busyController.Resume();
      await parked;
    }

    // A paused transfer must hand its scheduler slot back: with only two concurrent upload slots
    // (and three download slots), parking two uploads and three downloads must not stop an
    // unrelated upload and download from completing.
    async Task TestPausedTransfersDoNotBlockOthers() {
      var payload = Encoding.UTF8.GetBytes(SMALL_FILE_CONTENTS);
      var parkedRef = FirebaseStorage.DefaultInstance.GetReference(SMALL_FILE_PATH);
      await parkedRef.PutBytesAsync(payload);

      var controllers = new List<StorageController>();
      var parkedTasks = new List<Task>();
      for (int i = 0; i < 2; ++i) {
        var controller = new StorageController();
        controller.Pause();
        controllers.Add(controller);
        parkedTasks.Add(parkedRef.PutBytesAsync(payload, null, null, default, null, controller));
      }
      for (int i = 0; i < 3; ++i) {
        var controller = new StorageController();
        controller.Pause();
        controllers.Add(controller);
        parkedTasks.Add(parkedRef.GetBytesAsync(0, null, default, controller));
      }
      // Give the parked transfers time to be scheduled and reach their pause gates.
      await Task.Delay(1000);
      Assert("parked transfers still pending", parkedTasks.TrueForAll(t => !t.IsCompleted));

      var activeRef = FirebaseStorage.DefaultInstance.GetReference(SMALL_FILE_PATH + ".active");
      var activeUpload = activeRef.PutBytesAsync(payload);
      var activeDownload = parkedRef.GetBytesAsync(0);
      var timeout = Task.Delay(30000);
      Task finished = await Task.WhenAny(Task.WhenAll(activeUpload, activeDownload), timeout);
      Assert("upload/download completed while 2 uploads + 3 downloads are paused",
             finished != timeout);
      AssertEq("activeUpload.Result.SizeBytes", (await activeUpload).SizeBytes, (long)payload.Length);
      AssertEq("activeDownload.Result.Length", (await activeDownload).Length, payload.Length);

      foreach (var controller in controllers) {
        Assert("controller.Resume()", controller.Resume());
      }
      await Task.WhenAll(parkedTasks);
      await activeRef.DeleteAsync();
    }

    // Verify resumable multi-chunk upload surfaces a non-null UploadSessionUri and can resume from it.
    async Task TestUploadSessionUriAndResume() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(LARGE_FILE_PATH);
      var payload = Encoding.UTF8.GetBytes(LARGE_FILE_CONTENTS);
      Uri capturedSessionUri = null;
      var metadata = await targetRef.PutBytesAsync(
          payload,
          null,
          new StorageProgress<UploadState>(state => {
            if (state.UploadSessionUri != null) {
              capturedSessionUri = state.UploadSessionUri;
            }
          }));
      Assert("capturedSessionUri != null", capturedSessionUri != null);
      AssertEq("metadata.SizeBytes", metadata.SizeBytes, payload.Length);

      var resumedMetadata = await targetRef.PutBytesAsync(
          payload,
          null,
          null,
          default,
          capturedSessionUri);
      Assert("resumedMetadata != null", resumedMetadata != null);
      AssertEq("resumedMetadata.SizeBytes", resumedMetadata.SizeBytes, payload.Length);
    }

    // Non-seekable read-only stream over a byte array that throws an IOException once
    // failAfterBytes have been read. Used to simulate an upload interrupted mid-transfer.
    private sealed class FaultingNonSeekableStream : Stream {
      private readonly byte[] data;
      private readonly long failAfterBytes;
      private long position;

      public FaultingNonSeekableStream(byte[] data, long failAfterBytes = -1) {
        this.data = data;
        this.failAfterBytes = failAfterBytes;
      }

      public override bool CanRead => true;
      public override bool CanSeek => false;
      public override bool CanWrite => false;
      public override long Length => throw new NotSupportedException();
      public override long Position {
        get => position;
        set => throw new NotSupportedException();
      }
      public override void Flush() { }
      public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
      public override void SetLength(long value) => throw new NotSupportedException();
      public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

      public override int Read(byte[] buffer, int offset, int count) {
        if (failAfterBytes >= 0 && position >= failAfterBytes) {
          throw new IOException("Simulated upload stream failure.");
        }
        int available = (int)Math.Min(count, data.Length - position);
        if (failAfterBytes >= 0) {
          available = (int)Math.Min(available, failAfterBytes - position);
        }
        if (available <= 0) return 0;
        Array.Copy(data, position, buffer, offset, available);
        position += available;
        return available;
      }
    }

    // Interrupt a multi-chunk upload after the first chunk is committed (without canceling the
    // session), then resume from the captured UploadSessionUri using a non-seekable stream and
    // verify the final object matches the original payload byte-for-byte.
    async Task TestUploadPartialSessionResume() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(LARGE_FILE_PATH);
      var payload = Encoding.UTF8.GetBytes(LARGE_FILE_CONTENTS);
      // The first chunk is 256 KB; fail while reading the second chunk.
      long failAfter = 256 * 1024 + 4096;
      Assert("payload larger than first chunk", payload.Length > failAfter);

      Uri capturedSessionUri = null;
      long lastBytesTransferred = 0;
      bool faulted = false;
      try {
        await targetRef.PutStreamAsync(
            new FaultingNonSeekableStream(payload, failAfter),
            null,
            new StorageProgress<UploadState>(state => {
              if (state.UploadSessionUri != null) {
                capturedSessionUri = state.UploadSessionUri;
              }
              lastBytesTransferred = Math.Max(lastBytesTransferred, state.BytesTransferred);
            }));
      } catch (IOException) {
        faulted = true;
      }
      Assert("interrupted upload faulted", faulted);
      Assert("capturedSessionUri != null", capturedSessionUri != null);
      Assert("first chunk committed before fault", lastBytesTransferred >= 256 * 1024);

      long firstResumedProgress = -1;
      var resumedMetadata = await targetRef.PutStreamAsync(
          new FaultingNonSeekableStream(payload),
          null,
          new StorageProgress<UploadState>(state => {
            if (firstResumedProgress < 0 && state.BytesTransferred > 0) {
              firstResumedProgress = state.BytesTransferred;
            }
          }),
          default,
          capturedSessionUri);
      Assert("resumedMetadata != null", resumedMetadata != null);
      AssertEq("resumedMetadata.SizeBytes", resumedMetadata.SizeBytes, payload.Length);
      Assert("resume started from server offset",
             firstResumedProgress >= 256 * 1024);

      var downloaded = await targetRef.GetBytesAsync(0);
      AssertEq("downloaded.Length", downloaded.Length, payload.Length);
      for (int i = 0; i < payload.Length; ++i) {
        if (downloaded[i] != payload[i]) {
          Assert(String.Format("downloaded[{0}] matches payload", i), false);
        }
      }
    }

    // Verify GetBytesAsync faults with IndexOutOfRangeException when maxDownloadSizeBytes is exceeded.
    Task TestDownloadIntoSmallBuffer() {
      return TestUploadBytesSmallFile().ContinueWithOnMainThread((uploadTask) => {
        if (uploadTask.IsFaulted || uploadTask.IsCanceled) return uploadTask;
        return GetStorageReference().GetBytesAsync(SMALL_FILE_CONTENTS.Length - 1)
            .ContinueWithOnMainThread((downloadTask) => {
              Assert("downloadTask.IsFaulted", downloadTask.IsFaulted);
              var innerException = (new List<Exception>(downloadTask.Exception.InnerExceptions))[0];
              Assert("innerException is IndexOutOfRangeException",
                     innerException is IndexOutOfRangeException);
              return CompletedTask();
            }).Unwrap();
      }).Unwrap();
    }

    // Verify the zero-copy Task<Stream> GetStreamAsync() overload streams object contents directly.
    async Task TestGetStreamAsyncDirect() {
      await TestUploadBytesSmallFile();
      var targetRef = GetStorageReference();
      using (var stream = await targetRef.GetStreamAsync()) {
        using (var reader = new StreamReader(stream, Encoding.UTF8)) {
          string downloaded = await reader.ReadToEndAsync();
          AssertEq("downloaded", downloaded, SMALL_FILE_CONTENTS);
        }
      }
    }

    // Verify mid-transfer CancellationToken cancellation transitions the task to IsCanceled
    // (!IsFaulted). The source is gated after the first 256 KB so the cancellation always lands
    // while the upload request is in flight.
    async Task TestRealMidTransferCancelation() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(
          "this_is_a/test_path/to_a/token_cancel_upload.bin");
      var payload = MakeControllerTestPayload(0x7E57);
      using (var cts = new System.Threading.CancellationTokenSource()) {
        long lastReported = -1;
        var source = new GatedStream(payload, FIRST_CHUNK_SIZE);
        var uploadTask = targetRef.PutStreamAsync(
            source,
            null,
            new StorageProgress<UploadState>(state => { lastReported = state.BytesTransferred; }),
            cts.Token);
        Assert("first 256 KB written", await WaitUntilAsync(
            () => lastReported >= FIRST_CHUNK_SIZE || uploadTask.IsCompleted, 60000));
        Assert("upload still pending at the gate", !uploadTask.IsCompleted);
        cts.Cancel();
        source.Open();
        try {
          await uploadTask;
          Assert("Expected OperationCanceledException", false);
        } catch (OperationCanceledException) {
          Assert("uploadTask.IsCanceled", uploadTask.IsCanceled);
          Assert("!uploadTask.IsFaulted", !uploadTask.IsFaulted);
        }
      }
    }

    // Verify concurrency throttling gates parallel uploads, downloads, and metadata commands cleanly.
    async Task TestConcurrentTransfersThrottling() {
      string baseFolder = "test_concurrency_" + Guid.NewGuid().ToString() + "/";
      var payload = Encoding.UTF8.GetBytes(SMALL_FILE_CONTENTS);
      var uploadTasks = new List<Task<StorageMetadata>>();
      var refs = new List<StorageReference>();

      for (int i = 0; i < 4; i++) {
        var itemRef = FirebaseStorage.DefaultInstance.GetReference(baseFolder + "item_" + i + ".txt");
        refs.Add(itemRef);
        uploadTasks.Add(itemRef.PutBytesAsync(payload));
      }
      await Task.WhenAll(uploadTasks);

      var downloadTasks = new List<Task<byte[]>>();
      foreach (var itemRef in refs) {
        downloadTasks.Add(itemRef.GetBytesAsync(1024));
      }
      var downloadedResults = await Task.WhenAll(downloadTasks);
      foreach (var resultBytes in downloadedResults) {
        AssertEq("resultBytes.Length", resultBytes.Length, payload.Length);
      }

      var deleteTasks = new List<Task>();
      foreach (var itemRef in refs) {
        deleteTasks.Add(itemRef.DeleteAsync());
      }
      await Task.WhenAll(deleteTasks);
    }

    // Verify that operations targeting the bucket root (empty object path) fail fast with
    // StorageException rather than issuing malformed HTTP requests to ".../o?name=".
    async Task TestRootReferenceRejected() {
      var root = FirebaseStorage.DefaultInstance.RootReference;
      Func<Func<Task>, string, Task> assertRootRejected = async (op, label) => {
        bool caughtStorageException = false;
        try {
          await op();
        } catch (StorageException ex) {
          caughtStorageException = true;
          AssertEq(label + " ErrorCode", ex.ErrorCode, StorageException.ErrorUnknown);
        }
        Assert(label + " threw StorageException", caughtStorageException);
      };

      await assertRootRejected(() => root.GetBytesAsync(1024), "Root.GetBytesAsync");
      await assertRootRejected(() => root.GetMetadataAsync(), "Root.GetMetadataAsync");
      await assertRootRejected(() => root.GetDownloadUrlAsync(), "Root.GetDownloadUrlAsync");
      await assertRootRejected(() => root.DeleteAsync(), "Root.DeleteAsync");
      await assertRootRejected(() => root.PutBytesAsync(new byte[] { 1, 2, 3 }), "Root.PutBytesAsync");
      await assertRootRejected(() => root.GetStreamAsync(), "Root.GetStreamAsync");
    }

    // Verify that passing null for standard metadata fields or custom metadata keys in
    // UpdateMetadataAsync serializes JSON null and clears/deletes those fields on the server.
    async Task TestDeleteCustomMetadataAndClearStandardFields() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(METADATA_TEST_FILE_PATH);
      var payload = Encoding.UTF8.GetBytes(SMALL_FILE_CONTENTS);
      var initialChange = new MetadataChange {
        CacheControl = "no-cache",
        ContentLanguage = "en",
        CustomMetadata = new Dictionary<string, string> {
          { "keep_key", "keep_val" },
          { "delete_key", "delete_val" }
        }
      };
      var uploaded = await targetRef.PutBytesAsync(payload, initialChange);
      AssertEq("initial CacheControl", uploaded.CacheControl, "no-cache");
      AssertEq("initial ContentLanguage", uploaded.ContentLanguage, "en");
      AssertEq("initial keep_key", uploaded.GetCustomMetadata("keep_key"), "keep_val");
      AssertEq("initial delete_key", uploaded.GetCustomMetadata("delete_key"), "delete_val");

      var clearChange = new MetadataChange {
        CacheControl = null,
        ContentLanguage = null,
        CustomMetadata = new Dictionary<string, string> {
          { "delete_key", null }
        }
      };
      var updated = await targetRef.UpdateMetadataAsync(clearChange);
      AssertEq("cleared CacheControl", updated.CacheControl, "");
      AssertEq("cleared ContentLanguage", updated.ContentLanguage, "");
      AssertEq("preserved keep_key", updated.GetCustomMetadata("keep_key"), "keep_val");
      Assert("deleted delete_key is null", updated.GetCustomMetadata("delete_key") == null);
    }

    // Verify that opening more than MaxConcurrentDownloads (3) streams via GetStreamAsync()
    // without disposing them does not starve subsequent downloads.
    async Task TestUndisposedGetStreamAsyncDoesNotStarveDownloads() {
      await TestUploadBytesSmallFile();
      var targetRef = GetStorageReference();
      var leakedStreams = new List<Stream>();
      try {
        for (int i = 0; i < 4; i++) {
          leakedStreams.Add(await targetRef.GetStreamAsync());
        }
        var downloaded = await targetRef.GetBytesAsync(1024);
        AssertEq("downloaded.Length", downloaded.Length, SMALL_FILE_CONTENTS.Length);
      } finally {
        foreach (var s in leakedStreams) {
          s.Dispose();
        }
      }
    }

    // Verify PutStreamAsync from a seekable stream with a non-zero initial Position uploads only
    // the remaining slice starting at stream.Position.
    async Task TestUploadSeekableStreamFromNonZeroPosition() {
      var targetRef = FirebaseStorage.DefaultInstance.GetReference(SMALL_FILE_PATH);
      byte[] prefix = Encoding.UTF8.GetBytes("0123456789ABCDEF");
      byte[] body = Encoding.UTF8.GetBytes(SMALL_FILE_CONTENTS);
      byte[] combined = new byte[prefix.Length + body.Length];
      Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
      Buffer.BlockCopy(body, 0, combined, prefix.Length, body.Length);

      using (var ms = new MemoryStream(combined, writable: false)) {
        ms.Position = prefix.Length;
        var metadata = await targetRef.PutStreamAsync(ms);
        AssertEq("metadata.SizeBytes", metadata.SizeBytes, body.Length);
      }

      var downloaded = await targetRef.GetBytesAsync(1024);
      AssertEq("downloaded", Encoding.UTF8.GetString(downloaded), SMALL_FILE_CONTENTS);
    }

    // Verify GetFileAsync downloads to a temporary file first and does not clobber a pre-existing
    // destination file if the download fails.
    async Task TestGetFileAsyncPreservesExistingFileOnFailure() {
      string tempFile = Path.Combine(Path.GetTempPath(), "fb_storage_preserve_" + Guid.NewGuid().ToString("N") + ".txt");
      const string originalContent = "original pre-existing file content";
      try {
        File.WriteAllText(tempFile, originalContent);
        var missingRef = FirebaseStorage.DefaultInstance.GetReference(NON_EXISTANT_FILE_PATH);
        bool faulted = false;
        try {
          await missingRef.GetFileAsync(tempFile);
        } catch (StorageException) {
          faulted = true;
        }
        Assert("missingRef.GetFileAsync faulted", faulted);
        Assert("pre-existing destination file still exists", File.Exists(tempFile));
        AssertEq("pre-existing destination file contents preserved",
                 File.ReadAllText(tempFile), originalContent);
        // The download is staged in "<destination>.<guid>.fbdownload"; make sure it was removed.
        string[] leftoverTempFiles = Directory.GetFiles(
            Path.GetDirectoryName(tempFile), Path.GetFileName(tempFile) + ".*.fbdownload");
        AssertEq("temp .fbdownload files cleaned up", leftoverTempFiles.Length, 0);
      } finally {
        if (File.Exists(tempFile)) {
          File.Delete(tempFile);
        }
      }
    }
  }
}
