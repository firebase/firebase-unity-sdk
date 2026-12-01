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

namespace Firebase.Editor {
  using System;
  using System.IO;
  using System.Linq;
  using System.Text.RegularExpressions;
  using UnityEditor.Android;

  /// <summary>
  /// Excludes annotation-only libraries that crash older versions of R8 from
  /// the generated Android Gradle project when Firestore is used with an older
  /// Android Gradle Plugin.
  /// </summary>
  /// <remarks>
  /// Newer versions of firebase-firestore (27.x and later, via gRPC / Guava)
  /// transitively depend on com.google.errorprone:error_prone_annotations 2.4x
  /// and com.google.j2objc:j2objc-annotations 3.x. Those jars are built with
  /// JDK 21+, whose javac emits MethodParameters entries without a name for
  /// enum methods. When R8 compiles in debug mode (e.g. Unity's "Minify Debug"
  /// option) it keeps MethodParameters attributes, and R8 versions older than
  /// 8.1 (bundled with Android Gradle Plugin 8.0 and older, including 7.4, the
  /// default for Unity 2022.3) fail with a NullPointerException on them.
  /// Release builds are not affected.
  ///
  /// Both libraries only contain annotations used by static analysis / J2ObjC
  /// and are not needed at runtime (firebase-firestore already excludes
  /// error_prone_annotations from its own gRPC dependencies), so they are
  /// excluded from every configuration of the generated Gradle project.
  ///
  /// The exclusion is only added when:
  ///  - Firestore is present in the project.
  ///  - The Android Gradle Plugin is older than
  ///    <see cref="FirstUnaffectedAgpVersion"/>, or its version is unknown.
  ///  - The root build.gradle does not already contain <see cref="OptOutTag"/>.
  ///
  /// To opt out, add the marker string <see cref="OptOutTag"/> anywhere (for
  /// example, in a comment) in the root build.gradle, e.g. through a custom
  /// base Gradle template.
  /// </remarks>
  internal class FirestoreErrorProneAnnotationsExcluder : IPostGenerateGradleAndroidProject {
    // Marker used to detect that the block was already added, and to let users
    // opt out of the modification.
    internal const string OptOutTag = "FirebaseExcludeErrorProneAnnotations";

    // Android Gradle Plugin versions at or above this bundle R8 8.1 or newer,
    // which handles nameless MethodParameters entries, and so are not affected.
    internal const string FirstUnaffectedAgpVersion = "8.1.0";

    // Name of the Firestore Android library, as it appears in Gradle
    // dependencies and in the file names of copied AARs.
    private const string FirestoreAndroidArtifact = "firebase-firestore";

    // Name of the Firestore C# assembly.
    private const string FirestoreAssemblyName = "Firebase.Firestore";

    // Extracts the Android Gradle Plugin version from a build.gradle file, for
    // Unity 2022.2 and newer, e.g.:
    //   id 'com.android.application' version '7.4.2' apply false
    private static readonly Regex AgpVersionRegex = new Regex(
        @"['""]com\.android\.application['""]\s+version\s+['""]([^'""]+)['""]");

    // Extracts the Android Gradle Plugin version from a build.gradle file, for
    // Unity 2022.1 and older, e.g.:
    //   classpath 'com.android.tools.build:gradle:4.0.1'
    private static readonly Regex AgpVersionLegacyRegex = new Regex(
        @"['""]com\.android\.tools\.build:gradle:([^'""]+)['""]");

    private static readonly CategoryLogger logger =
        new CategoryLogger("FirestoreErrorProneAnnotationsExcluder");

    // Groovy DSL block appended to the root build.gradle.
    private static readonly string GroovyBlock = String.Join("\n",
      "",
      "// " + OptOutTag + ": Added by the Firebase Unity SDK.",
      "// error_prone_annotations and j2objc-annotations (pulled in by Firestore)",
      "// only hold annotations that are not needed at runtime, and their newer",
      "// versions cause the R8 bundled with this Android Gradle Plugin version to",
      "// crash during debug minification. To prevent this block from being added,",
      "// include \"" + OptOutTag + "\" in a comment in your base",
      "// Gradle template.",
      "allprojects {",
      "    configurations.all {",
      "        exclude group: 'com.google.errorprone', module: 'error_prone_annotations'",
      "        exclude group: 'com.google.j2objc', module: 'j2objc-annotations'",
      "    }",
      "}",
      "");

    /// <summary>
    /// Order in which this callback is invoked relative to other
    /// IPostGenerateGradleAndroidProject callbacks.
    /// </summary>
    public int callbackOrder { get { return 0; } }

