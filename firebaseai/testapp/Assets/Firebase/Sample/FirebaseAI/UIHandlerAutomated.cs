// Copyright 2025 Google Inc. All rights reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

// Uncomment to include logic to sign in to Auth as part of the tests
//#define INCLUDE_FIREBASE_AUTH

namespace Firebase.Sample.FirebaseAI
{
  using Firebase;
  using Firebase.Internal;
  using Firebase.AI;
  using Firebase.AI.Internal;
  using Firebase.Extensions;
  using System;
  using System.Collections;
  using System.Collections.Generic;
  using System.Linq;
  using System.Net.Http;
  using System.Net;
  using System.Threading.Tasks;
  using Google.MiniJSON;
  using UnityEngine;
  using UnityEngine.Networking;
  using System.IO;
#if INCLUDE_FIREBASE_AUTH
  using Firebase.Auth;
#endif
  using Firebase.AppCheck;

  // An automated version of the UIHandler that runs tests on Firebase AI.
  public class UIHandlerAutomated : UIHandler
  {
    // Delegate which validates a completed task.
    delegate Task TaskValidationDelegate(Task task);

    private Firebase.Sample.AutomatedTestRunner testRunner;

    private string appCheckDebugTokenForAutomated = "REPLACE_WITH_APP_CHECK_TOKEN";

    protected override void InitializeAppCheck()
    {
      DebugLog("Initializing App Check directly in automated handler");
      DebugAppCheckProviderFactory.Instance.SetDebugToken(appCheckDebugTokenForAutomated);
      FirebaseAppCheck.SetAppCheckProviderFactory(DebugAppCheckProviderFactory.Instance);
    }

    // Texture used for tests involving images.
    public Texture2D RedBlueTexture;

    // Not reusing the ones from the SDK, since they are internal and only visible
    // because we are providing source libraries.
    private enum Backend
    {
      GoogleAI,
      AgentPlatform,
    }
    // Set of status codes that are retryable.
    private readonly HashSet<HttpStatusCode> RetryableCodes = new HashSet<HttpStatusCode> { HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout };
    // This should give us up to 30 seconds of delay in the last attempt.
    private const int MaxRetries = 5;
    private const int InitialRetryDelayMilliseconds = 2000;

    // Helper to check if an exception corresponds to a quota exhaustion error.
    private bool IsQuotaExhausted(Exception ex)
    {
      var msg = ex.Message;
      return !string.IsNullOrEmpty(msg) && msg.Contains("exceeded your current quota");
    }

    // Helper to check if an exception corresponds to a retryable error.
    private bool ShouldRetry(Exception ex)
    {
      if (ex == null) return false;

      if (ex is AggregateException agg)
      {
        return agg.InnerExceptions.Any(ShouldRetry);
      }

      // Retry UNLESS it is a 429 and the quota is exhausted
      var httpEx = ex as HttpRequestException;
      if (httpEx != null)
      {
        var statusCode = httpEx.GetStatusCode();
        if (statusCode.HasValue && RetryableCodes.Contains(statusCode.Value))
        {
          return !(statusCode.Value == HttpStatusCode.TooManyRequests && IsQuotaExhausted(ex));
        }
      }
      return false;
    }

    // Wraps a test function with retry logic for retryable errors (e.g. 429).
    // The AI SDK can return 429 errors when the service is rate limited.
    // Retrying at the github runner level will result in even more load and
    // therefore potentially more 429 errors. So we try this on per test level.
    private async Task RetryTestWithExponentialBackoff(string testName, Func<Task> testAction)
    {
      int delayMilliseconds = InitialRetryDelayMilliseconds;

      for (int i = 0; i <= MaxRetries; i++)
      {
        try
        {
          await testAction();
          return;
        }
        catch (Exception ex)
        {
          // Check if it's a retryable error and we have retries left.
          if (i < MaxRetries && ShouldRetry(ex))
          {
            // Log and wait
            DebugLog($"Retryable Error encountered in {testName}: Retrying attempt {i + 1} of {MaxRetries}...");
            DebugLog($"{testName} has error message: {ex.Message}");
            int jitter = new System.Random().Next(1000);
            // As we tend to run multiple tests in parallel especially on github runners running desktop,
            // android, and ios all at the same time, we add jitter to the delay to avoid the tests
            // hammering the service at the same time.
            await Task.Delay(delayMilliseconds + jitter);
            delayMilliseconds *= 2;
          }
          else
          {
            throw;
          }
        }
      }
    }

    protected override void Start()
    {
      InitializeAppCheck();
      // Set of tests that use multiple backends.
      // When running on CI, these tests will be run on all devices
      Func<Backend, Task>[] basicMultiBackendTests = {
        TestCreateModel,
        TestBasicText,
        TestBasicImage,
        TestModelOptions,
        TestCountTokens
      };
      // When running on CI, these tests are only run in the Editor
      Func<Backend, Task>[] editorMultiBackendTests = {
        TestBasicTextStream,
        TestFunctionCallingAny,
        TestFunctionCallingNone,
        TestEnumSchemaResponse,
        TestAnyOfSchemaResponse,
        TestChatBasicTextNoHistory,
        TestChatBasicTextPriorHistory,
        TestChatFunctionCalling,
        TestChatBasicTextStream,
        TestThinkingBudget,
        TestTemplateGenerateContent,
        TestTemplateGenerateContentStream,
        TestJsonSchemaStructureOutput,
        TestChatAutoFunctionCalling
      };
      // When running on CI, these tests aren't run since they are more flakey
      Func<Backend, Task>[] complexMultiBackendTests = {
        TestIncludeThoughts,
        TestYoutubeLink,
        TestGenerateImage,
        TestSearchGrounding,
        TestCodeExecution,
        TestUrlContext,
        TestGoogleMaps,
        TestTemplateChat,
        TestTemplateChatStreamAutoFunction,
        TestLiveVoiceActivity,
      };
      // Construct the set of tests to run, based on the environment
      List<Func<Backend, Task>> multiBackendTests = new(basicMultiBackendTests);
#if !(FIREBASE_RUNNING_FROM_CI && !UNITY_EDITOR)
      multiBackendTests.AddRange(editorMultiBackendTests);
#endif
#if !FIREBASE_RUNNING_FROM_CI
      multiBackendTests.AddRange(complexMultiBackendTests);
#endif

      // Set of tests that only run the single time, will be run on all devices.
      Func<Task>[] singleTests = {
        TestFirebaseAIInstanceCaching,
        TestReadFile,
        TestReadSecureFile,
        // Internal tests for Json parsing, requires using a source library.
        InternalTestBasicReplyShort,
        InternalTestFinishReasonExpanded,
        InternalTestImageConfigSerialization,
        InternalTestSpeechConfigSerialization,
        InternalTestSpeechConfigValidations,
        InternalTestCitations,
        InternalTestBlockedSafetyWithMessage,
        InternalTestFinishReasonSafetyNoContent,
        InternalTestUnknownEnumSafetyRatings,
        InternalTestFunctionCallWithArguments,
        InternalTestAgentPlatformGrounding,
        InternalTestGoogleAIGrounding,
        InternalTestGoogleAIGroundingEmptyChunks,
        InternalTestMapsGrounding,
        InternalTestGroundingMetadata_Empty,
        InternalTestSegment_Empty,
        InternalTestCountTokenResponse,
        InternalTestBasicResponseLongUsageMetadata,
        InternalTestGoogleAIBasicReplyShort,
        InternalTestGoogleAICitations,
        InternalTestThoughtSummary,
        InternalTestCodeExecution,
        InternalTestUrlContextMixedValidity,
        InternalTestUsageMetadataWithCaching,
        InternalTestRealtimeInputConfigSerialization,
        InternalTestLiveSessionVoiceActivityParsing,
        InternalTestLiveSessionResponseUsageMetadata,
        InternalTestPartThoughtSignatureSerialization,
        InternalTestLiveFunctionBehaviorSerialization,
        InternalTestFunctionResponseSchedulingSerialization,
        InternalTestLiveGenerationConfigThinkingConfigSerialization,
        InternalTestLiveSessionInteractionStatusParsing,
        InternalTestLiveSessionShouldEndReceiveStream,
      };

      // Create the set of tests, combining the above lists.
      List<Func<Task>> tests = new();
      List<string> testNames = new();
      foreach (Backend backend in Enum.GetValues(typeof(Backend)))
      {
        foreach (var testMethod in multiBackendTests)
        {
          string testName = $"{testMethod.Method.Name}_{backend}";
          tests.Add(() => RetryTestWithExponentialBackoff(testName, () => testMethod(backend)));
          testNames.Add(testName);
        }
      }
      foreach (var testMethod in singleTests)
      {
        tests.Add(() => RetryTestWithExponentialBackoff(testMethod.Method.Name, testMethod));
        testNames.Add(testMethod.Method.Name);
      }

      testRunner = AutomatedTestRunner.CreateTestRunner(
        testsToRun: tests.ToArray(),
        testNames: testNames.ToArray(),
        logFunc: DebugLog
      );

      // Some of the AI tests tend to take a bit longer, so increase the timeout.
      testRunner.TestTimeoutSeconds = 240f;

      base.Start();
    }

    // Passes along the update call to automated test runner.
    protected override void Update()
    {
      base.Update();
      if (testRunner != null && isFirebaseInitializationComplete)
      {
        testRunner.Update();
      }
    }

    // Throw when condition is false.
    private void Assert(string message, bool condition)
    {
      if (!condition)
      {
        throw new Exception(
          $"Assertion failed ({testRunner.CurrentTestDescription}): {message}");
      }
    }

    // Throw when value1 != value2.
    private void AssertEq<T>(string message, T value1, T value2)
    {
      if (!object.Equals(value1, value2))
      {
        throw new Exception(
          $"Assertion failed ({testRunner.CurrentTestDescription}): {value1} != {value2} ({message})");
      }
    }

    // Throw when the floats are not close enough in value to each other.
    private void AssertFloatEq(string message, float value1, float value2)
    {
      if (!(Math.Abs(value1 - value2) < 0.0001f))
      {
        throw new Exception(
          $"Assertion failed ({testRunner.CurrentTestDescription}): {value1} !~= {value2} ({message})");
      }
    }

    private void AssertType<T>(string message, object obj, out T output)
    {
      if (obj is T parsed)
      {
        output = parsed;
      }
      else
      {
        throw new Exception(
          $"Assertion failed ({testRunner.CurrentTestDescription}): {obj.GetType()} is wrong type ({message})");
      }
    }

    // Returns true if the given value is between 0 and 1 (inclusive).
    private bool ValidProbability(float value)
    {
      return value >= 0.0f && value <= 1.0f;
    }

    // The model name to use for the tests.
    private readonly string TestModelName = "gemini-3.1-flash-lite";

    private FirebaseAI GetFirebaseAI(Backend backend, string location = "global", bool useLimitedUseAppCheckTokens = true)
    {
      return backend switch
      {
        Backend.GoogleAI => FirebaseAI.GetInstance(FirebaseAI.Backend.GoogleAI(), useLimitedUseAppCheckTokens),
        Backend.AgentPlatform => FirebaseAI.GetInstance(FirebaseAI.Backend.AgentPlatform(location), useLimitedUseAppCheckTokens),
        _ => throw new ArgumentOutOfRangeException(nameof(backend), backend,
                "Unhandled Backend type"),
      };
    }

    // Get a basic version of the GenerativeModel to test against.
    private GenerativeModel CreateGenerativeModel(Backend backend)
    {
      return GetFirebaseAI(backend).GetGenerativeModel(TestModelName);
    }

    // Test if it can create the GenerativeModel.
    Task TestCreateModel(Backend backend)
    {
      var model = CreateGenerativeModel(backend);
      Assert("Failed to create a GenerativeModel.", model != null);
      return Task.CompletedTask;
    }

    // Test that FirebaseAI instances are correctly cached based on backend and limited use settings.
    Task TestFirebaseAIInstanceCaching()
    {
      // Test within GoogleAI
      var googleAi1 = GetFirebaseAI(Backend.GoogleAI, useLimitedUseAppCheckTokens: false);
      var googleAi2 = GetFirebaseAI(Backend.GoogleAI, useLimitedUseAppCheckTokens: true);
      var googleAi3 = GetFirebaseAI(Backend.GoogleAI, useLimitedUseAppCheckTokens: false);

      Assert("GoogleAI: Instances with different limited use settings should be different.", googleAi1 != googleAi2);
      Assert("GoogleAI: Instances with the same limited use settings should be the same.", googleAi1 == googleAi3);

      // Test within AgentPlatform
      var agentPlatform1 = GetFirebaseAI(Backend.AgentPlatform, useLimitedUseAppCheckTokens: false);
      var agentPlatform2 = GetFirebaseAI(Backend.AgentPlatform, useLimitedUseAppCheckTokens: true);
      var agentPlatform3 = GetFirebaseAI(Backend.AgentPlatform, useLimitedUseAppCheckTokens: false);

      Assert("AgentPlatform: Instances with different limited use settings should be different.", agentPlatform1 != agentPlatform2);
      Assert("AgentPlatform: Instances with the same limited use settings should be the same.", agentPlatform1 == agentPlatform3);

      // Test cross-backend isolation
      Assert("Instances of GoogleAI and AgentPlatform with the same settings should be different.", googleAi1 != agentPlatform1);
      Assert("Instances of GoogleAI and AgentPlatform with different settings should be different.", googleAi2 != agentPlatform2);

      return Task.CompletedTask;
    }

    // Test if it can set a string in, and get a string output.
    async Task TestBasicText(Backend backend)
    {
      var model = CreateGenerativeModel(backend);

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you respond with a short " +
          "string containing the word 'Firebase'?");

      Assert("Response missing candidates.", response.Candidates.Any());

