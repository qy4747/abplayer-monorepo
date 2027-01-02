using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEngine;

namespace ABPlayer.Editor
{
    internal static class ABPlayerVulkanSurfaceBuild
    {
        internal const string AssetPath = "Assets/Plugins/Android/libvulkansurface.so";

        internal static void Compile()
        {
            string project = Path.GetDirectoryName(Application.dataPath);
            string source = Path.Combine(project, "Tools/VulkanSurface");
            string generated = Path.Combine(project, "Library/ABPlayerVulkanSurface");
            Directory.CreateDirectory(generated);
            string output = Path.Combine(generated, "libvulkansurface.so");
            string prebuilt = Path.Combine(AndroidExternalToolsSettings.ndkRootPath, "toolchains/llvm/prebuilt");
            string compiler = Directory.GetDirectories(prebuilt).Select(p => Path.Combine(p, "bin",
                Application.platform == RuntimePlatform.WindowsEditor ? "clang++.exe" : "clang++")).Single(File.Exists);
            string room = "";
#if ABPLAYER_PICO
            string headers = Environment.GetEnvironmentVariable("PICO_OPENXR_INCLUDE");
            if (string.IsNullOrEmpty(headers) || !File.Exists(Path.Combine(headers,"openxr/openxr.h")))
                throw new BuildFailedException("PICO_OPENXR_INCLUDE must contain openxr/openxr.h");
            room = $"PicoRoom.cpp -I\"{headers}\"";
#if ABPLAYER_FIELD_DEBUG
            room += " -DABPLAYER_FIELD_DEBUG=1";
#endif
#endif
            Run(compiler, source, $"@arm64.rsp {room} -I\"{Path.Combine(EditorApplication.applicationContentsPath, "PluginAPI")}\" -o \"{output}\"");
            // Apply the same ELF normalization that the Android Gradle plugin uses.
            string strip = Path.Combine(Path.GetDirectoryName(compiler), "llvm-strip" + Path.GetExtension(compiler));
            Run(strip, source, $"--strip-unneeded \"{output}\"");
            string asset = Path.Combine(project, AssetPath);
            bool binaryChanged = CopyIfDifferent(output, asset);
            bool metadataChanged = CopyIfDifferent(Path.Combine(source, "PluginImporter.meta.in"), asset + ".meta");
            if (binaryChanged || metadataChanged || AssetImporter.GetAtPath(AssetPath) == null)
                AssetDatabase.ImportAsset(AssetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var importer = AssetImporter.GetAtPath(AssetPath) as PluginImporter;
            if (!importer || !importer.isPreloaded || !importer.GetCompatibleWithPlatform(BuildTarget.Android) ||
                importer.GetPlatformData(BuildTarget.Android, "CPU") != "ARM64")
                throw new BuildFailedException("The generated Vulkan surface must be preloaded for Android ARM64.");
            UnityEngine.Debug.Log("[ABPlayerVulkan] Compiled ARM64 bridge from " + source);
        }

#if ABPLAYER_PICO
        internal static string CompilePicoInteractionStub()
        {
            string project = Path.GetDirectoryName(Application.dataPath);
            string source = Path.Combine(project, "Tools/VulkanSurface");
            string generated = Path.Combine(project, "Library/ABPlayerVulkanSurface");
            Directory.CreateDirectory(generated);
            string output = Path.Combine(generated, "libInteractionSdk.so");
            string prebuilt = Path.Combine(AndroidExternalToolsSettings.ndkRootPath, "toolchains/llvm/prebuilt");
            string compiler = Directory.GetDirectories(prebuilt).Select(p => Path.Combine(p, "bin",
                Application.platform == RuntimePlatform.WindowsEditor ? "clang.exe" : "clang")).Single(File.Exists);
            Run(compiler, source,
                "--target=aarch64-linux-android29 -O2 -fPIC -fvisibility=hidden -Wall -Wextra -Werror -shared " +
                "PicoInteractionStub.c -Wl,--no-undefined,--build-id=sha1,-z,max-page-size=16384,-soname,libInteractionSdk.so,-s " +
                $"-o \"{output}\"");
            string strip = Path.Combine(Path.GetDirectoryName(compiler), "llvm-strip" + Path.GetExtension(compiler));
            Run(strip, source, $"--strip-unneeded \"{output}\"");
            UnityEngine.Debug.Log("[ABPlayerPICO] Compiled no-telemetry ARM64 libInteractionSdk.so stub");
            return output;
        }
#endif

        static void Run(string tool, string directory, string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo {
                FileName = tool, WorkingDirectory = directory, Arguments = arguments,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            });
            string diagnostics = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new BuildFailedException(Path.GetFileName(tool) + " failed\n" + diagnostics);
        }

        static bool CopyIfDifferent(string source, string destination)
        {
            byte[] bytes = File.ReadAllBytes(source);
            if (File.Exists(destination) && File.ReadAllBytes(destination).SequenceEqual(bytes)) return false;
            File.WriteAllBytes(destination, bytes);
            return true;
        }
    }
}