    /// <summary>
    /// Called by Unity after the Android Gradle project has been generated.
    /// </summary>
    /// <param name="path">Path to the unityLibrary module of the generated
    /// Gradle project.</param>
    public void OnPostGenerateGradleAndroidProject(string path) {
      try {
        if (!IsFirestorePresent(path)) {
          logger.LogDebug("Firestore not found in the project, skipping.");
          return;
        }

        var rootDir = FindGradleRootDirectory(path);
        if (rootDir == null) {
          logger.LogWarn("Unable to locate the root of the generated Gradle project from '{0}'. " +
                         "annotation libraries will not be excluded, which may cause R8 " +
                         "to fail during minification.", path);
          return;
        }

        string buildFile = Path.Combine(rootDir, "build.gradle");
        if (!File.Exists(buildFile)) {
          logger.LogWarn("No root build.gradle found in '{0}'. annotation libraries will " +
                         "not be excluded, which may cause R8 to fail during minification.",
                         rootDir);
          return;
        }

        string contents = File.ReadAllText(buildFile);
        if (contents.Contains(OptOutTag)) {
          logger.LogDebug("'{0}' already contains '{1}', skipping.", buildFile, OptOutTag);
          return;
        }

        // Prefer the version declared in the generated project, as that is what
        // will actually be used, and fall back to the version EDM4U detected.
        string agpVersion = ExtractAgpVersion(contents);
        if (String.IsNullOrEmpty(agpVersion)) {
          agpVersion = GooglePlayServices.PlayServicesResolver.AndroidGradlePluginVersion;
        }
        if (!IsAffectedAgpVersion(agpVersion)) {
          logger.LogDebug("Android Gradle Plugin {0} is not affected, skipping.", agpVersion);
          return;
        }

        logger.LogDebug("Excluding annotation libraries in '{0}' (Android Gradle Plugin {1}).",
                        buildFile, String.IsNullOrEmpty(agpVersion) ? "unknown" : agpVersion);
        File.AppendAllText(buildFile, GroovyBlock);
      } catch (Exception e) {
        logger.LogWarn("Failed to exclude annotation libraries: {0}", e);
      }
    }

    // Returns the Android Gradle Plugin version declared in the given
    // build.gradle contents, or null if it is not found.
    internal static string ExtractAgpVersion(string buildGradleContents) {
      if (String.IsNullOrEmpty(buildGradleContents)) return null;
      foreach (var regex in new [] { AgpVersionRegex, AgpVersionLegacyRegex }) {
        var match = regex.Match(buildGradleContents);
        if (match.Success) return match.Groups[1].Value;
      }
      return null;
    }

    // Returns true if the given Android Gradle Plugin version is older than the
    // first version that is not affected. An unknown version is treated as
    // affected, since the exclusion is harmless and the failure breaks the build.
    internal static bool IsAffectedAgpVersion(string agpVersion) {
      if (String.IsNullOrEmpty(agpVersion)) return true;
      // VersionComparer sorts in descending order, so a positive result means
      // agpVersion is older than FirstUnaffectedAgpVersion.
      return new Google.JarResolver.Dependency.VersionComparer().Compare(
          agpVersion, FirstUnaffectedAgpVersion) > 0;
    }

    // Returns true if Firestore is part of the build, either because the
    // Firestore C# assembly is loaded, or because the generated Gradle project
    // references the Firestore Android library.
    private static bool IsFirestorePresent(string unityLibraryPath) {
      bool assemblyLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(
          a => a.GetName().Name == FirestoreAssemblyName);
      if (assemblyLoaded) return true;

      // EDM4U either patches the dependency into the Gradle build file...
      string libraryBuildFile = Path.Combine(unityLibraryPath, "build.gradle");
      if (File.Exists(libraryBuildFile) &&
          File.ReadAllText(libraryBuildFile).Contains(FirestoreAndroidArtifact)) {
        return true;
      }
      // ...or copies the resolved AARs into the libs folder.
      string libsDir = Path.Combine(unityLibraryPath, "libs");
      if (Directory.Exists(libsDir) &&
          Directory.GetFiles(libsDir).Any(
              f => Path.GetFileName(f).Contains(FirestoreAndroidArtifact))) {
        return true;
      }
      return false;
    }

    // Unity passes the path to the unityLibrary module. The root project is the
    // directory containing settings.gradle, normally the parent directory.
    private static string FindGradleRootDirectory(string unityLibraryPath) {
      var dir = new DirectoryInfo(unityLibraryPath);
      for (int i = 0; i < 2 && dir != null; ++i, dir = dir.Parent) {
        if (File.Exists(Path.Combine(dir.FullName, "settings.gradle"))) {
          return dir.FullName;
        }
      }
      return null;
    }
  }
}