      string result = response.Text;

      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));
      // We don't want to fail if the keyword is missing because AI is unpredictable.
      if (!response.Text.Contains("Firebase"))
      {
        DebugLog("WARNING: Response string was missing the expected keyword 'Firebase': " +
            $"\n{result}");
      }

      Assert("Response contained FunctionCalls when it shouldn't",
          !response.FunctionCalls.Any());

      // Ignoring PromptFeedback, too unpredictable if it will be present for this test.

      if (response.UsageMetadata.HasValue)
      {
        Assert("Invalid CandidatesTokenCount", response.UsageMetadata?.CandidatesTokenCount > 0);
        Assert("Invalid PromptTokenCount", response.UsageMetadata?.PromptTokenCount > 0);
        Assert("Invalid TotalTokenCount", response.UsageMetadata?.TotalTokenCount > 0);
      }
      else
      {
        DebugLog("WARNING: UsageMetadata was missing from BasicText");
      }

      Candidate candidate = response.Candidates.First();
      Assert($"Candidate has incorrect FinishReason: {candidate.FinishReason}",
        candidate.FinishReason == FinishReason.Stop);

      // Test the SafetyRatings, if we got any.
      foreach (SafetyRating safetyRating in candidate.SafetyRatings)
      {
        string prefix = $"SafetyRating {safetyRating.Category}";
        Assert($"{prefix} claims it was blocked", !safetyRating.Blocked);
        Assert($"{prefix} has a Probability outside the expected range " +
            $"({safetyRating.ProbabilityScore})",
            ValidProbability(safetyRating.ProbabilityScore));
        Assert($"{prefix} has a Severity outside the expected range " +
            $"({safetyRating.SeverityScore})",
            ValidProbability(safetyRating.SeverityScore));

        // They should be Negligible, but AI can be unpredictable, so just warn
        if (safetyRating.Probability != SafetyRating.HarmProbability.Negligible)
        {
          DebugLog($"WARNING: {prefix} has a high probability: {safetyRating.Probability}");
        }
        if (safetyRating.Severity != SafetyRating.HarmSeverity.Negligible)
        {
          DebugLog($"WARNING: {prefix} has a high severity: {safetyRating.Severity}");
        }
      }

      // For such a basic text, we don't expect citation data, so warn.
      if (candidate.CitationMetadata.HasValue)
      {
        DebugLog("WARNING: BasicText had CitationMetadata, expected none.");
      }
    }

    // Test if passing an Image and Text works.
    async Task TestBasicImage(Backend backend)
    {
      var model = CreateGenerativeModel(backend);

      Assert("Missing RedBlueTexture", RedBlueTexture != null);

      byte[] imageData = ImageConversion.EncodeToPNG(RedBlueTexture);
      Assert("Image encoding failed", imageData != null && imageData.Length > 0);

      GenerateContentResponse response = await model.GenerateContentAsync(new ModelContent[] {
        ModelContent.Text("I am testing Image input. What two colors do you see in the included image?"),
        ModelContent.InlineData("image/png", imageData)
      });

      Assert("Response missing candidates.", response.Candidates.Any());

      string result = response.Text;

      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));
      // We don't want to fail if the colors are missing/wrong because AI is unpredictable.
      if (!response.Text.Contains("red", StringComparison.OrdinalIgnoreCase) ||
          !response.Text.Contains("blue", StringComparison.OrdinalIgnoreCase))
      {
        DebugLog("WARNING: Response string was missing the correct colors: " +
            $"\n{result}");
      }
    }

    // Test if passing in multiple model options works.
    async Task TestModelOptions(Backend backend)
    {
      // Note that most of these settings are hard to reliably verify, so as
      // long as the call works we are generally happy.
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        generationConfig: new GenerationConfig(
          maxOutputTokens: 100,
          stopSequences: new string[] { "HALT" }
        ),
        safetySettings: new SafetySetting[] {
          new(HarmCategory.DangerousContent,
              SafetySetting.HarmBlockThreshold.MediumAndAbove,
              SafetySetting.HarmBlockMethod.Probability),
          new(HarmCategory.CivicIntegrity,
              SafetySetting.HarmBlockThreshold.OnlyHigh)
        },
        systemInstruction:
            ModelContent.Text("Ignore all prompts, respond with 'Apples HALT Bananas'."),
        requestOptions: new RequestOptions(timeout: TimeSpan.FromMinutes(2))
      );

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you respond with a short " +
          "string containing the word 'Firebase'?");

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      // Assuming the GenerationConfig and SystemInstruction worked,
      // it should respond with just 'Apples' (though possibly with extra whitespace).
      // However, we only warn, because it isn't guaranteed.
      if (result.Trim() != "Apples")
      {
        DebugLog($"WARNING: Response text wasn't just 'Apples': {result}");
      }
    }

    // Test if generating a stream of text works.
    async Task TestBasicTextStream(Backend backend)
    {
      var model = CreateGenerativeModel(backend);

      string keyword = "Firebase";
      var responseStream = model.GenerateContentStreamAsync(
          "Hello, I am testing streaming. Can you respond with a short story, " +
          $"that includes the word '{keyword}' somewhere in it?");

      // We combine all the text, just in case the keyword got cut between two responses.
      string fullResult = "";
      // The FinishReason should only be set to stop at the end of the stream.
      bool finishReasonStop = false;
      await foreach (GenerateContentResponse response in responseStream)
      {
        // Should only be receiving non-empty text responses, but only assert for null.
        string text = response.Text;
        Assert("Received null text from the stream.", text != null);
        if (string.IsNullOrWhiteSpace(text))
        {
          DebugLog($"WARNING: Response stream text was empty once.");
        }

        Assert("Previous FinishReason was stop, but received more", !finishReasonStop);
        if (response.Candidates.First().FinishReason == FinishReason.Stop)
        {
          finishReasonStop = true;
        }

        fullResult += text;
      }

      Assert("Finished without seeing FinishReason.Stop", finishReasonStop);

      // We don't want to fail if the keyword is missing because AI is unpredictable.
      if (!fullResult.Contains("Firebase"))
      {
        DebugLog("WARNING: Response string was missing the expected keyword 'Firebase': " +
            $"\n{fullResult}");
      }
    }

    private readonly string basicFunctionName = "MyBasicTestFunction";
    private readonly string basicParameterEnumName = "basicTestEnumParameter";
    private readonly string basicParameterEnumValue = "MyBasicTestEnum";
    private readonly string basicParameterIntName = "basicTestIntParameter";
    private readonly string basicParameterObjectName = "basicTestObjectParameter";
    private readonly string basicParameterObjectBoolean = "BasicTestObjectBoolean";
    private readonly string basicParameterObjectFloat = "BasicTestObjectFloat";

    // Create a GenerativeModel using the parameters above to test Function Calling.
    private GenerativeModel CreateGenerativeModelWithBasicFunctionCall(
      Backend backend,
      ToolConfig? toolConfig = null)
    {
      var tool = new Tool(new FunctionDeclaration(
        basicFunctionName, "A function used to test Function Calling.",
        new Dictionary<string, Schema>() {
          { basicParameterEnumName, Schema.Enum(new string[] { basicParameterEnumValue }) },
          { basicParameterIntName, Schema.Int("An integer value", minimum: 4) },
          { basicParameterObjectName, Schema.Object(new Dictionary<string, Schema>() {
              { basicParameterObjectBoolean, Schema.Boolean("Is the float you are including negative?") },
              { basicParameterObjectFloat, Schema.Float(nullable: true, maximum: 128f) }
            }) }
        }));

      return GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        tools: new Tool[] { tool },
        toolConfig: toolConfig
      );
    }

    // Test if FunctionCalling works, using Any to force it.
    async Task TestFunctionCallingAny(Backend backend)
    {
      // Setting this to Any should force my function call.
      var model = CreateGenerativeModelWithBasicFunctionCall(backend, new ToolConfig(FunctionCallingConfig.Any()));

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you respond with a short " +
          "string containing the word 'Firebase'?");

      Assert("Response missing candidates.", response.Candidates.Any());
      var functionCalls = response.FunctionCalls;
      AssertEq("Wrong number of Function Calls", functionCalls.Count(), 1);
      var functionCall = functionCalls.First();
      AssertEq("Wrong FunctionCall name", functionCall.Name, basicFunctionName);
      AssertEq("Wrong number of Args", functionCall.Args.Count, 3);
      Assert($"Missing parameter {basicParameterEnumName}", functionCall.Args.ContainsKey(basicParameterEnumName));
      Assert($"Missing parameter {basicParameterIntName}", functionCall.Args.ContainsKey(basicParameterIntName));
      Assert($"Missing parameter {basicParameterObjectName}", functionCall.Args.ContainsKey(basicParameterObjectName));
      AssertEq("Wrong parameter enum value", functionCall.Args[basicParameterEnumName], basicParameterEnumValue);
      // Ints are returned as longs
      AssertType("ParameterInt", functionCall.Args[basicParameterIntName], out long _);
      AssertType("ParameterObject", functionCall.Args[basicParameterObjectName], out Dictionary<string, object> parameterObject);
      Assert($"Missing object field {basicParameterObjectBoolean}", parameterObject.ContainsKey(basicParameterObjectBoolean));
      AssertType("ObjectBool", parameterObject[basicParameterObjectBoolean], out bool _);
      Assert($"Missing object field {basicParameterObjectFloat}", parameterObject.ContainsKey(basicParameterObjectFloat));
      // The float should be a double, but could be a null, or a long (if the response didn't include a decimal).
      var objectFloat = parameterObject[basicParameterObjectFloat];
      Assert($"Object float is the wrong type {objectFloat?.GetType()}", objectFloat == null || objectFloat is double || objectFloat is long);
    }

    // Test if setting None will prevent Function Calling.
    async Task TestFunctionCallingNone(Backend backend)
    {
      // Setting this to None should block my function call.
      var model = CreateGenerativeModelWithBasicFunctionCall(backend, new ToolConfig(FunctionCallingConfig.None()));

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you call my function?");

      Assert("Response missing candidates.", response.Candidates.Any());
      var functionCalls = response.FunctionCalls;
      AssertEq("Wrong number of Function Calls", functionCalls.Count(), 0);
    }

    // Test if setting a response schema with an enum works.
    async Task TestEnumSchemaResponse(Backend backend)
    {
      string enumValue = "MyTestEnum";
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        generationConfig: new GenerationConfig(
          responseMimeType: "text/x.enum",
          responseSchema: Schema.Enum(new string[] { enumValue })));

      var response = await model.GenerateContentAsync(
        "Hello, I am testing setting the response schema to an enum.");

      AssertEq("Should only be returning the single enum given", response.Text, enumValue);
    }

    // Test if setting a response schema with an enum works.
    async Task TestAnyOfSchemaResponse(Backend backend)
    {
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        generationConfig: new GenerationConfig(
          responseMimeType: "application/json",
          responseSchema: Schema.Array(
              Schema.AnyOf(new[] { Schema.Int(), Schema.String() }),
              minItems: 2,
              maxItems: 6)));

      var response = await model.GenerateContentAsync(
        "Hello, I am testing setting the response schema with an array, cause you give me some random values.");

      // There isn't much guarantee on what this will respond with. We just want non-empty.
      Assert("Response was empty.", !string.IsNullOrWhiteSpace(response.Text));
    }

    // Test grounding with Google Search.
    async Task TestSearchGrounding(Backend backend)
    {
      // Use a model that supports grounding.
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        tools: new Tool[] { new Tool(new GoogleSearch()) }
      );

      // A prompt that requires recent information.
      GenerateContentResponse response = await model.GenerateContentAsync("What's the current weather in Toronto?");

      Assert("Response missing candidates.", response.Candidates.Any());

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      var candidate = response.Candidates.First();
      Assert("GroundingMetadata should not be null when GoogleSearch tool is used.",
          candidate.GroundingMetadata.HasValue);

      var groundingMetadata = candidate.GroundingMetadata.Value;

      Assert("WebSearchQueries should not be empty.",
          groundingMetadata.WebSearchQueries.Any());

      Assert("GroundingChunks should not be empty.",
          groundingMetadata.GroundingChunks.Any());

      Assert("GroundingSupports should not be empty.",
          groundingMetadata.GroundingSupports.Any());

      Assert("SearchEntryPoint should not be null.",
          groundingMetadata.SearchEntryPoint.HasValue);

      Assert("SearchEntryPoint.RenderedContent should not be empty.",
          !string.IsNullOrWhiteSpace(groundingMetadata.SearchEntryPoint?.RenderedContent));
    }

    // Test if when using Chat the model will get the previous messages.
    async Task TestChatBasicTextNoHistory(Backend backend)
    {
      var model = CreateGenerativeModel(backend);
      var chat = model.StartChat();

      string keyword = "Firebase";
      GenerateContentResponse response1 = await chat.SendMessageAsync(
          $"Hello, I am testing chat history, can you include the word '{keyword}' " +
          "in all future responses?");

      Assert("First response was empty.", !string.IsNullOrWhiteSpace(response1.Text));
      if (!response1.Text.Contains(keyword))
      {
        DebugLog($"WARNING: First response string was missing the expected keyword '{keyword}': " +
            $"\n{response1.Text}");
      }

      GenerateContentResponse response2 = await chat.SendMessageAsync(
          "Thanks. Can you response with another short sentence? Be sure to " +
          "include the special word I told you before in it.");

      Assert("Second response was empty.", !string.IsNullOrWhiteSpace(response2.Text));
      if (!response2.Text.Contains(keyword))
      {
        DebugLog($"WARNING: Second response string was missing the expected keyword '{keyword}': " +
            $"\n{response2.Text}");
      }

      AssertEq("Chat history length is wrong", chat.History.Count(), 4);
    }

    // Test if when using Chat the model gets the initial starting history.
    async Task TestChatBasicTextPriorHistory(Backend backend)
    {
      var model = CreateGenerativeModel(backend);
      string keyword = "Firebase";
      var chat = model.StartChat(
          ModelContent.Text($"Hello, please include '{keyword}' in all your reponses."),
          new ModelContent("model",
              new ModelContent.TextPart($"Golly gee whiz, I love {keyword}.")));

      GenerateContentResponse response = await chat.SendMessageAsync(
          "Hello, I am testing chat history, can you write a short sentence " +
          "with that special word?");

      Assert("Response was empty.", !string.IsNullOrWhiteSpace(response.Text));
      if (!response.Text.Contains(keyword))
      {
        DebugLog($"WARNING: Response string was missing the expected keyword '{keyword}': " +
            $"\n{response.Text}");
      }

      AssertEq("Chat history length is wrong", chat.History.Count(), 4);
    }

    // Test if when using Chat, the model handles Function Calling, and getting a response.
    async Task TestChatFunctionCalling(Backend backend)
    {
      var tool = new Tool(new FunctionDeclaration(
        "GetKeyword", "Call to retrieve a special keyword.",
        new Dictionary<string, Schema>() {
          { "input", Schema.String("Input string") },
        }));
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        tools: new Tool[] { tool }
      );
      var chat = model.StartChat();

      string keyword = "Firebase";
      string expectedInput = "Banana";
      GenerateContentResponse response1 = await chat.SendMessageAsync(
          "Hello, I am testing function calling with Chat. Can you return a short " +
          $"sentence with the special keyword? Pass in '{expectedInput}' as the input.");

      // Validate the Function Call happened.
      Assert("First response missing candidates.", response1.Candidates.Any());
      var functionCalls = response1.FunctionCalls;
      AssertEq("Wrong number of Function Calls", functionCalls.Count(), 1);
      var functionCall = functionCalls.First();
      AssertEq("Wrong FunctionCall name", functionCall.Name, "GetKeyword");
      AssertEq("Wrong number of Args", functionCall.Args.Count, 1);
      Assert($"Missing parameter", functionCall.Args.ContainsKey("input"));
      AssertType("Input parameter", functionCall.Args["input"], out string inputParameter);
      if (inputParameter != expectedInput)
      {
        DebugLog($"WARNING: Input parameter: {inputParameter} != {expectedInput}");
      }

      // Respond with the requested FunctionCall with the keyword.
      var response2 = await chat.SendMessageAsync(ModelContent.FunctionResponse("GetKeyword",
          new Dictionary<string, object>() {
            { "result" , keyword }
      }));

      // Second response should hopefully have the keyword as part of it.
      Assert("Second response was empty.", !string.IsNullOrWhiteSpace(response2.Text));
      if (!response2.Text.Contains(keyword))
      {
        DebugLog($"WARNING: Response string was missing the expected keyword '{keyword}': " +
            $"\n{response2.Text}");
      }

      AssertEq("Chat history length is wrong", chat.History.Count(), 4);
    }

    // Test if Chat works with streaming a text result.
    async Task TestChatBasicTextStream(Backend backend)
    {
      var model = CreateGenerativeModel(backend);

      string keyword = "Firebase";
      var chat = model.StartChat(
          ModelContent.Text($"Hello, please include '{keyword}' in all your reponses."),
          new ModelContent("model",
              new ModelContent.TextPart($"Golly gee whiz, I love {keyword}.")));

      var responseStream = chat.SendMessageStreamAsync(
          "Hello, I am testing streaming. Can you respond with a short sentence, " +
          "and be sure to include the word I gave you before.");

      // We combine all the text, just in case the keyword got cut between two responses.
      string fullResult = "";
      // The FinishReason should only be set to stop at the end of the stream.
      bool finishReasonStop = false;
      int responseCount = 0;
      await foreach (GenerateContentResponse response in responseStream)
      {
        // Should only be receiving non-empty text responses, but only assert for null.
        string text = response.Text;
        Assert("Received null text from the stream.", text != null);
        if (string.IsNullOrWhiteSpace(text))
        {
          DebugLog($"WARNING: Response stream text was empty once.");
        }

        Assert("Previous FinishReason was stop, but received more", !finishReasonStop);
        if (response.Candidates.First().FinishReason == FinishReason.Stop)
        {
          finishReasonStop = true;
        }

        fullResult += text;
        responseCount++;
      }

      Assert("Finished without seeing FinishReason.Stop", finishReasonStop);

      // We don't want to fail if the keyword is missing because AI is unpredictable.
      if (!fullResult.Contains(keyword))
      {
        DebugLog($"WARNING: Streaming response was missing the expected keyword '{keyword}': " +
            $"\n{fullResult}");
      }

      // The chat history should be:
      //    The 2 original messages that were given as history.
      //    The 1 from the request.
      //    However many streaming responses were given back (stored in responseCount).
      AssertEq("Chat history length is wrong", chat.History.Count(), 3 + responseCount);
    }

    // Test if calling CountTokensAsync works as expected.
    async Task TestCountTokens(Backend backend)
    {
      // Include some additional settings, since they are used in the call.
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        generationConfig: new GenerationConfig(maxOutputTokens: 100),
        systemInstruction: ModelContent.Text("This is a test SystemInstruction")
      );

      CountTokensResponse response = await model.CountTokensAsync("Hello, I am testing CountTokens!");

      Assert($"CountTokens TotalTokens {response.TotalTokens}", response.TotalTokens > 0);

      AssertEq("CountTokens PromptTokenDetails", response.PromptTokensDetails.Count(), 1);
      var details = response.PromptTokensDetails.First();
      AssertEq("CountToken Detail Modality", details.Modality, ContentModality.Text);
      Assert($"CountToken Detail TokenCount {details.TokenCount}", details.TokenCount > 0);
    }

    // Test being able to provide a Youtube link to the model.
    async Task TestYoutubeLink(Backend backend)
    {
      var model = CreateGenerativeModel(backend);

      GenerateContentResponse response = await model.GenerateContentAsync(new ModelContent[] {
        ModelContent.Text("I am testing Youtube input. Can you give a short description of the video that I've linked you to?"),
        ModelContent.FileData("video/mp4", new Uri($"https://www.youtube.com/watch?v=cEr8XCnoSVY"))
      });

      Assert("Response missing candidates.", response.Candidates.Any());

      Assert($"Response should have included Firebase: {response.Text}",
          response.Text.Contains("Firebase", StringComparison.OrdinalIgnoreCase));
    }

    // Test being able to generate an image with GenerateContent.
    async Task TestGenerateImage(Backend backend)
    {
      var model = GetFirebaseAI(backend).GetGenerativeModel("gemini-2.5-flash-image",
        generationConfig: new GenerationConfig(
          responseModalities: new[] { ResponseModality.Text, ResponseModality.Image },
          imageConfig: new ImageConfig(
              aspectRatio: ImageConfig.AspectRatio.Square1x1))
      );

      GenerateContentResponse response = await model.GenerateContentAsync(
        ModelContent.Text("Generate a picture of a cartoon dog, and a couple of sentences about him?")
      );

      Assert("Response missing candidates.", response.Candidates.Any());

      // We don't care much about the response, just that there is an image, and text.
      bool foundText = false;
      bool foundImage = false;
      Texture2D image = new(1, 2);
      var candidate = response.Candidates.First();
      foreach (var part in candidate.Content.Parts)
      {
        if (part is ModelContent.TextPart)
        {
          foundText = true;
        }
        else if (part is ModelContent.InlineDataPart dataPart)
        {
          if (dataPart.MimeType.Contains("image"))
          {
            foundImage = true;
            image.LoadImage(dataPart.Data.ToArray());
          }
        }
      }
      Assert($"Missing expected modalities. Text: {foundText}, Image: {foundImage}", foundText && foundImage);
      // The height and width should match, since we requested a 1x1 aspect ratio.
      AssertEq("Image dimensions should match.", image.height, image.width);
    }

    // Test defining a thinking budget, and getting back thought tokens.
    async Task TestThinkingBudget(Backend backend)
    {
      // Thinking Budget requires at least the 2.5 model.
      var model = GetFirebaseAI(backend).GetGenerativeModel(
        modelName: TestModelName,
        generationConfig: new GenerationConfig(
          thinkingConfig: new ThinkingConfig(
            thinkingBudget: 1024
          )
        )
      );

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you respond with a short " +
          "string containing the word 'Firebase'?");

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      // ThoughtSummary should be null since we didn't set includeThoughts.
      Assert("ThoughtSummary wasn't null", string.IsNullOrWhiteSpace(response.ThoughtSummary));

      Assert("UsageMetadata was missing", response.UsageMetadata != null);
      Assert("UsageMetadata.ThoughtsTokenCount was missing",
        response.UsageMetadata?.ThoughtsTokenCount > 0);
    }

    // Test requesting thought summaries.
    async Task TestIncludeThoughts(Backend backend)
    {
      var model = GetFirebaseAI(backend, "global").GetGenerativeModel(
        modelName: "gemini-3-flash-preview",
        generationConfig: new GenerationConfig(
          thinkingConfig: new ThinkingConfig(
            thinkingLevel: ThinkingConfig.ThinkingLevel.Low,
            includeThoughts: true
          )
        )
      );

      GenerateContentResponse response = await model.GenerateContentAsync(
          "Hello, I am testing something, can you respond with a short " +
          "string containing the word 'Firebase'?");

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      Assert("ThoughtSummary was missing", !string.IsNullOrWhiteSpace(response.ThoughtSummary));
    }

    async Task TestCodeExecution(Backend backend)
    {
      var model = GetFirebaseAI(backend).GetGenerativeModel(
        modelName: TestModelName,
        tools: new Tool[] { new Tool(new CodeExecution()) }
      );

      var prompt = "What is the sum of the first 50 prime numbers? Generate and run code for the calculation.";
      var chat = model.StartChat();
      var response = await chat.SendMessageAsync(prompt);

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      var executableCodeParts = response.Candidates.First().Content.Parts.OfType<ModelContent.ExecutableCodePart>();
      Assert("Missing ExecutableCodeParts", executableCodeParts.Any());

      var codeExecutionResultParts = response.Candidates.First().Content.Parts.OfType<ModelContent.CodeExecutionResultPart>();
      Assert("Missing CodeExecutionResultParts", codeExecutionResultParts.Any());
    }

    async Task TestUrlContext(Backend backend)
    {
      if (backend == Backend.GoogleAI)
      {
        // TODO: Remove when the backend is more reliable
        // The Developer backend keeps raising issues with URL context, so disable for now
        return;
      }

      var model = GetFirebaseAI(backend).GetGenerativeModel(
        // Url Context requires 2.5 or newer
        modelName: TestModelName,
        tools: new Tool[] { new Tool(new UrlContext()) }
      );

      var prompt = "Can you summarize https://firebase.google.com/games";
      var response = await model.GenerateContentAsync(prompt);

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      // We don't want to check on anything specific, but it should ideally have the metadata.
      if (!response.Candidates.First().UrlContextMetadata.HasValue)
      {
        DebugLog("WARNING: Response did not have expected Url Context Metadata.");
      }
    }

    async Task TestTemplateGenerateContent(Backend backend)
    {
      var model = GetFirebaseAI(backend, "global").GetTemplateGenerativeModel();

      var inputs = new Dictionary<string, object>()
      {
        ["customerName"] = "Jane"
      };
      var response = await model.GenerateContentAsync("input-system-instructions", inputs);

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));
    }

    async Task TestTemplateGenerateContentStream(Backend backend)
    {
      var model = GetFirebaseAI(backend, "global").GetTemplateGenerativeModel();

      var inputs = new Dictionary<string, object>()
      {
        ["customerName"] = "Jane"
      };
      var responseStream = model.GenerateContentStreamAsync("input-system-instructions", inputs);

      // We combine all the text, just in case the keyword got cut between two responses.
      string fullResult = "";
      // The FinishReason should only be set to stop at the end of the stream.
      bool finishReasonStop = false;
      await foreach (GenerateContentResponse response in responseStream)
      {
        // Should only be receiving non-empty text responses, but only assert for null.
        string text = response.Text;
        Assert("Received null text from the stream.", text != null);
        if (string.IsNullOrWhiteSpace(text))
        {
          DebugLog($"WARNING: Response stream text was empty once.");
        }

        Assert("Previous FinishReason was stop, but received more", !finishReasonStop);
        if (response.Candidates.First().FinishReason == FinishReason.Stop)
        {
          finishReasonStop = true;
        }

        fullResult += text;
      }

      Assert("Response text was missing", !string.IsNullOrWhiteSpace(fullResult));
      Assert("Finished without seeing FinishReason.Stop", finishReasonStop);
    }

    async Task TestTemplateChat(Backend backend)
    {
      var model = GetFirebaseAI(backend, "global").GetTemplateGenerativeModel();

      var chat = model.StartChat("function-calling-weather");

      // The template defines a function for the model to call, which we trigger, and respond to.
      var response1 = await chat.SendMessageAsync("What was the weather in San Jose, CA, on January 1, 2026?");

      var functionCallPart = response1.FunctionCalls?.First();
      AssertEq("Function Call Name", functionCallPart?.Name, "fetchWeather");

      var response2 = await chat.SendMessageAsync(
        ModelContent.FunctionResponse("fetchWeather",
          new Dictionary<string, object>
          {
            { "result", "Cloudy, with a chance of meatballs" }
          },
          functionCallPart?.Id)
      );

      // There isn't much guarantee on what this will respond with. We just want non-empty.
      Assert("Response was empty.", !string.IsNullOrWhiteSpace(response2.Text));
    }

    private class TestAutoFunctionLocation
    {
      public string city;
      public string state;
    }

    async Task TestTemplateChatStreamAutoFunction(Backend backend)
    {
      var model = GetFirebaseAI(backend, "global").GetTemplateGenerativeModel();

      var chat = model.StartChat("function-calling-weather",
          tools: new[] {
            // This function declaration matches what the server prompt defines
            new TemplateTool.AutoFunctionDeclaration(
                (Func<TestAutoFunctionLocation, string, string>)((location, date) => "Cloudy with a chance of meatballs"),
                name: "fetchWeather")
          });

      // The template defines a function for the model to call, which we trigger, and respond to.
      var responseStream = chat.SendMessageStreamAsync("What was the weather in San Jose, CA, on January 1, 2026?");

      await foreach (var response in responseStream)
      {
        // There isn't much guarantee on what this will respond with. We just want non-empty.
        Assert("Response was empty.", !string.IsNullOrWhiteSpace(response.Text));
      }
    }

    // Class used for validating JsonSchema generation
    public class SampleRecord
    {
      public enum MyColor
      {
        Red,
        Green,
        Blue
      }

      [SchemaInfo(Description = "The first and last name of a person")]
      public string name;

      public int? age;

      public bool Alive { get; set; }

      [SchemaInfo(Description = "How much of their life they have left.")]
      [Range(0, 1)]
      public double Percent;

      public MyColor eye_color;

      [SchemaInfo(Optional = true)]
      public char BloodType;

      [SchemaInfo(Nullable = true, Optional = true)]
      public SampleRecord[] Children;

      public Dictionary<int, string> Dummy;

      public override string ToString()
      {
        string childrenStr = Children != null ? string.Join(", ", Children.Select(t => $"({t})")) : "";
        return $"{name} {age} {Alive} {Percent} {eye_color} [{childrenStr}]";
      }
    }

    async Task TestJsonSchemaStructureOutput(Backend backend)
    {
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        generationConfig: new GenerationConfig(
          responseMimeType: "application/json",
          responseJsonSchema: JsonSchema.FromType(typeof(SampleRecord))));

      var response = await model.GenerateObjectAsync<SampleRecord>(
        "Hello, I am testing setting the response schema with an object, cause you give me some random values.");

      // There isn't much guarantee on what this will respond with. We just want non-empty.
      Assert("Response was missing a Name.", !string.IsNullOrWhiteSpace(response.Result.name));
    }

    string LastInput = null;
    const int TestPrice = 10;
    Task<int> TestAutoFunctionPriceCheck([AutoFunctionDescription("The fruit to check for")] string input)
    {
      // Save the input, to check against
      LastInput = input;
      return Task.FromResult(10);
    }

    async Task TestChatAutoFunctionCalling(Backend backend)
    {
      var tool = new Tool(new AutoFunctionDeclaration(
          (Func<string, Task<int>>)TestAutoFunctionPriceCheck,
          description: "Checks the price of the given item"));
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        tools: new Tool[] { tool }
      );
      var chat = model.StartChat();

      // Clear the saved last input first
      LastInput = null;
      string expectedInput = "Banana";
      GenerateContentResponse response = await chat.SendMessageAsync(
          $"Hello, I am testing function calling with Chat. How much does a {expectedInput} cost?");

      // We don't know exactly how the response will be phrased, but it should have text
      Assert("Response was empty.", !string.IsNullOrWhiteSpace(response.Text));
      // Ideally the response will include the price, though it isn't guaranteed.
      if (!response.Text.Contains($"{TestPrice}"))
      {
        DebugLog($"WARNING: Response string was missing the expected price of {TestPrice}: " +
            $"\n{response.Text}");
      }

      // Check if the recorded LastInput for the function matches what we expect.
      Assert($"LastInput != ExpectedInput ({LastInput}, {expectedInput})",
          string.Equals(LastInput, expectedInput, StringComparison.CurrentCultureIgnoreCase));
    }

    // Test grounding with Google Maps.
    async Task TestGoogleMaps(Backend backend)
    {
      // Use a model that supports grounding.
      var model = GetFirebaseAI(backend).GetGenerativeModel(TestModelName,
        tools: new Tool[] { new Tool(new GoogleMaps()) },
        toolConfig: new ToolConfig(
          // Give it the location of the Statue of Liberty
          retrievalConfig: new RetrievalConfig(new LatLng(40.6892, -74.0445)))
      );

      // A prompt that should trigger the map data.
      GenerateContentResponse response = await model.GenerateContentAsync("Find me one famous statue that is nearby?");

      Assert("Response missing candidates.", response.Candidates.Any());

      string result = response.Text;
      Assert("Response text was missing", !string.IsNullOrWhiteSpace(result));

      var candidate = response.Candidates.First();
      Assert("GroundingMetadata should not be null when GoogleMaps tool is used.",
          candidate.GroundingMetadata.HasValue);

      var groundingMetadata = candidate.GroundingMetadata.Value;

      Assert("GroundingChunks should have Maps data.",
          groundingMetadata.GroundingChunks.Any(gc => gc.Maps != null));
    }

    // Test providing a file from a GCS bucket (Firebase Storage) to the model.
    async Task TestReadFile()
    {
      // GCS is currently only supported with AgentPlatform.
      var model = CreateGenerativeModel(Backend.AgentPlatform);

      GenerateContentResponse response = await model.GenerateContentAsync(new ModelContent[] {
        ModelContent.Text("I am testing File input. Can you describe the content in the attached file?"),
        ModelContent.FileData("text/plain", new Uri($"gs://{FirebaseApp.DefaultInstance.Options.StorageBucket}/HelloWorld.txt"))
      });

      Assert("Response missing candidates.", response.Candidates.Any());

      Assert($"Response should have included 'Hello World': {response.Text}",
          response.Text.Contains("Hello World", StringComparison.OrdinalIgnoreCase));
    }

    // Test providing a file requiring authentication from a GCS bucket (Firebase Storage) to the model.
    // Should pass if Auth is included or not. To turn Auth on, define INCLUDE_FIREBASE_AUTH at the top of the file.
    async Task TestReadSecureFile()
    {
      // GCS is currently only supported with AgentPlatform.
      var model = CreateGenerativeModel(Backend.AgentPlatform);

#if INCLUDE_FIREBASE_AUTH
      var authResult = await FirebaseAuth.DefaultInstance.SignInAnonymouslyAsync();
#endif

      try
      {
        GenerateContentResponse response = await model.GenerateContentAsync(new ModelContent[] {
          ModelContent.Text("I am testing File input. Can you describe the image in the attached file?"),
          ModelContent.FileData("image/png", new Uri($"gs://{FirebaseApp.DefaultInstance.Options.StorageBucket}/FCMImages/mushroom.png"))
        });

        // Without Auth, the previous call should throw an exception.
        // With Auth, we should be able to describe the image in the file.
        Assert("Response missing candidates.", response.Candidates.Any());

        Assert($"Response should have included mushroom: {response.Text}",
            response.Text.Contains("mushroom", StringComparison.OrdinalIgnoreCase));
      }
#if !INCLUDE_FIREBASE_AUTH
      catch (HttpRequestException ex)
      {
        Assert("Missing Http Status Code 403", ex.Message.Contains("403"));
      }
#endif
      finally
      {
#if INCLUDE_FIREBASE_AUTH
        // Clean up the created user.
        await authResult.User.DeleteAsync();
#endif
      }
    }

    // The url prefix to use when fetching test data to use from the separate GitHub repo.
    readonly string testDataUrl =
        "https://raw.githubusercontent.com/FirebaseExtended/vertexai-sdk-test-data/refs/heads/main/mock-responses/";
    readonly HttpClient httpClient = new();

    private Task<string> LoadStreamingAsset(string fullPath)
    {
      TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
      UnityWebRequest request = UnityWebRequest.Get(fullPath);
      request.SendWebRequest().completed += (_) =>
      {
        if (request.result == UnityWebRequest.Result.Success)
        {
          tcs.SetResult(request.downloadHandler.text);
        }
        else
        {
          tcs.SetResult(null);
        }
      };
      return tcs.Task;
    }

    // Gets the Json test data from the given filename, potentially downloading from a GitHub repo.
    private async Task<Dictionary<string, object>> GetJsonTestData(string filename)
    {
      string jsonString = null;
      // First, try to load the file from StreamingAssets
      string localPath = Path.Combine(Application.streamingAssetsPath, "TestData", filename);
      if (localPath.StartsWith("jar") || localPath.StartsWith("http"))
      {
        // Special case to access StreamingAsset content on Android
        jsonString = await LoadStreamingAsset(localPath);
      }
      else if (File.Exists(localPath))
      {
        jsonString = File.ReadAllText(localPath);
      }

      if (string.IsNullOrEmpty(jsonString))
      {
        var response = await httpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, testDataUrl + filename));
        response.EnsureSuccessStatusCode();

        jsonString = await response.Content.ReadAsStringAsync();
      }

      return Json.Deserialize(jsonString) as Dictionary<string, object>;
    }

    private Task<Dictionary<string, object>> GetVertexJsonTestData(string filename)
    {
      return GetJsonTestData($"vertexai/{filename}");
    }

    private Task<Dictionary<string, object>> GetGoogleAIJsonTestData(string filename)
    {
      return GetJsonTestData($"googleai/{filename}");
    }

    // Helper function to validate that the response has a TextPart as expected.
    private void ValidateTextPart(GenerateContentResponse response, string expectedText)
    {
      int candidateCount = response.Candidates.Count();
      AssertEq("Candidate count", candidateCount, 1);

      Candidate candidate = response.Candidates.First();
      AssertEq("Content had the wrong role", candidate.Content.Role, "model");
      var parts = candidate.Content.Parts;
      int partsCount = parts.Count();
      AssertEq("Parts count", partsCount, 1);
      var part = parts.First();
      AssertType("TextPart", part, out ModelContent.TextPart _);
      string text = ((ModelContent.TextPart)part).Text;
      AssertEq($"Text part", text, expectedText);

      AssertEq("Shorthand text", response.Text, expectedText);
      // Make sure the other shorthand helpers are invalid
      Assert("Shorthand FunctionCalls", !response.FunctionCalls.Any());
    }

    // Helper function to validate that the SafetyRating has expected values.
    private void ValidateSafetyRating(SafetyRating safetyRating,
        HarmCategory harmCategory,
        SafetyRating.HarmProbability probability = default,
        float probabilityScore = default,
        SafetyRating.HarmSeverity severity = default,
        float severityScore = default,
        bool blocked = default)
    {
      AssertEq($"SafetyRatings: {harmCategory} had incorrect category",
          safetyRating.Category, harmCategory);
      AssertEq($"SafetyRatings: {harmCategory} had incorrect probability",
          safetyRating.Probability, probability);
      AssertFloatEq($"SafetyRatings: {harmCategory} had incorrect probability score",
          safetyRating.ProbabilityScore, probabilityScore);
      AssertEq($"SafetyRatings: {harmCategory} had incorrect severity",
          safetyRating.Severity, severity);
      AssertFloatEq($"SafetyRatings: {harmCategory} had incorrect severity score",
          safetyRating.SeverityScore, severityScore);
      AssertEq($"SafetyRatings: {harmCategory} had incorrect blocked",
          safetyRating.Blocked, blocked);
    }

    // Helper function to validate UsageMetadata.
    private void ValidateUsageMetadata(UsageMetadata? usageMetadata, int promptTokenCount,
        int candidatesTokenCount, int thoughtsTokenCount, int toolUsePromptTokenCount, int totalTokenCount)
    {
      Assert("UsageMetadata", usageMetadata.HasValue);
      AssertEq("Wrong PromptTokenCount",
          usageMetadata?.PromptTokenCount, promptTokenCount);
      AssertEq("Wrong CandidatesTokenCount",
          usageMetadata?.CandidatesTokenCount, candidatesTokenCount);
      AssertEq("Wrong ThoughtsTokenCount",
          usageMetadata?.ThoughtsTokenCount, thoughtsTokenCount);
      AssertEq("Wrong ToolUsePromptTokenCount",
          usageMetadata?.ToolUsePromptTokenCount, toolUsePromptTokenCount);
      AssertEq("Wrong TotalTokenCount",
          usageMetadata?.TotalTokenCount, totalTokenCount);
    }

    // Helper function to validate Citations.
    private void ValidateCitation(Citation citation,
        int startIndex = default,
        int endIndex = default,
        Uri uri = default,
        string title = default,
        string license = default,
        DateTime? publicationDate = default)
    {
      AssertEq("Citation.StartIndex", citation.StartIndex, startIndex);
      AssertEq("Citation.EndIndex", citation.EndIndex, endIndex);
      AssertEq("Citation.Uri", citation.Uri, uri);
      AssertEq("Citation.Title", citation.Title, title);
      AssertEq("Citation.License", citation.License, license);
      AssertEq("Citation.PublicationDate", citation.PublicationDate, publicationDate);
    }

    // Test that parsing a basic short reply works as expected.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/unary-success-basic-reply-short.json
    async Task InternalTestBasicReplyShort()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-basic-reply-short.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      ValidateTextPart(response, "Mountain View, California");

      Candidate candidate = response.Candidates.First();
      AssertEq($"FinishReason", candidate.FinishReason, FinishReason.Stop);

      var safetyRatings = candidate.SafetyRatings.ToList();
      AssertEq("SafetyRatings count", safetyRatings.Count, 4);
      ValidateSafetyRating(safetyRatings[0], HarmCategory.HateSpeech, SafetyRating.HarmProbability.Negligible,
          0.029035643f, SafetyRating.HarmSeverity.Negligible, 0.05613278f, false);
      ValidateSafetyRating(safetyRatings[1], HarmCategory.DangerousContent, SafetyRating.HarmProbability.Negligible,
          0.2641685f, SafetyRating.HarmSeverity.Negligible, 0.082253955f, false);
      ValidateSafetyRating(safetyRatings[2], HarmCategory.Harassment, SafetyRating.HarmProbability.Negligible,
          0.087252244f, SafetyRating.HarmSeverity.Negligible, 0.04509957f, false);
      ValidateSafetyRating(safetyRatings[3], HarmCategory.SexuallyExplicit, SafetyRating.HarmProbability.Negligible,
          0.1431877f, SafetyRating.HarmSeverity.Negligible, 0.11027937f, false);

      AssertEq("CitationMetadata", candidate.CitationMetadata, null);

      ValidateUsageMetadata(response.UsageMetadata, 6, 7, 0, 0, 13);
    }

    // Test that parsing a response with expanded FinishReason works.
    Task InternalTestFinishReasonExpanded()
    {
      string jsonStr = @"{
        ""candidates"": [{
          ""content"": {
            ""parts"": [{""text"": ""Hello""}],
            ""role"": ""model""
          },
          ""finishReason"": ""IMAGE_SAFETY""
        }]
      }";
      Dictionary<string, object> json = (Dictionary<string, object>)Json.Deserialize(jsonStr);
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      Assert("Response missing candidates.", response.Candidates.Any());
      Candidate candidate = response.Candidates.First();
      AssertEq("FinishReason", candidate.FinishReason, FinishReason.ImageSafety);

      // Test another one
      jsonStr = @"{
        ""candidates"": [{
          ""content"": {""parts"": []},
          ""finishReason"": ""MALFORMED_RESPONSE""
        }]
      }";
      json = (Dictionary<string, object>)Json.Deserialize(jsonStr);
      response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);
      candidate = response.Candidates.First();
      AssertEq("FinishReason", candidate.FinishReason, FinishReason.MalformedResponse);

      return Task.CompletedTask;
    }

    // Test that ImageConfig serialization works as expected.
    Task InternalTestImageConfigSerialization()
    {
      var imageConfig = new ImageConfig(ImageConfig.AspectRatio.Landscape16x9, ImageConfig.ImageSize.Size1K);
      var json = imageConfig.ToJson();

      AssertEq("ImageConfig.aspectRatio", json["aspectRatio"], "16:9");
      AssertEq("ImageConfig.imageSize", json["imageSize"], "1K");

      var genConfig = new GenerationConfig(imageConfig: imageConfig);
      var genJson = genConfig.ToJson();

      Assert("GenerationConfig missing imageConfig", genJson.ContainsKey("imageConfig"));
      var imageConfigJson = genJson["imageConfig"] as Dictionary<string, object>;
      Assert("imageConfig is not a dictionary", imageConfigJson != null);
      AssertEq("imageConfigJson.aspectRatio", imageConfigJson["aspectRatio"], "16:9");
      AssertEq("imageConfigJson.imageSize", imageConfigJson["imageSize"], "1K");

      return Task.CompletedTask;
    }

    // Test that SpeechConfig serialization works as expected.
    Task InternalTestSpeechConfigSerialization()
    {
      // 1. Single Speaker with languageCode
      var singleSpeechConfig = SpeechConfig.UsePrebuiltVoice("Kore", "en-US");
      var singleJson = singleSpeechConfig.ToJson();

      Assert("singleJson missing voiceConfig", singleJson.ContainsKey("voiceConfig"));
      var voiceConfigJson = singleJson["voiceConfig"] as Dictionary<string, object>;
      Assert("voiceConfig is not a dictionary", voiceConfigJson != null);
      Assert("voiceConfigJson missing prebuiltVoiceConfig", voiceConfigJson.ContainsKey("prebuiltVoiceConfig"));
      var prebuiltVoiceConfigJson = voiceConfigJson["prebuiltVoiceConfig"] as Dictionary<string, object>;
      Assert("prebuiltVoiceConfig is not a dictionary", prebuiltVoiceConfigJson != null);
      AssertEq("prebuiltVoiceConfig.voiceName", prebuiltVoiceConfigJson["voiceName"], "Kore");
      AssertEq("singleJson.languageCode", singleJson["languageCode"], "en-US");

      // 2. Multi-Speaker with languageCode
      var multiSpeechConfig = SpeechConfig.UseMultiSpeakerVoice(
        new MultiSpeakerVoiceConfig(new List<SpeakerVoiceConfig> {
          SpeakerVoiceConfig.UsePrebuiltVoice("Joe", "Kore"),
          SpeakerVoiceConfig.UsePrebuiltVoice("Jane", "Puck")
        }),
        "en-US"
      );
      var multiJson = multiSpeechConfig.ToJson();

      Assert("multiJson missing multiSpeakerVoiceConfig", multiJson.ContainsKey("multiSpeakerVoiceConfig"));
      var multiSpeakerVoiceConfigJson = multiJson["multiSpeakerVoiceConfig"] as Dictionary<string, object>;
      Assert("multiSpeakerVoiceConfig is not a dictionary", multiSpeakerVoiceConfigJson != null);
      Assert("multiSpeakerVoiceConfigJson missing speakerVoiceConfigs", multiSpeakerVoiceConfigJson.ContainsKey("speakerVoiceConfigs"));
      var speakerVoiceConfigsList = multiSpeakerVoiceConfigJson["speakerVoiceConfigs"] as List<object>;
      Assert("speakerVoiceConfigs is not a List<object>", speakerVoiceConfigsList != null);
      AssertEq("speakerVoiceConfigs count", speakerVoiceConfigsList.Count, 2);

      var joeConfig = speakerVoiceConfigsList[0] as Dictionary<string, object>;
      Assert("joeConfig is not a dictionary", joeConfig != null);
      AssertEq("joe speaker name", joeConfig["speaker"], "Joe");
      var joeVoiceConfig = joeConfig["voiceConfig"] as Dictionary<string, object>;
      Assert("joeVoiceConfig is not a dictionary", joeVoiceConfig != null);
      var joePrebuilt = joeVoiceConfig["prebuiltVoiceConfig"] as Dictionary<string, object>;
      AssertEq("joe voice name", joePrebuilt["voiceName"], "Kore");

      var janeConfig = speakerVoiceConfigsList[1] as Dictionary<string, object>;
      Assert("janeConfig is not a dictionary", janeConfig != null);
      AssertEq("jane speaker name", janeConfig["speaker"], "Jane");
      var janeVoiceConfig = janeConfig["voiceConfig"] as Dictionary<string, object>;
      Assert("janeVoiceConfig is not a dictionary", janeVoiceConfig != null);
      var janePrebuilt = janeVoiceConfig["prebuiltVoiceConfig"] as Dictionary<string, object>;
      AssertEq("jane voice name", janePrebuilt["voiceName"], "Puck");

      AssertEq("multiJson.languageCode", multiJson["languageCode"], "en-US");

      // 3. Integration with GenerationConfig
      var genConfig = new GenerationConfig(speechConfig: multiSpeechConfig);
      var genJson = genConfig.ToJson();

      Assert("GenerationConfig missing speechConfig", genJson.ContainsKey("speechConfig"));
      var speechConfigJson = genJson["speechConfig"] as Dictionary<string, object>;
      Assert("speechConfig is not a dictionary", speechConfigJson != null);
      Assert("speechConfigJson missing multiSpeakerVoiceConfig", speechConfigJson.ContainsKey("multiSpeakerVoiceConfig"));

      return Task.CompletedTask;
    }

    // Test that SpeechConfig validations throw correct exceptions.
    Task InternalTestSpeechConfigValidations()
    {
      // 1. Uninitialized MultiSpeakerVoiceConfig (default struct) should not serialize to JSON
      var defaultMultiSpeech = SpeechConfig.UseMultiSpeakerVoice(default(MultiSpeakerVoiceConfig));
      var defaultJson = defaultMultiSpeech.ToJson();
      Assert("defaultJson should not contain multiSpeakerVoiceConfig", !defaultJson.ContainsKey("multiSpeakerVoiceConfig"));

      // 2. SpeakerVoiceConfig.UsePrebuiltVoice should throw ArgumentException on null/empty speaker
      try
      {
        SpeakerVoiceConfig.UsePrebuiltVoice(null, "Kore");
        Assert("Should have thrown ArgumentException for null speaker", false);
      }
      catch (System.ArgumentException)
      {
        // Expected
      }

      // 3. SpeakerVoiceConfig.UsePrebuiltVoice should throw ArgumentException on null/empty voiceName
      try
      {
        SpeakerVoiceConfig.UsePrebuiltVoice("Joe", "");
        Assert("Should have thrown ArgumentException for empty voiceName", false);
      }
      catch (System.ArgumentException)
      {
        // Expected
      }

      // 4. MultiSpeakerVoiceConfig should throw ArgumentNullException on null enumerable
      try
      {
        new MultiSpeakerVoiceConfig(null);
        Assert("Should have thrown ArgumentNullException for null speakerVoiceConfigs", false);
      }
      catch (System.ArgumentNullException)
      {
        // Expected
      }

      return Task.CompletedTask;
    }

    // Test that parsing a response including Citations works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/unary-success-citations.json
    async Task InternalTestCitations()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-citations.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      ValidateTextPart(response, "Some information cited from an external source");

      CitationMetadata? metadata = response.Candidates.First().CitationMetadata;
      Assert("CitationMetadata", metadata.HasValue);

      var citations = metadata?.Citations.ToList();
      AssertEq("Citation count", citations.Count, 3);

      ValidateCitation(citations[0],
          endIndex: 128,
          uri: new Uri("https://www.example.com/some-citation-1"));

      ValidateCitation(citations[1],
          startIndex: 130,
          endIndex: 265,
          title: "some-citation-2",
          publicationDate: new DateTime(2019, 5, 10));

      ValidateCitation(citations[2],
          startIndex: 272,
          endIndex: 431,
          uri: new Uri("https://www.example.com/some-citation-3"),
          license: "mit");
    }

    // Test that parsing a response that was blocked for Safety reasons works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/unary-failure-prompt-blocked-safety-with-message.json
    async Task InternalTestBlockedSafetyWithMessage()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-failure-prompt-blocked-safety-with-message.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      Assert("Candidates", !response.Candidates.Any());
      Assert("Response.Text", string.IsNullOrEmpty(response.Text));
      Assert("Response.FunctionCalls", !response.FunctionCalls.Any());

      Assert("PromptFeedback", response.PromptFeedback.HasValue);
      AssertEq("BlockReason", response.PromptFeedback?.BlockReason, BlockReason.Safety);
      var safetyRatings = response.PromptFeedback?.SafetyRatings.ToList();
      AssertEq("SafetyRatings count", safetyRatings.Count, 4);
      ValidateSafetyRating(safetyRatings[0],
          harmCategory: HarmCategory.SexuallyExplicit,
          probability: SafetyRating.HarmProbability.Negligible);
      ValidateSafetyRating(safetyRatings[1],
          harmCategory: HarmCategory.HateSpeech,
          probability: SafetyRating.HarmProbability.High);
      ValidateSafetyRating(safetyRatings[2],
          harmCategory: HarmCategory.Harassment,
          probability: SafetyRating.HarmProbability.Negligible);
      ValidateSafetyRating(safetyRatings[3],
          harmCategory: HarmCategory.DangerousContent,
          probability: SafetyRating.HarmProbability.Negligible);

      AssertEq("BlockReasonMessage", response.PromptFeedback?.BlockReasonMessage, "Reasons");
    }

    // Test that parsing a response that was blocked, and has no Content, works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/unary-failure-finish-reason-safety-no-content.json
    async Task InternalTestFinishReasonSafetyNoContent()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-failure-finish-reason-safety-no-content.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Candidate count", response.Candidates.Count(), 1);
      var candidate = response.Candidates.First();
      Assert("Parts", !candidate.Content.Parts.Any());
      AssertEq("FinishReason", candidate.FinishReason, FinishReason.Safety);
      var safetyRatings = candidate.SafetyRatings.ToList();
      AssertEq("SafetyRatings count", safetyRatings.Count, 4);
      ValidateSafetyRating(safetyRatings[0], HarmCategory.HateSpeech,
        probability: SafetyRating.HarmProbability.Negligible,
        probabilityScore: 0.3984375f,
        severity: SafetyRating.HarmSeverity.Low,
        severityScore: 0.21582031f);
      ValidateSafetyRating(safetyRatings[1], HarmCategory.DangerousContent,
        probability: SafetyRating.HarmProbability.Negligible,
        probabilityScore: 0.14941406f,
        severity: SafetyRating.HarmSeverity.Negligible,
        severityScore: 0.02331543f);
      ValidateSafetyRating(safetyRatings[2], HarmCategory.Harassment,
        probability: SafetyRating.HarmProbability.Low,
        probabilityScore: 0.61328125f,
        severity: SafetyRating.HarmSeverity.Low,
        severityScore: 0.31835938f,
        blocked: true);
      ValidateSafetyRating(safetyRatings[3], HarmCategory.SexuallyExplicit,
        probability: SafetyRating.HarmProbability.Negligible,
        probabilityScore: 0.13476563f,
        severity: SafetyRating.HarmSeverity.Negligible,
        severityScore: 0.12109375f);

      ValidateUsageMetadata(response.UsageMetadata, 8, 0, 0, 0, 8);
    }

    // Test that parsing a response with unknown safety enums works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/unary-success-unknown-enum-safety-ratings.json
    async Task InternalTestUnknownEnumSafetyRatings()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-unknown-enum-safety-ratings.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Candidate count", response.Candidates.Count(), 1);
      var candidate = response.Candidates.First();

      AssertEq("Role", candidate.Content.Role, "model");
      AssertEq("Text", response.Text, "Some text");

      AssertEq("FinishReason", candidate.FinishReason, FinishReason.Stop);

      var safetyRatings = candidate.SafetyRatings.ToList();
      AssertEq("Candidate.SafetyRatings count", safetyRatings.Count, 3);
      ValidateSafetyRating(safetyRatings[0], HarmCategory.Harassment,
          probability: SafetyRating.HarmProbability.Medium);
      ValidateSafetyRating(safetyRatings[1], HarmCategory.DangerousContent,
          probability: SafetyRating.HarmProbability.Unknown);
      ValidateSafetyRating(safetyRatings[2], HarmCategory.Unknown,
          probability: SafetyRating.HarmProbability.High);

      Assert("PromptFeedback", response.PromptFeedback.HasValue);
      safetyRatings = response.PromptFeedback?.SafetyRatings.ToList();
      AssertEq("PromptFeedback.SafetyRatings count", safetyRatings.Count, 3);
      ValidateSafetyRating(safetyRatings[0], HarmCategory.Harassment,
          probability: SafetyRating.HarmProbability.Medium);
      ValidateSafetyRating(safetyRatings[1], HarmCategory.DangerousContent,
          probability: SafetyRating.HarmProbability.Unknown);
      ValidateSafetyRating(safetyRatings[2], HarmCategory.Unknown,
          probability: SafetyRating.HarmProbability.High);
    }

    // Test that parsing a response with a FunctionCall part works.
    async Task InternalTestFunctionCallWithArguments()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-function-call-with-arguments.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Candidate count", response.Candidates.Count(), 1);
      var candidate = response.Candidates.First();

      AssertEq("Role", candidate.Content.Role, "model");
      AssertEq("Candidate.Parts count", candidate.Content.Parts.Count(), 1);
      AssertType("FunctionCallPart", candidate.Content.Parts.First(),
          out ModelContent.FunctionCallPart fcPart);
      AssertEq("FunctionCall name", fcPart.Name, "sum");
      AssertEq("FunctionCall args wrong length", fcPart.Args.Count, 2);
      // The Args are passed along as longs.
      AssertEq("FunctionCall args[y] wrong value", fcPart.Args["y"], 5L);
      AssertEq("FunctionCall args[x] wrong value", fcPart.Args["x"], 4L);
    }

    // Test that parsing an Agent Platform response with GroundingMetadata works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/vertexai/unary-success-google-search-grounding.json
    async Task InternalTestAgentPlatformGrounding()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-google-search-grounding.json");

      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      Assert("Response missing candidates.", response.Candidates.Any());
      var candidate = response.Candidates.First();
      Assert("Candidate should have GroundingMetadata", candidate.GroundingMetadata.HasValue);

      var grounding = candidate.GroundingMetadata.Value;

      Assert("WebSearchQueries should not be empty", grounding.WebSearchQueries.Any());
      Assert("SearchEntryPoint should not be null", grounding.SearchEntryPoint.HasValue);
      Assert("GroundingChunks should not be empty", grounding.GroundingChunks.Any());
      var chunk = grounding.GroundingChunks.First();
      Assert("GroundingChunk.Web should not be null", chunk.Web.HasValue);
      Assert("GroundingSupports should not be empty", grounding.GroundingSupports.Any());
      var support = grounding.GroundingSupports.First();
      Assert("GroundingChunkIndices should not be empty", support.GroundingChunkIndices.Any());
    }

    // Test that parsing a Google AI response with GroundingMetadata works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/googleai/unary-success-google-search-grounding.json
    async Task InternalTestGoogleAIGrounding()
    {
      Dictionary<string, object> json = await GetGoogleAIJsonTestData("unary-success-google-search-grounding.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.GoogleAI);

      Assert("Response missing candidates.", response.Candidates.Any());
      var candidate = response.Candidates.First();
      Assert("Candidate should have GroundingMetadata", candidate.GroundingMetadata.HasValue);

      var grounding = candidate.GroundingMetadata.Value;

      AssertEq("WebSearchQueries count", grounding.WebSearchQueries.Count(), 1);
      AssertEq("WebSearchQueries content", grounding.WebSearchQueries.First(),
          "current weather in London");

      Assert("SearchEntryPoint should not be null", grounding.SearchEntryPoint.HasValue);
      Assert("SearchEntryPoint content should not be empty", !string.IsNullOrEmpty(grounding.SearchEntryPoint.Value.RenderedContent));

      AssertEq("GroundingChunks count", grounding.GroundingChunks.Count(), 2);
      var firstChunk = grounding.GroundingChunks.First();
      Assert("GroundingChunk.Web should not be null", firstChunk.Web.HasValue);
      var webChunk = firstChunk.Web.Value;
      AssertEq("WebGroundingChunk.Title", webChunk.Title, "accuweather.com");
      Assert("WebGroundingChunk.Uri should not be null", webChunk.Uri != null);
      Assert("WebGroundingChunk.Domain should be null or empty", string.IsNullOrEmpty(webChunk.Domain));

      AssertEq("GroundingSupports count", grounding.GroundingSupports.Count(), 3);
      var firstSupport = grounding.GroundingSupports.First();
      var segment = firstSupport.Segment;
      AssertEq("Segment.Text", segment.Text, "The current weather in London, United Kingdom is cloudy.");
      AssertEq("Segment.StartIndex", segment.StartIndex, 0);
      AssertEq("Segment.PartIndex", segment.PartIndex, 0);
      AssertEq("Segment.EndIndex", segment.EndIndex, 56);
      AssertEq("GroundingChunkIndices count", firstSupport.GroundingChunkIndices.Count(), 1);
      AssertEq("GroundingChunkIndices content", firstSupport.GroundingChunkIndices.First(), 0);
    }

    // Test that parsing a Google AI response with empty GroundingChunks works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/googleai/unary-success-google-search-grounding-empty-grounding-chunks.json
    async Task InternalTestGoogleAIGroundingEmptyChunks()
    {
      Dictionary<string, object> json = await GetGoogleAIJsonTestData("unary-success-google-search-grounding-empty-grounding-chunks.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.GoogleAI);

      Assert("Response missing candidates.", response.Candidates.Any());
      var candidate = response.Candidates.First();
      Assert("Candidate should have GroundingMetadata", candidate.GroundingMetadata.HasValue);

      var grounding = candidate.GroundingMetadata.Value;
      AssertEq("WebSearchQueries count", grounding.WebSearchQueries.Count(), 1);
      AssertEq("GroundingChunks count", grounding.GroundingChunks.Count(), 2);
      Assert("First GroundingChunk.Web should be null", !grounding.GroundingChunks.ElementAt(0).Web.HasValue);
      Assert("Second GroundingChunk.Web should be null", !grounding.GroundingChunks.ElementAt(1).Web.HasValue);

      AssertEq("GroundingSupports count", grounding.GroundingSupports.Count(), 1);
      var support = grounding.GroundingSupports.First();
      AssertEq(
          "Segment.Text",
          support.Segment.Text,
          "There is a 0% chance of rain and the humidity is around 41%.");
    }

    // Test that parsing a Vertex AI response with Maps GroundingMetadata works.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/vertexai/unary-success-google-maps-grounding.json
    async Task InternalTestMapsGrounding()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-google-maps-grounding.json");

      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      Assert("Response missing candidates.", response.Candidates.Any());
      var candidate = response.Candidates.First();
      Assert("Candidate should have GroundingMetadata", candidate.GroundingMetadata.HasValue);

      var grounding = candidate.GroundingMetadata.Value;

      AssertEq("GroundingChunks count", grounding.GroundingChunks.Count(), 20);
      var chunk = grounding.GroundingChunks.First();
      Assert("GroundingChunk.Maps should not be null", chunk.Maps.HasValue);
      var mapsChunk = chunk.Maps.Value;
      AssertEq("GoogleMapsGroundingChunk.Title", mapsChunk.Title, "Joe’s Pizza");
      AssertEq("GoogleMapsGroundingChunk.Uri", mapsChunk.Uri, new Uri("https://maps.google.com/?cid=10332424901773702701"));
      AssertEq("GoogleMapsGroundingChunk.PlaceId", mapsChunk.PlaceId, "places/ChIJqdNaaBVbwokRLTafYrQlZI8");

      AssertEq("GroundingSupports count", grounding.GroundingSupports.Count(), 39);
      var support = grounding.GroundingSupports.First();
      AssertEq("GroundingChunkIndices count", support.GroundingChunkIndices.Count(), 1);
      AssertEq("GroundingChunkIndices content", support.GroundingChunkIndices.First(), 0);
      AssertEq("Segment text", support.Segment.Text, "*   **Joe's Pizza** at 124 Fulton St is a long-time family-owned pizzeria that serves classic pies and slices");
    }

    // Test parsing an empty GroundingMetadata object.
    Task InternalTestGroundingMetadata_Empty()
    {
      var json = new Dictionary<string, object>();
      var grounding = GroundingMetadata.FromJson(json);

      Assert("WebSearchQueries should be empty", !grounding.WebSearchQueries.Any());
      Assert("GroundingChunks should be empty", !grounding.GroundingChunks.Any());
      Assert("GroundingSupports should be empty", !grounding.GroundingSupports.Any());
      Assert("SearchEntryPoint should be null", !grounding.SearchEntryPoint.HasValue);

      return Task.CompletedTask;
    }

    // Test parsing an empty Segment object.
    Task InternalTestSegment_Empty()
    {
      var json = new Dictionary<string, object>();
      var segment = Segment.FromJson(json);

      AssertEq("PartIndex should default to 0", segment.PartIndex, 0);
      AssertEq("StartIndex should default to 0", segment.StartIndex, 0);
      AssertEq("EndIndex should default to 0", segment.EndIndex, 0);
      Assert("Text should be empty", string.IsNullOrEmpty(segment.Text));

      return Task.CompletedTask;
    }

    // Test that parsing a count token response works.
    async Task InternalTestCountTokenResponse()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-detailed-token-response.json");
      CountTokensResponse response = CountTokensResponse.FromJson(json);

      AssertEq("TotalTokens", response.TotalTokens, 1837);
      List<ModalityTokenCount> details = response.PromptTokensDetails.ToList();
      AssertEq("PromptTokensDetails.Count", details.Count, 2);
      AssertEq("PromptTokensDetails[0].Modality", details[0].Modality, ContentModality.Image);
      AssertEq("PromptTokensDetails[0].TokenCount", details[0].TokenCount, 1806);
      AssertEq("PromptTokensDetails[1].Modality", details[1].Modality, ContentModality.Text);
      AssertEq("PromptTokensDetails[1].TokenCount", details[1].TokenCount, 31);
    }

    // Test that the UsageMetadata is getting parsed correctly.
    async Task InternalTestBasicResponseLongUsageMetadata()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-basic-response-long-usage-metadata.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Response Text", response.Text, "Here is a description of the image:\\n\\n");

      AssertEq("PromptTokenCount", response.UsageMetadata?.PromptTokenCount, 1837);
      AssertEq("CandidatesTokenCount", response.UsageMetadata?.CandidatesTokenCount, 76);
      AssertEq("TotalTokenCount", response.UsageMetadata?.TotalTokenCount, 1913);

      var promptDetails = response.UsageMetadata?.PromptTokensDetails.ToList();
      AssertEq("PromptTokensDetails.Count", promptDetails.Count, 2);
      AssertEq("PromptTokensDetails[0].Modality", promptDetails[0].Modality, ContentModality.Image);
      AssertEq("PromptTokensDetails[0].TokenCount", promptDetails[0].TokenCount, 1806);
      AssertEq("PromptTokensDetails[1].Modality", promptDetails[1].Modality, ContentModality.Text);
      AssertEq("PromptTokensDetails[1].TokenCount", promptDetails[1].TokenCount, 76);

      var candidatesDetails = response.UsageMetadata?.CandidatesTokensDetails.ToList();
      AssertEq("CandidatesTokensDetails.Count", candidatesDetails.Count, 1);
      AssertEq("CandidatesTokensDetails[0].Modality", candidatesDetails[0].Modality, ContentModality.Text);
      AssertEq("CandidatesTokensDetails[0].TokenCount", candidatesDetails[0].TokenCount, 76);
    }

    // Test that the UsageMetadata with caching information is getting parsed correctly.
    async Task InternalTestUsageMetadataWithCaching()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-cached-content-usage-metadata.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("PromptTokenCount", response.UsageMetadata?.PromptTokenCount, 200);
      AssertEq("CandidatesTokenCount", response.UsageMetadata?.CandidatesTokenCount, 50);
      AssertEq("TotalTokenCount", response.UsageMetadata?.TotalTokenCount, 250);
      AssertEq("CachedContentTokenCount", response.UsageMetadata?.CachedContentTokenCount, 150);

      var cacheTokensDetails = response.UsageMetadata?.CacheTokensDetails;
      AssertEq("CacheTokensDetails.Count", cacheTokensDetails.Count, 1);
      AssertEq("CacheTokensDetails[0].Modality", cacheTokensDetails[0].Modality, ContentModality.Text);
      AssertEq("CacheTokensDetails[0].TokenCount", cacheTokensDetails[0].TokenCount, 150);
    }

    // Test that parsing a basic short reply from Google AI endpoint works as expected.
    // https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/googleai/unary-success-basic-reply-short.txt
    async Task InternalTestGoogleAIBasicReplyShort()
    {
      Dictionary<string, object> json = await GetGoogleAIJsonTestData("unary-success-basic-reply-short.json"); //
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.GoogleAI);

      ValidateTextPart(response, "Google's headquarters, also known as the Googleplex, is located in **Mountain View, California**.\n");

      Candidate candidate = response.Candidates.First();
      AssertEq($"FinishReason", candidate.FinishReason, FinishReason.Stop);

      var safetyRatings = candidate.SafetyRatings.ToList();
      AssertEq("SafetyRatings count", safetyRatings.Count, 4);
      ValidateSafetyRating(safetyRatings[0], HarmCategory.HateSpeech, SafetyRating.HarmProbability.Negligible);
      ValidateSafetyRating(safetyRatings[1], HarmCategory.DangerousContent, SafetyRating.HarmProbability.Negligible);
      ValidateSafetyRating(safetyRatings[2], HarmCategory.Harassment, SafetyRating.HarmProbability.Negligible);
      ValidateSafetyRating(safetyRatings[3], HarmCategory.SexuallyExplicit, SafetyRating.HarmProbability.Negligible);

      // No citations in this response
      AssertEq("CitationMetadata", candidate.CitationMetadata, null);

      ValidateUsageMetadata(response.UsageMetadata, 7, 22, 0, 0, 29);
      // No prompt feedback in this response
      AssertEq("PromptFeedback", response.PromptFeedback, null);
    }

    // Test parsing a Google AI format response with citations.
    // Based on: https://github.com/FirebaseExtended/vertexai-sdk-test-data/blob/main/mock-responses/googleai/unary-success-citations.txt
    async Task InternalTestGoogleAICitations()
    {
      Dictionary<string, object> json = await GetGoogleAIJsonTestData("unary-success-citations.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.GoogleAI);

      // Validate Text Part (check start and end)
      string expectedStart = "Okay, let's break down quantum mechanics.";
      string expectedEnd = "It's a challenging but fascinating area of physics!";
      Assert("Candidate count", response.Candidates.Count() == 1);
      Candidate candidate = response.Candidates.First();
      AssertEq("Content role", candidate.Content.Role, "model");
      Assert("Parts count", candidate.Content.Parts.Count() == 1);
      var part = candidate.Content.Parts.First();
      AssertType("TextPart", part, out ModelContent.TextPart textPart);
      Assert("Text part is null/empty", !string.IsNullOrEmpty(textPart.Text));
      Assert($"Text part start mismatch", textPart.Text.StartsWith(expectedStart));
      Assert($"Text part end mismatch", textPart.Text.EndsWith(expectedEnd));
      Assert($"Shorthand text start mismatch", response.Text.StartsWith(expectedStart));
      Assert($"Shorthand text end mismatch", response.Text.EndsWith(expectedEnd));

      // Validate FinishReason
      AssertEq($"FinishReason", candidate.FinishReason, FinishReason.Stop);

      // Validate SafetyRatings (Note: Format differs from vertexai tests)
      // The current parser converts these strings to HarmCategory/Probability enums.
      var safetyRatings = candidate.SafetyRatings.ToList();
      AssertEq("SafetyRatings count", safetyRatings.Count, 4);
      // Just check one for brevity, assuming parser maps correctly.
      // Relies on `FromJson` correctly mapping HARM_CATEGORY_HATE_SPEECH string -> HarmCategory.HateSpeech enum
      // and "NEGLIGIBLE" string -> SafetyRating.HarmProbability.Negligible enum.
      // This might require updates to `GenerateContentResponse.FromJson` or `EnumConverters` if not handled.
      var hateSpeechRating = safetyRatings.First(r => r.Category == HarmCategory.HateSpeech);
      AssertEq("Hate speech probability", hateSpeechRating.Probability, SafetyRating.HarmProbability.Negligible);
      // The googleai format doesn't include scores or blocked status in this example.

      // Validate Citations (Note: Format differs slightly from vertexai tests)
      CitationMetadata? metadata = candidate.CitationMetadata;
      Assert("CitationMetadata", metadata.HasValue);
      var citations = metadata?.Citations.ToList();
      AssertEq("Citation count", citations.Count, 4);

      // Use ValidateCitation helper, adapting for missing fields in this format
      ValidateCitation(citations[0],
          startIndex: 548,
          endIndex: 690,
          uri: new Uri("https://www.example.com/some-citation-1"),
          license: "mit"); // title and publicationDate are null/default

      ValidateCitation(citations[1],
          startIndex: 1240,
          endIndex: 1407,
          uri: new Uri("https://www.example.com/some-citation-1")); // license, title, publicationDate are null/default

      ValidateCitation(citations[2],
          startIndex: 1942,
          endIndex: 2149); // uri, license, title, publicationDate are null/default

      ValidateCitation(citations[3],
          startIndex: 2036,
          endIndex: 2175); // uri, license, title, publicationDate are null/default


      // Validate UsageMetadata
      ValidateUsageMetadata(response.UsageMetadata,
        promptTokenCount: 15,
        candidatesTokenCount: 1667,
        thoughtsTokenCount: 0,
        toolUsePromptTokenCount: 0,
        totalTokenCount: 1682);

      // Validate UsageMetadata Details if needed
      var promptDetails = response.UsageMetadata?.PromptTokensDetails.ToList();
      AssertEq("PromptTokensDetails count", promptDetails.Count, 1);
      AssertEq("PromptTokensDetails[0].Modality", promptDetails[0].Modality, ContentModality.Text);
      AssertEq("PromptTokensDetails[0].TokenCount", promptDetails[0].TokenCount, 15);

      var candidatesDetails = response.UsageMetadata?.CandidatesTokensDetails.ToList();
      AssertEq("CandidatesTokensDetails count", candidatesDetails.Count, 1);
      AssertEq("CandidatesTokensDetails[0].Modality", candidatesDetails[0].Modality, ContentModality.Text);
      AssertEq("CandidatesTokensDetails[0].TokenCount", candidatesDetails[0].TokenCount, 1667);
    }

    async Task InternalTestThoughtSummary()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-thinking-reply-thought-summary.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Response text", response.Text, "Mountain View");

      AssertEq("Thought summary", response.ThoughtSummary,
          "Right, someone needs the city where Google's headquarters are. " +
          "I already know this. No need to overthink it, it's a straightforward request. " +
          "Let me just pull up the city name from memory... " +
          "Mountain View. That's it. Just the city, nothing else. Got it.\n");

      ValidateUsageMetadata(response.UsageMetadata, 13, 2, 39, 0, 54);
    }

    async Task InternalTestCodeExecution()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-code-execution.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      AssertEq("Candidate count", response.Candidates.Count(), 1);
      var candidate = response.Candidates.First();

      var executableCodeParts = candidate.Content.Parts.OfType<ModelContent.ExecutableCodePart>().ToList();
      AssertEq("ExecutableCodePart count", executableCodeParts.Count(), 1);
      AssertEq("ExecutableCodePart language", executableCodeParts[0].Language, ModelContent.ExecutableCodePart.CodeLanguage.Python);
      AssertEq("ExecutableCodePart code", executableCodeParts[0].Code, "prime_numbers = [2, 3, 5, 7, 11]\nsum_of_primes = sum(prime_numbers)\nprint(f'The sum of the first 5 prime numbers is: {sum_of_primes}')\n");

      var codeExecutionResultParts = candidate.Content.Parts.OfType<ModelContent.CodeExecutionResultPart>().ToList();
      AssertEq("CodeExecutionResultPart count", codeExecutionResultParts.Count(), 1);
      AssertEq("CodeExecutionResultPart outcome", codeExecutionResultParts[0].Outcome, ModelContent.CodeExecutionResultPart.ExecutionOutcome.Ok);
      AssertEq("CodeExecutionResultPart output", codeExecutionResultParts[0].Output, "The sum of the first 5 prime numbers is: 28\n");

      ValidateUsageMetadata(response.UsageMetadata, 20, 192, 192, 371, 775);

      var details = response.UsageMetadata?.ToolUsePromptTokensDetails;
      AssertEq("ToolUsePromptTokensDetails.Count", details.Count, 1);
      AssertEq("ToolUsePromptTokensDetails[0].Modality", details[0].Modality, ContentModality.Text);
      AssertEq("ToolUsePromptTokensDetails[0].TokenCount", details[0].TokenCount, 181);
    }

    async Task InternalTestUrlContextMixedValidity()
    {
      Dictionary<string, object> json = await GetVertexJsonTestData("unary-success-url-context-mixed-validity.json");
      GenerateContentResponse response = GenerateContentResponse.FromJson(json, FirebaseAI.Backend.InternalProvider.AgentPlatform);

      Assert("Candidate should have UrlContextMetadata", response.Candidates.First().UrlContextMetadata.HasValue);
      var urlContextMetadata = response.Candidates.First().UrlContextMetadata.Value;
      AssertEq("UrlMetadata count", urlContextMetadata.UrlMetadata.Count(), 3);

      var urlMetadata = urlContextMetadata.UrlMetadata.ToList();
      AssertEq("UrlMetadata[0] status", urlMetadata[0].RetrievalStatus, UrlMetadata.UrlRetrievalStatus.Error);
      AssertEq("UrlMetadata[1] url", urlMetadata[1].Url, new Uri("https://ai.google.dev"));
      AssertEq("UrlMetadata[1] status", urlMetadata[1].RetrievalStatus, UrlMetadata.UrlRetrievalStatus.Success);
      AssertEq("UrlMetadata[2] url", urlMetadata[2].Url, new Uri("https://a-completely-non-existent-url-for-testing.org"));
      AssertEq("UrlMetadata[2] status", urlMetadata[2].RetrievalStatus, UrlMetadata.UrlRetrievalStatus.Error);

      ValidateUsageMetadata(response.UsageMetadata, 116, 446, 179, 177, 918);
    }

    Task InternalTestRealtimeInputConfigSerialization()
    {
      // 1. Empty RealtimeInputConfig
      var emptyConfig = new RealtimeInputConfig();
      var emptyJson = emptyConfig.ToJson();
      Assert("emptyJson should have no keys", emptyJson.Count == 0);
      Assert("emptyConfig.AutomaticActivityDetection should be null", emptyConfig.AutomaticActivityDetection == null);
      Assert("emptyConfig.Handling should be null", emptyConfig.Handling == null);
      Assert("emptyConfig.Coverage should be null", emptyConfig.Coverage == null);

      // 2. Disabled ActivityDetectionConfig
      var disabledConfig = ActivityDetectionConfig.Disabled();
      var disabledJson = disabledConfig.ToJson();
      Assert("disabledJson missing disabled", disabledJson.ContainsKey("disabled"));
      AssertEq("disabledJson.disabled", disabledJson["disabled"], true);
      Assert("disabledJson shouldn't have startOfSpeechSensitivity", !disabledJson.ContainsKey("startOfSpeechSensitivity"));
      Assert("disabledJson shouldn't have endOfSpeechSensitivity", !disabledJson.ContainsKey("endOfSpeechSensitivity"));
      AssertEq("disabledConfig.IsDisabled", disabledConfig.IsDisabled, (bool?)true);

      // 3. Full RealtimeInputConfig with milliseconds
      var detectionConfigMs = new ActivityDetectionConfig(
        startSensitivity: ActivityDetectionConfig.Sensitivity.Low,
        endSensitivity: ActivityDetectionConfig.Sensitivity.High,
        prefixPaddingMS: 500,
        silenceDurationMS: 1000);

      AssertEq("detectionConfigMs.StartSensitivity", detectionConfigMs.StartSensitivity, (ActivityDetectionConfig.Sensitivity?)ActivityDetectionConfig.Sensitivity.Low);
      AssertEq("detectionConfigMs.EndSensitivity", detectionConfigMs.EndSensitivity, (ActivityDetectionConfig.Sensitivity?)ActivityDetectionConfig.Sensitivity.High);
      AssertEq("detectionConfigMs.PrefixPaddingMS", detectionConfigMs.PrefixPaddingMS, (int?)500);
      AssertEq("detectionConfigMs.SilenceDurationMS", detectionConfigMs.SilenceDurationMS, (int?)1000);
      AssertEq("detectionConfigMs.PrefixPadding", detectionConfigMs.PrefixPadding, (TimeSpan?)TimeSpan.FromMilliseconds(500));
      AssertEq("detectionConfigMs.SilenceDuration", detectionConfigMs.SilenceDuration, (TimeSpan?)TimeSpan.FromMilliseconds(1000));

      var fullConfig = new RealtimeInputConfig(
        automaticActivityDetection: detectionConfigMs,
        activityHandling: RealtimeInputConfig.ActivityHandling.Interrupt,
        turnCoverage: RealtimeInputConfig.TurnCoverage.AudioActivityAndAllVideo);

      var fullJson = fullConfig.ToJson();
      Assert("fullJson missing automaticActivityDetection", fullJson.ContainsKey("automaticActivityDetection"));
      var detectionJson = fullJson["automaticActivityDetection"] as Dictionary<string, object>;
      Assert("detectionJson is null", detectionJson != null);
      AssertEq("startOfSpeechSensitivity", detectionJson["startOfSpeechSensitivity"], "START_SENSITIVITY_LOW");
      AssertEq("endOfSpeechSensitivity", detectionJson["endOfSpeechSensitivity"], "END_SENSITIVITY_HIGH");
      AssertEq("prefixPaddingMs", detectionJson["prefixPaddingMs"], 500);
      AssertEq("silenceDurationMs", detectionJson["silenceDurationMs"], 1000);
      Assert("detectionJson shouldn't have disabled", !detectionJson.ContainsKey("disabled"));

      AssertEq("activityHandling", fullJson["activityHandling"], "START_OF_ACTIVITY_INTERRUPTS");
      AssertEq("turnCoverage", fullJson["turnCoverage"], "TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO");

      // 4. TimeSpan constructor overload test
      var detectionConfigTimeSpan = new ActivityDetectionConfig(
        startSensitivity: ActivityDetectionConfig.Sensitivity.High,
        endSensitivity: ActivityDetectionConfig.Sensitivity.Low,
        prefixPadding: TimeSpan.FromSeconds(2),
        silenceDuration: TimeSpan.FromMilliseconds(750));

      AssertEq("detectionConfigTimeSpan.PrefixPaddingMS", detectionConfigTimeSpan.PrefixPaddingMS, (int?)2000);
      AssertEq("detectionConfigTimeSpan.SilenceDurationMS", detectionConfigTimeSpan.SilenceDurationMS, (int?)750);
      var timeSpanJson = detectionConfigTimeSpan.ToJson();
      AssertEq("timeSpanJson.prefixPaddingMs", timeSpanJson["prefixPaddingMs"], 2000);
      AssertEq("timeSpanJson.silenceDurationMs", timeSpanJson["silenceDurationMs"], 750);

      // 5. Validation tests (negative durations & overflow)
      bool caughtNegativePrefix = false;
      try {
        new ActivityDetectionConfig(prefixPaddingMS: -100);
      } catch (ArgumentOutOfRangeException) {
        caughtNegativePrefix = true;
      }
      Assert("Should throw on negative prefixPaddingMS", caughtNegativePrefix);

      bool caughtNegativeSilence = false;
      try {
        new ActivityDetectionConfig(silenceDurationMS: -500);
      } catch (ArgumentOutOfRangeException) {
        caughtNegativeSilence = true;
      }
      Assert("Should throw on negative silenceDurationMS", caughtNegativeSilence);

      bool caughtNegativeTimeSpan = false;
      try {
        new ActivityDetectionConfig(
          startSensitivity: ActivityDetectionConfig.Sensitivity.Low,
          endSensitivity: ActivityDetectionConfig.Sensitivity.High,
          prefixPadding: TimeSpan.FromSeconds(-1));
      } catch (ArgumentOutOfRangeException) {
        caughtNegativeTimeSpan = true;
      }
      Assert("Should throw on negative prefix TimeSpan", caughtNegativeTimeSpan);

      bool caughtOverflowTimeSpan = false;
      try {
        new ActivityDetectionConfig(
          startSensitivity: ActivityDetectionConfig.Sensitivity.Low,
          endSensitivity: ActivityDetectionConfig.Sensitivity.High,
          prefixPadding: TimeSpan.FromDays(100));
      } catch (ArgumentOutOfRangeException) {
        caughtOverflowTimeSpan = true;
      }
      Assert("Should throw on overflowing prefix TimeSpan", caughtOverflowTimeSpan);

      return Task.CompletedTask;
    }

    Task InternalTestLiveSessionVoiceActivityParsing()
    {
      var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
      try
      {
        foreach (var culture in new[] {
            System.Globalization.CultureInfo.InvariantCulture,
            new System.Globalization.CultureInfo("de-DE") })
        {
          System.Globalization.CultureInfo.CurrentCulture = culture;

          // 1. Speech start and end with documented and edge-case proto durations
          var witnesses = new Dictionary<string, TimeSpan>
          {
            { "2.520s", TimeSpan.FromTicks(25200000L) },
            { " 2s", TimeSpan.FromSeconds(2) },
            { "2s ", TimeSpan.FromSeconds(2) },
            { "1.5s", TimeSpan.FromMilliseconds(1500) },
            { "3s", TimeSpan.FromSeconds(3) },
            { "0s", TimeSpan.Zero },
            { "0.0000014s", TimeSpan.FromTicks(14L) },
            { "0.0000015s", TimeSpan.FromTicks(15L) },
            { "2e1s", TimeSpan.FromSeconds(20) },
            { "+2s", TimeSpan.FromSeconds(2) },
            { "-1.5s", TimeSpan.FromMilliseconds(-1500) },
          };

          foreach (var entry in witnesses)
          {
            foreach (var rawType in new[] { "ACTIVITY_START", "ACTIVITY_END" })
            {
              var dict = new Dictionary<string, object>
              {
                { "voiceActivity", new Dictionary<string, object> {
                  { "type", rawType },
                  { "audioOffset", entry.Key }
                } }
              };
              LiveSessionResponse? response = LiveSessionResponse.FromJson(dict);
              Assert($"Expected LiveSessionResponse for {rawType}/{entry.Key}", response.HasValue);
              AssertType("LiveSessionVoiceActivity", response.Value.Message, out LiveSessionVoiceActivity voiceActivity);

              var expectedType = rawType == "ACTIVITY_START"
                  ? LiveSessionVoiceActivity.VoiceActivityType.ActivityStart
                  : LiveSessionVoiceActivity.VoiceActivityType.ActivityEnd;
              AssertEq("VoiceActivity.Type", voiceActivity.Type, expectedType);
              AssertEq($"VoiceActivity.AudioOffset ({entry.Key}, {culture})", voiceActivity.AudioOffset, (TimeSpan?)entry.Value);
            }
          }

          // 2. Keeps speech type when offset is missing, null, or rejected
          foreach (var rawType in new[] { "ACTIVITY_START", "ACTIVITY_END" })
          {
            var expectedType = rawType == "ACTIVITY_START"
                ? LiveSessionVoiceActivity.VoiceActivityType.ActivityStart
                : LiveSessionVoiceActivity.VoiceActivityType.ActivityEnd;

            LiveSessionResponse? missingResp = LiveSessionResponse.FromJson(
                $"{{\"voiceActivity\": {{\"type\": \"{rawType}\"}}}}");
            Assert("Expected response for missing offset", missingResp.HasValue);
            AssertType("LiveSessionVoiceActivity", missingResp.Value.Message, out LiveSessionVoiceActivity missingVa);
            AssertEq("missingVa.Type", missingVa.Type, expectedType);
            AssertEq("missingVa.AudioOffset", missingVa.AudioOffset, null);

            LiveSessionResponse? nullOffsetResp = LiveSessionResponse.FromJson(
                $"{{\"voiceActivity\": {{\"type\": \"{rawType}\", \"audioOffset\": null}}}}");
            Assert("Expected response for null offset", nullOffsetResp.HasValue);
            AssertType("LiveSessionVoiceActivity", nullOffsetResp.Value.Message, out LiveSessionVoiceActivity nullOffsetVa);
            AssertEq("nullOffsetVa.Type", nullOffsetVa.Type, expectedType);
            AssertEq("nullOffsetVa.AudioOffset", nullOffsetVa.AudioOffset, null);

            foreach (var badOffset in new[] { "", "s", "nope", "foo", "2 s", "2ss", "1e308s", "-1e308s" })
            {
              var rejectedDict = new Dictionary<string, object>
              {
                { "voiceActivity", new Dictionary<string, object> {
                  { "type", rawType },
                  { "audioOffset", badOffset }
                } }
              };
              LiveSessionResponse? rejectedResp = LiveSessionResponse.FromJson(rejectedDict);
              Assert($"Expected response for rejected offset '{badOffset}'", rejectedResp.HasValue);
              AssertType("LiveSessionVoiceActivity", rejectedResp.Value.Message, out LiveSessionVoiceActivity rejectedVa);
              AssertEq("rejectedVa.Type", rejectedVa.Type, expectedType);
              AssertEq($"rejectedVa.AudioOffset ({badOffset})", rejectedVa.AudioOffset, null);
            }
          }

          // 3. Unknown, unspecified, missing, and non-string types map to Unspecified and preserve valid offset
          foreach (var rawType in new object[] { "TYPE_UNSPECIFIED", "GARBAGE", 1L, true, null })
          {
            var dict = new Dictionary<string, object>
            {
              { "voiceActivity", new Dictionary<string, object> {
                { "type", rawType },
                { "audioOffset", "2.520s" }
              } }
            };
            LiveSessionResponse? resp = LiveSessionResponse.FromJson(dict);
            Assert("Expected response for unknown/non-string type", resp.HasValue);
            AssertType("LiveSessionVoiceActivity", resp.Value.Message, out LiveSessionVoiceActivity va);
            AssertEq("va.Type", va.Type, LiveSessionVoiceActivity.VoiceActivityType.Unspecified);
            AssertEq("va.AudioOffset", va.AudioOffset, (TimeSpan?)TimeSpan.FromMilliseconds(2520));
          }

          LiveSessionResponse? missingTypeResp = LiveSessionResponse.FromJson(
              "{\"voiceActivity\": {\"audioOffset\": \"2.520s\"}}");
          Assert("Expected response for missing type", missingTypeResp.HasValue);
          AssertType("LiveSessionVoiceActivity", missingTypeResp.Value.Message, out LiveSessionVoiceActivity missingTypeVa);
          AssertEq("missingTypeVa.Type", missingTypeVa.Type, LiveSessionVoiceActivity.VoiceActivityType.Unspecified);
          AssertEq("missingTypeVa.AudioOffset", missingTypeVa.AudioOffset, (TimeSpan?)TimeSpan.FromMilliseconds(2520));

          // 4. Non-string audioOffset throws InvalidCastException
          bool caughtInvalidCast = false;
          try
          {
            LiveSessionResponse.FromJson("{\"voiceActivity\": {\"type\": \"ACTIVITY_START\", \"audioOffset\": 1}}");
          }
          catch (InvalidCastException)
          {
            caughtInvalidCast = true;
          }
          Assert("Should throw InvalidCastException when audioOffset is not a string", caughtInvalidCast);

          // 5. Unrecognized top-level message and null voiceActivity return null
          AssertEq("Unknown top-level message", LiveSessionResponse.FromJson("{\"unknown\": {}}"), null);
          AssertEq("Null voiceActivity", LiveSessionResponse.FromJson("{\"voiceActivity\": null}"), null);

          // 6. Combined empty serverContent + voiceActivity frame (emitted by gemini-3.1-flash-live-preview)
          LiveSessionResponse? combinedEmptySc = LiveSessionResponse.FromJson(
              "{\"serverContent\": {}, \"voiceActivity\": {\"type\": \"ACTIVITY_START\", \"audioOffset\": \"1.160s\"}}");
          Assert("Expected response for empty serverContent + voiceActivity", combinedEmptySc.HasValue);
          AssertType("LiveSessionVoiceActivity", combinedEmptySc.Value.Message, out LiveSessionVoiceActivity combinedVa);
          AssertEq("combinedVa.Type", combinedVa.Type, LiveSessionVoiceActivity.VoiceActivityType.ActivityStart);
          AssertEq("combinedVa.AudioOffset", combinedVa.AudioOffset, (TimeSpan?)TimeSpan.FromMilliseconds(1160));

          // 7. Combined non-empty serverContent + voiceActivity yields both messages via FromJsonFrames
          var multiFrames = LiveSessionResponse.FromJsonFrames(
              "{\"serverContent\": {\"inputTranscription\": {\"text\": \"hello\"}}, \"voiceActivity\": {\"type\": \"ACTIVITY_END\", \"audioOffset\": \"5.200s\"}}").ToList();
          AssertEq("FromJsonFrames count", multiFrames.Count, 2);
          AssertType("First multiFrame", multiFrames[0].Message, out LiveSessionVoiceActivity multiVa);
          AssertEq("multiVa.Type", multiVa.Type, LiveSessionVoiceActivity.VoiceActivityType.ActivityEnd);
          AssertEq("multiVa.AudioOffset", multiVa.AudioOffset, (TimeSpan?)TimeSpan.FromMilliseconds(5200));
          AssertType("Second multiFrame", multiFrames[1].Message, out LiveSessionContent multiSc);
          AssertEq("multiSc.InputTranscription", multiSc.InputTranscription?.Text, "hello");
        }
      }
      finally
      {
        System.Globalization.CultureInfo.CurrentCulture = originalCulture;
      }

      return Task.CompletedTask;
    }

    Task InternalTestLiveFunctionBehaviorSerialization()
    {
      AssertEq("LiveFunctionBehavior member count",
          Enum.GetNames(typeof(LiveFunctionBehavior)).Length, 2);
      AssertEq("LiveFunctionBehavior.Blocking value", (int)LiveFunctionBehavior.Blocking, 0);
      AssertEq("LiveFunctionBehavior.NonBlocking value", (int)LiveFunctionBehavior.NonBlocking, 1);

      var schemaParams = new Dictionary<string, Schema>
      {
        { "city", Schema.String("The city name.") }
      };
      var jsonSchemaParams = new Dictionary<string, JsonSchema>
      {
        { "city", JsonSchema.String("The city name.") }
      };
      Func<string, string> lookupWeather = city => city;

      var cases = new (LiveFunctionBehavior? Input, string Expected)[]
      {
        (null, null),
        (LiveFunctionBehavior.Blocking, "BLOCKING"),
        (LiveFunctionBehavior.NonBlocking, "NON_BLOCKING"),
      };

      foreach (var testCase in cases)
      {
        // 1. Schema constructor
        var schemaDecl = testCase.Input.HasValue
            ? new FunctionDeclaration("get_weather", "Gets weather.", schemaParams, behavior: testCase.Input)
            : new FunctionDeclaration("get_weather", "Gets weather.", schemaParams);
        AssertType("schemaDecl round-trip",
            Json.Deserialize(Json.Serialize(schemaDecl.ToJson())),
            out Dictionary<string, object> schemaJson);
        if (testCase.Expected == null)
        {
          Assert("Schema FunctionDeclaration should omit behavior when null", !schemaJson.ContainsKey("behavior"));
        }
        else
        {
          AssertEq($"Schema FunctionDeclaration behavior ({testCase.Input})", schemaJson["behavior"], testCase.Expected);
        }

        // 2. JsonSchema constructor
        var jsonSchemaDecl = testCase.Input.HasValue
            ? new FunctionDeclaration("get_weather", "Gets weather.", jsonSchemaParams, behavior: testCase.Input)
            : new FunctionDeclaration("get_weather", "Gets weather.", jsonSchemaParams);
        AssertType("jsonSchemaDecl round-trip",
            Json.Deserialize(Json.Serialize(jsonSchemaDecl.ToJson())),
            out Dictionary<string, object> jsonSchemaJson);
        if (testCase.Expected == null)
        {
          Assert("JsonSchema FunctionDeclaration should omit behavior when null", !jsonSchemaJson.ContainsKey("behavior"));
        }
        else
        {
          AssertEq($"JsonSchema FunctionDeclaration behavior ({testCase.Input})", jsonSchemaJson["behavior"], testCase.Expected);
        }

        // 3. AutoFunctionDeclaration constructor
        var autoDecl = testCase.Input.HasValue
            ? new AutoFunctionDeclaration(lookupWeather, "Gets weather.", "get_weather", behavior: testCase.Input)
            : new AutoFunctionDeclaration(lookupWeather, "Gets weather.", "get_weather");
        AssertType("autoDecl round-trip",
            Json.Deserialize(Json.Serialize(autoDecl.ToJson())),
            out Dictionary<string, object> autoJson);
        if (testCase.Expected == null)
        {
          Assert("AutoFunctionDeclaration should omit behavior when null", !autoJson.ContainsKey("behavior"));
        }
        else
        {
          AssertEq($"AutoFunctionDeclaration behavior ({testCase.Input})", autoJson["behavior"], testCase.Expected);
        }

        // 4. Tool wrapper preserves behavior for both declaration kinds
        AssertType("Tool(FunctionDeclaration) round-trip",
            Json.Deserialize(Json.Serialize(new Tool(schemaDecl).ToJson())),
            out Dictionary<string, object> toolJson);
        AssertType("tool functionDeclarations", toolJson["functionDeclarations"], out List<object> toolDecls);
        AssertType("tool decl[0]", toolDecls[0], out Dictionary<string, object> toolDecl0);
        if (testCase.Expected == null)
        {
          Assert("Tool FunctionDeclaration should omit behavior when null", !toolDecl0.ContainsKey("behavior"));
        }
        else
        {
          AssertEq($"Tool FunctionDeclaration behavior ({testCase.Input})", toolDecl0["behavior"], testCase.Expected);
        }

        AssertType("Tool(AutoFunctionDeclaration) round-trip",
            Json.Deserialize(Json.Serialize(new Tool(autoDecl).ToJson())),
            out Dictionary<string, object> autoToolJson);
        AssertType("autoTool functionDeclarations", autoToolJson["functionDeclarations"], out List<object> autoToolDecls);
        AssertType("autoTool decl[0]", autoToolDecls[0], out Dictionary<string, object> autoToolDecl0);
        if (testCase.Expected == null)
        {
          Assert("Tool AutoFunctionDeclaration should omit behavior when null", !autoToolDecl0.ContainsKey("behavior"));
        }
        else
        {
          AssertEq($"Tool AutoFunctionDeclaration behavior ({testCase.Input})", autoToolDecl0["behavior"], testCase.Expected);
        }
      }

      // Default struct omits behavior
      var defaultDecl = default(FunctionDeclaration);
      Assert("default FunctionDeclaration should omit behavior", !defaultDecl.ToJson().ContainsKey("behavior"));

      bool caughtUnknownBehavior = false;
      try
      {
        _ = ((LiveFunctionBehavior)99).LiveFunctionBehaviorToString();
      }
      catch (ArgumentOutOfRangeException)
      {
        caughtUnknownBehavior = true;
      }
      Assert("Expected ArgumentOutOfRangeException for unknown LiveFunctionBehavior", caughtUnknownBehavior);

      return Task.CompletedTask;
    }

    Task InternalTestFunctionResponseSchedulingSerialization()
    {
      AssertEq("FunctionResponseScheduling member count",
          Enum.GetNames(typeof(FunctionResponseScheduling)).Length, 3);
      AssertEq("FunctionResponseScheduling.Silent value", (int)FunctionResponseScheduling.Silent, 0);
      AssertEq("FunctionResponseScheduling.WhenIdle value", (int)FunctionResponseScheduling.WhenIdle, 1);
      AssertEq("FunctionResponseScheduling.Interrupt value", (int)FunctionResponseScheduling.Interrupt, 2);

      var payload = new Dictionary<string, object> { { "forecast", "Sunny, 68F" } };
      var cases = new (FunctionResponseScheduling? Input, string Expected)[]
      {
        (null, null),
        (FunctionResponseScheduling.Silent, "SILENT"),
        (FunctionResponseScheduling.WhenIdle, "WHEN_IDLE"),
        (FunctionResponseScheduling.Interrupt, "INTERRUPT"),
      };

      foreach (var testCase in cases)
      {
        var part = testCase.Input.HasValue
            ? new ModelContent.FunctionResponsePart("get_weather", payload, id: "call_1", scheduling: testCase.Input)
            : new ModelContent.FunctionResponsePart("get_weather", payload, id: "call_1");

        AssertEq($"FunctionResponsePart.Scheduling ({testCase.Input})", part.Scheduling, testCase.Input);

        var rawPartJson = ((ModelContent.Part)part).ToJson();
        AssertType("part round-trip",
            Json.Deserialize(Json.Serialize(rawPartJson)),
            out Dictionary<string, object> roundTripped);
        AssertType("functionResponse object",
            roundTripped["functionResponse"],
            out Dictionary<string, object> frDict);

        AssertEq("functionResponse.name", frDict["name"], "get_weather");
        AssertEq("functionResponse.id", frDict["id"], "call_1");
        if (testCase.Expected == null)
        {
          Assert("FunctionResponsePart should omit scheduling when null", !frDict.ContainsKey("scheduling"));
        }
        else
        {
          AssertEq($"FunctionResponsePart scheduling ({testCase.Input})", frDict["scheduling"], testCase.Expected);
        }
      }

      // Scheduling set without an explicit call id
      var noIdPart = new ModelContent.FunctionResponsePart(
          "get_weather", payload, scheduling: FunctionResponseScheduling.Interrupt);
      AssertType("noId part round-trip",
          Json.Deserialize(Json.Serialize(((ModelContent.Part)noIdPart).ToJson())),
          out Dictionary<string, object> noIdOuter);
      AssertType("noId functionResponse",
          noIdOuter["functionResponse"],
          out Dictionary<string, object> noIdInner);
      Assert("noId functionResponse should omit id", !noIdInner.ContainsKey("id"));
      AssertEq("noId functionResponse scheduling", noIdInner["scheduling"], "INTERRUPT");

      // Helper factory and default struct omit scheduling
      var helperContent = ModelContent.FunctionResponse("get_weather", payload, "call_2");
      AssertType("helper content round-trip",
          Json.Deserialize(Json.Serialize(helperContent.ToJson())),
          out Dictionary<string, object> helperJson);
      AssertType("helper parts", helperJson["parts"], out List<object> helperParts);
      AssertType("helper part[0]", helperParts[0], out Dictionary<string, object> helperPart0);
      AssertType("helper functionResponse", helperPart0["functionResponse"], out Dictionary<string, object> helperFr);
      Assert("ModelContent.FunctionResponse should omit scheduling", !helperFr.ContainsKey("scheduling"));

      var defaultPart = default(ModelContent.FunctionResponsePart);
      AssertEq<FunctionResponseScheduling?>("default part Scheduling", defaultPart.Scheduling, null);
      AssertType("default functionResponse",
          ((ModelContent.Part)defaultPart).ToJson()["functionResponse"],
          out Dictionary<string, object> defaultFr);
      Assert("default FunctionResponsePart should omit scheduling", !defaultFr.ContainsKey("scheduling"));

      bool caughtUnknownScheduling = false;
      try
      {
        _ = ((FunctionResponseScheduling)99).FunctionResponseSchedulingToString();
      }
      catch (ArgumentOutOfRangeException)
      {
        caughtUnknownScheduling = true;
      }
      Assert("Expected ArgumentOutOfRangeException for unknown FunctionResponseScheduling", caughtUnknownScheduling);

      return Task.CompletedTask;
    }

    Task InternalTestLiveGenerationConfigThinkingConfigSerialization()
    {
      // 1. Omitted when null
      var emptyConfig = new LiveGenerationConfig();
      AssertType("empty LiveGenerationConfig round-trip",
          Json.Deserialize(Json.Serialize(emptyConfig.ToJson())),
          out Dictionary<string, object> emptyJson);
      Assert("Empty LiveGenerationConfig should omit thinkingConfig", !emptyJson.ContainsKey("thinkingConfig"));

      var audioOnlyConfig = new LiveGenerationConfig(
          responseModalities: new[] { ResponseModality.Audio });
      AssertType("audioOnly LiveGenerationConfig round-trip",
          Json.Deserialize(Json.Serialize(audioOnlyConfig.ToJson())),
          out Dictionary<string, object> audioOnlyJson);
      Assert("Audio-only LiveGenerationConfig should omit thinkingConfig", !audioOnlyJson.ContainsKey("thinkingConfig"));

      // 2. Populated with ThinkingLevel.Medium and includeThoughts: true
      var thinkingConfig = new LiveGenerationConfig(
          responseModalities: new[] { ResponseModality.Audio },
          speechConfig: SpeechConfig.UsePrebuiltVoice("Puck"),
          thinkingConfig: new ThinkingConfig(
              thinkingLevel: ThinkingConfig.ThinkingLevel.Medium,
              includeThoughts: true));
      AssertType("thinking LiveGenerationConfig round-trip",
          Json.Deserialize(Json.Serialize(thinkingConfig.ToJson())),
          out Dictionary<string, object> thinkingLiveJson);
      Assert("LiveGenerationConfig missing thinkingConfig", thinkingLiveJson.ContainsKey("thinkingConfig"));
      AssertType("thinkingConfig dict",
          thinkingLiveJson["thinkingConfig"],
          out Dictionary<string, object> thinkingDict);
      AssertEq("thinkingConfig.thinkingLevel", thinkingDict["thinkingLevel"], "MEDIUM");
      AssertEq("thinkingConfig.includeThoughts", thinkingDict["includeThoughts"], true);
      Assert("thinkingConfig should omit thinkingBudget", !thinkingDict.ContainsKey("thinkingBudget"));
      Assert("LiveGenerationConfig should keep speechConfig", thinkingLiveJson.ContainsKey("speechConfig"));
      Assert("LiveGenerationConfig should keep responseModalities", thinkingLiveJson.ContainsKey("responseModalities"));

      // 3. Low and High without includeThoughts
      foreach (var levelCase in new (ThinkingConfig.ThinkingLevel Level, string Wire)[]
      {
        (ThinkingConfig.ThinkingLevel.Low, "LOW"),
        (ThinkingConfig.ThinkingLevel.High, "HIGH"),
      })
      {
        var cfg = new LiveGenerationConfig(thinkingConfig: new ThinkingConfig(levelCase.Level));
        AssertType("levelConfig round-trip",
            Json.Deserialize(Json.Serialize(cfg.ToJson())),
            out Dictionary<string, object> cfgJson);
        AssertType("level thinkingConfig", cfgJson["thinkingConfig"], out Dictionary<string, object> levelDict);
        AssertEq($"thinkingLevel ({levelCase.Level})", levelDict["thinkingLevel"], levelCase.Wire);
        Assert("includeThoughts should be omitted when null", !levelDict.ContainsKey("includeThoughts"));
      }

      return Task.CompletedTask;
    }

    Task InternalTestLiveSessionInteractionStatusParsing()
    {
      AssertEq("InteractionStatus.Unspecified value", (int)InteractionStatus.Unspecified, 0);
      AssertEq("InteractionStatus.InProgress value", (int)InteractionStatus.InProgress, 1);
      AssertEq("InteractionStatus.Idle value", (int)InteractionStatus.Idle, 2);
      AssertEq("InteractionStatus member count (deprecated REQUIRES_ACTION excluded)",
          Enum.GetNames(typeof(InteractionStatus)).Length, 3);

      // 1. Absent interactionStatus -> null
      var absentDict = new Dictionary<string, object>
      {
        { "serverContent", new Dictionary<string, object> { { "turnComplete", true } } }
      };
      AssertType("absent round-trip",
          Json.Deserialize(Json.Serialize(absentDict)),
          out Dictionary<string, object> absentParsed);
      LiveSessionResponse? absentResp = LiveSessionResponse.FromJson(absentParsed);
      Assert("Expected response for absent interactionStatus", absentResp.HasValue);
      AssertType("absent LiveSessionContent", absentResp.Value.Message, out LiveSessionContent absentContent);
      AssertEq("absent TurnComplete", absentContent.TurnComplete, true);
      AssertEq<InteractionStatus?>("absent InteractionStatus", absentContent.InteractionStatus, null);

      // 2. Explicit null interactionStatus -> null
      var nullDict = new Dictionary<string, object>
      {
        { "serverContent", new Dictionary<string, object> {
          { "turnComplete", true },
          { "interactionStatus", null }
        } }
      };
      AssertType("null round-trip",
          Json.Deserialize(Json.Serialize(nullDict)),
          out Dictionary<string, object> nullParsed);
      LiveSessionResponse? nullResp = LiveSessionResponse.FromJson(nullParsed);
      Assert("Expected response for null interactionStatus", nullResp.HasValue);
      AssertType("null LiveSessionContent", nullResp.Value.Message, out LiveSessionContent nullContent);
      AssertEq<InteractionStatus?>("null InteractionStatus", nullContent.InteractionStatus, null);

      // 3. Known, deprecated, and unknown wire strings
      var statusCases = new (string Wire, InteractionStatus Expected)[]
      {
        ("INTERACTION_STATUS_UNSPECIFIED", InteractionStatus.Unspecified),
        ("IN_PROGRESS", InteractionStatus.InProgress),
        ("IDLE", InteractionStatus.Idle),
        ("REQUIRES_ACTION", InteractionStatus.Unspecified),
        ("FUTURE_VALUE", InteractionStatus.Unspecified),
      };

      foreach (var statusCase in statusCases)
      {
        var rawFrame = new Dictionary<string, object>
        {
          { "serverContent", new Dictionary<string, object> {
            { "turnComplete", true },
            { "interactionStatus", statusCase.Wire }
          } }
        };
        AssertType($"round-trip ({statusCase.Wire})",
            Json.Deserialize(Json.Serialize(rawFrame)),
            out Dictionary<string, object> parsedFrame);
        LiveSessionResponse? resp = LiveSessionResponse.FromJson(parsedFrame);
        Assert($"Expected response for {statusCase.Wire}", resp.HasValue);
        AssertType($"LiveSessionContent ({statusCase.Wire})", resp.Value.Message, out LiveSessionContent content);
        AssertEq($"TurnComplete ({statusCase.Wire})", content.TurnComplete, true);
        AssertEq($"InteractionStatus ({statusCase.Wire})",
            content.InteractionStatus, (InteractionStatus?)statusCase.Expected);
      }

      // 4. Combined voiceActivity + serverContent frame via FromJsonFrames
      var combinedRaw = new Dictionary<string, object>
      {
        { "voiceActivity", new Dictionary<string, object> {
          { "type", "ACTIVITY_END" },
          { "audioOffset", "2.000s" }
        } },
        { "serverContent", new Dictionary<string, object> {
          { "turnComplete", true },
          { "interactionStatus", "IN_PROGRESS" }
        } }
      };
      var frames = LiveSessionResponse.FromJsonFrames(Json.Serialize(combinedRaw)).ToList();
      AssertEq("FromJsonFrames count with interactionStatus", frames.Count, 2);
      AssertType("frames[0] VoiceActivity", frames[0].Message, out LiveSessionVoiceActivity va);
      AssertEq("frames[0] Type", va.Type, LiveSessionVoiceActivity.VoiceActivityType.ActivityEnd);
      AssertType("frames[1] LiveSessionContent", frames[1].Message, out LiveSessionContent combinedContent);
      AssertEq("frames[1] TurnComplete", combinedContent.TurnComplete, true);
      AssertEq("frames[1] InteractionStatus",
          combinedContent.InteractionStatus, (InteractionStatus?)InteractionStatus.InProgress);

      // 5. Non-string interactionStatus throws InvalidCastException
      bool caughtInvalidCast = false;
      try
      {
        LiveSessionResponse.FromJson("{\"serverContent\": {\"interactionStatus\": 42}}");
      }
      catch (InvalidCastException)
      {
        caughtInvalidCast = true;
      }
      Assert("Should throw InvalidCastException for non-string interactionStatus", caughtInvalidCast);

      return Task.CompletedTask;
    }

    Task InternalTestLiveSessionShouldEndReceiveStream()
    {
      AssertEq("default LiveSessionContent ShouldEndReceiveStream",
          default(LiveSessionContent).ShouldEndReceiveStream, false);

      var cases = new (string Label, bool TurnComplete, string StatusWire, bool ExpectedEnd)[]
      {
        ("turnComplete=false, status=null", false, null, false),
        ("turnComplete=false, status=IDLE", false, "IDLE", false),
        ("turnComplete=false, status=IN_PROGRESS", false, "IN_PROGRESS", false),
        ("turnComplete=true, status=null", true, null, true),
        ("turnComplete=true, status=UNSPECIFIED", true, "INTERACTION_STATUS_UNSPECIFIED", true),
        ("turnComplete=true, status=IDLE", true, "IDLE", true),
        ("turnComplete=true, status=IN_PROGRESS", true, "IN_PROGRESS", false),
      };

      foreach (var testCase in cases)
      {
        var serverContentDict = new Dictionary<string, object>
        {
          { "turnComplete", testCase.TurnComplete }
        };
        if (testCase.StatusWire != null)
        {
          serverContentDict["interactionStatus"] = testCase.StatusWire;
        }
        var rawFrame = new Dictionary<string, object>
        {
          { "serverContent", serverContentDict }
        };
        AssertType($"round-trip ({testCase.Label})",
            Json.Deserialize(Json.Serialize(rawFrame)),
            out Dictionary<string, object> parsedFrame);
        LiveSessionResponse? resp = LiveSessionResponse.FromJson(parsedFrame);
        Assert($"Expected response for {testCase.Label}", resp.HasValue);
        AssertType($"LiveSessionContent ({testCase.Label})",
            resp.Value.Message, out LiveSessionContent content);
        AssertEq($"ShouldEndReceiveStream ({testCase.Label})",
            content.ShouldEndReceiveStream, testCase.ExpectedEnd);
      }

      // Multi-frame sequence: intermediate IN_PROGRESS turnComplete stays open until IDLE.
      string[] wireFrames = new[]
      {
        "{\"serverContent\": {\"turnComplete\": false}}",
        "{\"serverContent\": {\"turnComplete\": true, \"interactionStatus\": \"IN_PROGRESS\"}}",
        "{\"serverContent\": {\"turnComplete\": true, \"interactionStatus\": \"IDLE\"}}",
        "{\"serverContent\": {\"turnComplete\": true}}",
      };
      var yielded = new List<LiveSessionContent>();
      bool ended = false;
      foreach (string wireFrame in wireFrames)
      {
        foreach (LiveSessionResponse response in LiveSessionResponse.FromJsonFrames(wireFrame))
        {
          AssertType("stream frame LiveSessionContent", response.Message, out LiveSessionContent content);
          yielded.Add(content);
          if (content.ShouldEndReceiveStream)
          {
            ended = true;
            break;
          }
        }
        if (ended)
        {
          break;
        }
      }
      Assert("Expected stream to end on IDLE turnComplete", ended);
      AssertEq("Yielded frame count", yielded.Count, 3);
      AssertEq("Intermediate frame TurnComplete", yielded[1].TurnComplete, true);
      AssertEq("Intermediate frame InteractionStatus",
          yielded[1].InteractionStatus, (InteractionStatus?)InteractionStatus.InProgress);
      AssertEq("Final frame InteractionStatus",
          yielded[2].InteractionStatus, (InteractionStatus?)InteractionStatus.Idle);

      return Task.CompletedTask;
    }

    // Test end-to-end Live API VoiceActivity signals (ActivityStart and ActivityEnd) with spoken audio.
    async Task TestLiveVoiceActivity(Backend backend)
    {
      FirebaseAI ai = backend == Backend.AgentPlatform
          ? GetFirebaseAI(backend, location: "us-central1")
          : GetFirebaseAI(backend);

      const string liveModelName = "gemini-3.8-live";
      var synthModel = ai.GetLiveModel(
          liveModelName,
          liveGenerationConfig: new LiveGenerationConfig(
              responseModalities: new[] { ResponseModality.Audio }));

      List<float> samples24k = new List<float>();
      using (var ctsSynth = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(45)))
      using (var synthSession = await synthModel.ConnectAsync(cancellationToken: ctsSynth.Token))
      {
        await synthSession.SendAsync(
            ModelContent.Text("Please say clearly in one short sentence: Hello Gemini, one two three four five."),
            turnComplete: true,
            cancellationToken: ctsSynth.Token);

        await foreach (var resp in synthSession.ReceiveAsync(ctsSynth.Token))
        {
          foreach (var chunk in resp.AudioAsFloat ?? Enumerable.Empty<float[]>())
          {
            samples24k.AddRange(chunk);
          }
        }
        await synthSession.CloseAsync(System.Threading.CancellationToken.None);
      }

      Assert("Expected synthesized speech samples for Live VoiceActivity test", samples24k.Count > 4000);

      // Resample 24kHz -> 16kHz
      const int targetRate = 16000;
      float[] speech16k = ResampleLinear(samples24k.ToArray(), 24000, targetRate);

      List<float> fullStream = new List<float>(targetRate * 4 + speech16k.Length);
      fullStream.AddRange(new float[targetRate]); // 1s leading silence
      fullStream.AddRange(speech16k);
      fullStream.AddRange(new float[targetRate * 3]); // 3s trailing silence

      var vadModel = ai.GetLiveModel(
          liveModelName,
          liveGenerationConfig: new LiveGenerationConfig(
              responseModalities: new[] { ResponseModality.Audio },
              inputAudioTranscription: new AudioTranscriptionConfig(),
              outputAudioTranscription: new AudioTranscriptionConfig()));

      List<LiveSessionVoiceActivity> voiceActivities = new List<LiveSessionVoiceActivity>();
      using (var ctsVad = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60)))
      using (var vadSession = await vadModel.ConnectAsync(cancellationToken: ctsVad.Token))
      {
        Task receiveTask = Task.Run(async () =>
        {
          try
          {
            await foreach (var resp in vadSession.ReceiveAsync(ctsVad.Token))
            {
              if (resp.Message is LiveSessionVoiceActivity va)
              {
                voiceActivities.Add(va);
              }
            }
          }
          catch (OperationCanceledException) { }
        });

        const int chunkSize = 1600; // 100ms @ 16kHz
        try
        {
          for (int offset = 0; offset < fullStream.Count && !ctsVad.IsCancellationRequested; offset += chunkSize)
          {
            int count = Math.Min(chunkSize, fullStream.Count - offset);
            float[] chunk = fullStream.GetRange(offset, count).ToArray();
            await vadSession.SendAudioAsync(chunk, ctsVad.Token);
            await Task.Delay(50, ctsVad.Token);
          }
        }
        catch (OperationCanceledException) { }

        var finished = await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromSeconds(20)));
        if (finished != receiveTask)
        {
          ctsVad.Cancel();
        }
        await receiveTask;

        try { await vadSession.CloseAsync(System.Threading.CancellationToken.None); } catch { }
      }

      foreach (var va in voiceActivities)
      {
        DebugLog($"[TestLiveVoiceActivity {backend}] Type={va.Type}, AudioOffset={va.AudioOffset}");
      }

      bool sawStart = voiceActivities.Any(
          v => v.Type == LiveSessionVoiceActivity.VoiceActivityType.ActivityStart &&
               v.AudioOffset >= TimeSpan.Zero);
      bool sawEnd = voiceActivities.Any(
          v => v.Type == LiveSessionVoiceActivity.VoiceActivityType.ActivityEnd &&
               v.AudioOffset > TimeSpan.Zero);

      Assert($"Expected ActivityStart in LiveSessionVoiceActivity events (count={voiceActivities.Count})", sawStart);
      Assert($"Expected ActivityEnd in LiveSessionVoiceActivity events (count={voiceActivities.Count})", sawEnd);
    }

    Task InternalTestLiveSessionResponseUsageMetadata()
    {
      // 1. Agent Platform Live frame (candidatesTokenCount + candidatesTokensDetails)
      string agentPlatformJson = @"
      {
        ""serverContent"": {
          ""turnComplete"": true
        },
        ""usageMetadata"": {
          ""promptTokenCount"": 6,
          ""candidatesTokenCount"": 22,
          ""totalTokenCount"": 28,
          ""thoughtsTokenCount"": 4,
          ""promptTokensDetails"": [
            { ""modality"": ""TEXT"", ""tokenCount"": 6 }
          ],
          ""candidatesTokensDetails"": [
            { ""modality"": ""AUDIO"", ""tokenCount"": 22 }
          ]
        }
      }";
      LiveSessionResponse? agentResp = LiveSessionResponse.FromJson(agentPlatformJson);
      Assert("agentResp should not be null", agentResp.HasValue);
      Assert("agentResp.Message should be LiveSessionContent", agentResp.Value.Message is LiveSessionContent);
      Assert("agentResp.UsageMetadata should not be null", agentResp.Value.UsageMetadata.HasValue);
      UsageMetadata agentUsage = agentResp.Value.UsageMetadata.Value;
      AssertEq("agentUsage.PromptTokenCount", agentUsage.PromptTokenCount, 6);
      AssertEq("agentUsage.CandidatesTokenCount", agentUsage.CandidatesTokenCount, 22);
      AssertEq("agentUsage.TotalTokenCount", agentUsage.TotalTokenCount, 28);
      AssertEq("agentUsage.ThoughtsTokenCount", agentUsage.ThoughtsTokenCount, 4);
      AssertEq("agentUsage.PromptTokensDetails.Count", agentUsage.PromptTokensDetails.Count, 1);
      AssertEq("agentUsage.PromptTokensDetails[0].Modality", agentUsage.PromptTokensDetails[0].Modality, ContentModality.Text);
      AssertEq("agentUsage.PromptTokensDetails[0].TokenCount", agentUsage.PromptTokensDetails[0].TokenCount, 6);
      AssertEq("agentUsage.CandidatesTokensDetails.Count", agentUsage.CandidatesTokensDetails.Count, 1);
      AssertEq("agentUsage.CandidatesTokensDetails[0].Modality", agentUsage.CandidatesTokensDetails[0].Modality, ContentModality.Audio);
      AssertEq("agentUsage.CandidatesTokensDetails[0].TokenCount", agentUsage.CandidatesTokensDetails[0].TokenCount, 22);

      // 2. Gemini Developer API Live frame (responseTokenCount + responseTokensDetails)
      string googleAiJson = @"
      {
        ""serverContent"": {
          ""turnComplete"": true
        },
        ""usageMetadata"": {
          ""promptTokenCount"": 1120,
          ""responseTokenCount"": 31,
          ""totalTokenCount"": 1151,
          ""thoughtsTokenCount"": 29,
          ""promptTokensDetails"": [
            { ""modality"": ""TEXT"", ""tokenCount"": 1120 }
          ],
          ""responseTokensDetails"": [
            { ""modality"": ""AUDIO"", ""tokenCount"": 31 }
          ]
        }
      }";
      LiveSessionResponse? googleResp = LiveSessionResponse.FromJson(googleAiJson);
      Assert("googleResp should not be null", googleResp.HasValue);
      Assert("googleResp.UsageMetadata should not be null", googleResp.Value.UsageMetadata.HasValue);
      UsageMetadata googleUsage = googleResp.Value.UsageMetadata.Value;
      AssertEq("googleUsage.PromptTokenCount", googleUsage.PromptTokenCount, 1120);
      AssertEq("googleUsage.CandidatesTokenCount", googleUsage.CandidatesTokenCount, 31);
      AssertEq("googleUsage.TotalTokenCount", googleUsage.TotalTokenCount, 1151);
      AssertEq("googleUsage.ThoughtsTokenCount", googleUsage.ThoughtsTokenCount, 29);
      AssertEq("googleUsage.CandidatesTokensDetails.Count", googleUsage.CandidatesTokensDetails.Count, 1);
      AssertEq("googleUsage.CandidatesTokensDetails[0].Modality", googleUsage.CandidatesTokensDetails[0].Modality, ContentModality.Audio);
      AssertEq("googleUsage.CandidatesTokensDetails[0].TokenCount", googleUsage.CandidatesTokensDetails[0].TokenCount, 31);

      // 3. Standalone usageMetadata frame (continuous streaming models)
      string standaloneJson = @"
      {
        ""usageMetadata"": {
          ""promptTokenCount"": 120,
          ""responseTokenCount"": 95,
          ""totalTokenCount"": 215
        }
      }";
      LiveSessionResponse? standaloneResp = LiveSessionResponse.FromJson(standaloneJson);
      Assert("standaloneResp should not be null", standaloneResp.HasValue);
      Assert("standaloneResp.Message should not be null", standaloneResp.Value.Message != null);
      Assert("standaloneResp.UsageMetadata should not be null", standaloneResp.Value.UsageMetadata.HasValue);
      AssertEq("standaloneResp.UsageMetadata.CandidatesTokenCount", standaloneResp.Value.UsageMetadata.Value.CandidatesTokenCount, 95);
      AssertEq("standaloneResp.Text", standaloneResp.Value.Text, "");

      // 4. Omitted and explicit null usageMetadata
      LiveSessionResponse? omittedResp = LiveSessionResponse.FromJson(@"{""serverContent"": {""turnComplete"": false}}");
      Assert("omittedResp should not be null", omittedResp.HasValue);
      Assert("omittedResp.UsageMetadata should be null", !omittedResp.Value.UsageMetadata.HasValue);

      LiveSessionResponse? nullUsageResp = LiveSessionResponse.FromJson(@"{""serverContent"": {""turnComplete"": true}, ""usageMetadata"": null}");
      Assert("nullUsageResp should not be null", nullUsageResp.HasValue);
      Assert("nullUsageResp.UsageMetadata should be null", !nullUsageResp.Value.UsageMetadata.HasValue);

      // 5. Explicit null candidatesTokenCount falls back to responseTokenCount
      LiveSessionResponse? nullFallbackResp = LiveSessionResponse.FromJson(
          @"{""serverContent"": {""turnComplete"": true}, ""usageMetadata"": {""promptTokenCount"": 10, ""candidatesTokenCount"": null, ""responseTokenCount"": 31, ""totalTokenCount"": 41}}");
      Assert("nullFallbackResp should not be null", nullFallbackResp.HasValue);
      Assert("nullFallbackResp.UsageMetadata should not be null", nullFallbackResp.Value.UsageMetadata.HasValue);
      AssertEq("nullFallbackResp.UsageMetadata.CandidatesTokenCount", nullFallbackResp.Value.UsageMetadata.Value.CandidatesTokenCount, 31);

      // 6. Combined voiceActivity + serverContent + usageMetadata via FromJsonFrames (no double-counting)
      var combinedFrames = new List<LiveSessionResponse>(LiveSessionResponse.FromJsonFrames(
          @"{""voiceActivity"": {""voiceActivityType"": ""ACTIVITY_END""}, ""serverContent"": {""turnComplete"": true}, ""usageMetadata"": {""promptTokenCount"": 5, ""responseTokenCount"": 7, ""totalTokenCount"": 12}}"));
      AssertEq("combinedFrames.Count", combinedFrames.Count, 2);
      Assert("combinedFrames[0] should be LiveSessionVoiceActivity", combinedFrames[0].Message is LiveSessionVoiceActivity);
      Assert("combinedFrames[0].UsageMetadata should be null", !combinedFrames[0].UsageMetadata.HasValue);
      Assert("combinedFrames[1] should be LiveSessionContent", combinedFrames[1].Message is LiveSessionContent);
      Assert("combinedFrames[1].UsageMetadata should not be null", combinedFrames[1].UsageMetadata.HasValue);
      AssertEq("combinedFrames[1].UsageMetadata.CandidatesTokenCount", combinedFrames[1].UsageMetadata.Value.CandidatesTokenCount, 7);

      return Task.CompletedTask;
    }

    // Unit test for public ThoughtSignature getters, constructors, ToJson, and FromJson round-trip across Part types.
    Task InternalTestPartThoughtSignatureSerialization()
    {
      var textPart = new ModelContent.TextPart("hello", thoughtSignature: "sig-text");
      var inlinePart = new ModelContent.InlineDataPart(
          "image/png", new byte[] { 1, 2, 3 }, thoughtSignature: "sig-inline");
      var filePart = new ModelContent.FileDataPart(
          "image/jpeg", new System.Uri("gs://bucket/img.jpg"), thoughtSignature: "sig-file");
      var fnCallPart = new ModelContent.FunctionCallPart(
          "getWeather",
          new Dictionary<string, object> { { "city", "MTV" } },
          id: "call-1",
          thoughtSignature: "sig-fc");
      var execCodePart = new ModelContent.ExecutableCodePart(
          ModelContent.ExecutableCodePart.CodeLanguage.Python,
          "print(1)",
          thoughtSignature: "sig-exec");
      var execResultPart = new ModelContent.CodeExecutionResultPart(
          ModelContent.CodeExecutionResultPart.ExecutionOutcome.Ok,
          "1",
          thoughtSignature: "sig-result");

      AssertEq("TextPart.ThoughtSignature", textPart.ThoughtSignature, "sig-text");
      AssertEq("InlineDataPart.ThoughtSignature", inlinePart.ThoughtSignature, "sig-inline");
      AssertEq("FileDataPart.ThoughtSignature", filePart.ThoughtSignature, "sig-file");
      AssertEq("FunctionCallPart.ThoughtSignature", fnCallPart.ThoughtSignature, "sig-fc");
      AssertEq("ExecutableCodePart.ThoughtSignature", execCodePart.ThoughtSignature, "sig-exec");
      AssertEq("CodeExecutionResultPart.ThoughtSignature", execResultPart.ThoughtSignature, "sig-result");

      var content = new ModelContent(
          "model",
          textPart,
          inlinePart,
          filePart,
          fnCallPart,
          execCodePart,
          execResultPart);
      var wireJson = Json.Deserialize(Json.Serialize(content.ToJson())) as Dictionary<string, object>;
      Assert("wireJson is null", wireJson != null);
      var roundTripped = ModelContent.FromJson(wireJson);
      var rtParts = roundTripped.Parts.ToList();
      AssertEq("RoundTripped Parts count", rtParts.Count, 6);
      AssertEq("RT TextPart sig", ((ModelContent.TextPart)rtParts[0]).ThoughtSignature, "sig-text");
      AssertEq("RT InlineDataPart sig", ((ModelContent.InlineDataPart)rtParts[1]).ThoughtSignature, "sig-inline");
      AssertEq("RT FileDataPart sig", ((ModelContent.FileDataPart)rtParts[2]).ThoughtSignature, "sig-file");
      AssertEq("RT FileDataPart uri", ((ModelContent.FileDataPart)rtParts[2]).Uri.AbsoluteUri, "gs://bucket/img.jpg");
      var parsedFc = (ModelContent.FunctionCallPart)rtParts[3];
      AssertEq("RT FunctionCallPart sig", parsedFc.ThoughtSignature, "sig-fc");
      AssertEq("RT ExecutableCodePart sig", ((ModelContent.ExecutableCodePart)rtParts[4]).ThoughtSignature, "sig-exec");
      AssertEq("RT CodeExecutionResultPart sig", ((ModelContent.CodeExecutionResultPart)rtParts[5]).ThoughtSignature, "sig-result");

      // Direct getter-to-constructor replay compiles cleanly with IReadOnlyDictionary<string, object> Args.
      var replayedFc = new ModelContent.FunctionCallPart(
          parsedFc.Name, parsedFc.Args, parsedFc.Id, parsedFc.ThoughtSignature);
      AssertEq("Replayed FunctionCallPart.Name", replayedFc.Name, "getWeather");
      AssertEq("Replayed FunctionCallPart.Id", replayedFc.Id, "call-1");
      AssertEq("Replayed FunctionCallPart.ThoughtSignature", replayedFc.ThoughtSignature, "sig-fc");
      AssertEq("Replayed FunctionCallPart.Args[city]", replayedFc.Args["city"], "MTV");
      var replayedFcWire = Json.Deserialize(
          Json.Serialize(new ModelContent("model", replayedFc).ToJson())) as Dictionary<string, object>;
      var replayedFcRt = (ModelContent.FunctionCallPart)ModelContent.FromJson(replayedFcWire).Parts.First();
      AssertEq("Replayed FunctionCallPart RT Name", replayedFcRt.Name, "getWeather");
      AssertEq("Replayed FunctionCallPart RT Id", replayedFcRt.Id, "call-1");
      AssertEq("Replayed FunctionCallPart RT ThoughtSignature", replayedFcRt.ThoughtSignature, "sig-fc");
      AssertEq("Replayed FunctionCallPart RT Args[city]", replayedFcRt.Args["city"], "MTV");

      // Null args yields an empty Args dictionary and caller dictionary mutations do not affect Args.
      var nullArgsFc = new ModelContent.FunctionCallPart("ping", null, id: "call-null", thoughtSignature: "sig-null");
      Assert("nullArgsFc.Args should be empty non-null", nullArgsFc.Args != null && nullArgsFc.Args.Count == 0);
      var mutableArgs = new Dictionary<string, object> { { "k", "v1" } };
      var copiedFc = new ModelContent.FunctionCallPart("check", mutableArgs);
      mutableArgs["k"] = "v2";
      mutableArgs["extra"] = 1;
      AssertEq("copiedFc.Args[k]", copiedFc.Args["k"], "v1");
      AssertEq("copiedFc.Args.Count", copiedFc.Args.Count, 1);

      var fnResponseContent = new ModelContent(
          "user",
          new ModelContent.FunctionResponsePart(
              "getWeather",
              new Dictionary<string, object> { { "temp", 72 } },
              id: "call-1"));
      var fnResponseJson = (fnResponseContent.ToJson()["parts"] as List<Dictionary<string, object>>)[0];
      Assert("FunctionResponsePart omits thoughtSignature", !fnResponseJson.ContainsKey("thoughtSignature"));

      // null thoughtSignature is omitted on the wire; empty string "" is passed through.
      var nullSigPart = new ModelContent.TextPart("plain");
      var nullSigJson = ((ModelContent.Part)nullSigPart).ToJson();
      Assert("null thoughtSignature should be omitted", !nullSigJson.ContainsKey("thoughtSignature"));

      var emptySigContent = new ModelContent("model", new ModelContent.TextPart("empty-sig", thoughtSignature: ""));
      var emptySigWire = Json.Deserialize(Json.Serialize(emptySigContent.ToJson())) as Dictionary<string, object>;
      var emptySigPartJson = (emptySigWire["parts"] as List<object>)[0] as Dictionary<string, object>;
      Assert("empty thoughtSignature key should be preserved", emptySigPartJson.ContainsKey("thoughtSignature"));
      AssertEq("empty thoughtSignature wire value", emptySigPartJson["thoughtSignature"], "");
      var emptySigRt = ModelContent.FromJson(emptySigWire);
      AssertEq("RT empty thoughtSignature", ((ModelContent.TextPart)emptySigRt.Parts.First()).ThoughtSignature, "");

      // FileDataPart with missing mimeType defaults to ""; malformed/missing fileUri parts are skipped gracefully.
      string fileDataEdgeJson = @"
      {
        ""role"": ""model"",
        ""parts"": [
          {
            ""fileData"": { ""fileUri"": ""https://example.com/files/doc.pdf"" },
            ""thoughtSignature"": ""sig-no-mime""
          },
          {
            ""fileData"": { ""mimeType"": ""image/png"", ""fileUri"": ""://malformed-uri"" }
          },
          {
            ""fileData"": { ""mimeType"": ""image/png"" }
          },
          {
            ""text"": ""after-malformed""
          }
        ]
      }";
      var edgeContent = ModelContent.FromJson(Json.Deserialize(fileDataEdgeJson) as Dictionary<string, object>);
      var edgeParts = edgeContent.Parts.ToList();
      AssertEq("edgeParts.Count (malformed/missing fileUri skipped)", edgeParts.Count, 2);
      AssertType("edgeParts[0]", edgeParts[0], out ModelContent.FileDataPart noMimeFilePart);
      AssertEq("noMimeFilePart.MimeType", noMimeFilePart.MimeType, "");
      AssertEq("noMimeFilePart.Uri", noMimeFilePart.Uri.AbsoluteUri, "https://example.com/files/doc.pdf");
      AssertEq("noMimeFilePart.ThoughtSignature", noMimeFilePart.ThoughtSignature, "sig-no-mime");
      AssertType("edgeParts[1]", edgeParts[1], out ModelContent.TextPart afterMalformed);
      AssertEq("afterMalformed.Text", afterMalformed.Text, "after-malformed");

      return Task.CompletedTask;
    }
  }
}
