using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace ABPlayer.SceneKit
{
    // ABPSC001 | uint32 LE length | 32-byte SHA-256(JSON) | UTF-8 JSON | UnityFS.
    // The manifest's size and hash always describe only the original UnityFS data.
    public static class ScenePackage
    {
        public const int Version = 1;
        public const int MaxManifestBytes = 8192;
        const string Magic = "ABPSC001";
        const string UnityHeader = "UnityFS\0";
        static readonly UTF8Encoding Utf8 = new(false, true);

        public static bool HasChineseTitle(string name) =>
            !string.IsNullOrWhiteSpace(name) &&
            System.Text.RegularExpressions.Regex.IsMatch(name, @"[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]");

        static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        public static string Digest(string path, long offset = 0)
        {
            using var stream = File.OpenRead(path);
            stream.Position = offset;
            using var hash = SHA256.Create();
            return Hex(hash.ComputeHash(stream));
        }

        // Only read the bounded header during discovery. A raw UnityFS bundle
        // requires a separate legacy manifest. Never downgrade a corrupt header.
        public static SceneManifest ReadHeader(string path, string expectedId = null)
        {
            using var input = File.OpenRead(path);
            using var reader = new BinaryReader(input);
            string magic = Encoding.ASCII.GetString(reader.ReadBytes(8));
            if (magic == UnityHeader) return null;
            if (magic != Magic) throw new InvalidDataException("Unknown scene package format");
            int length = reader.ReadInt32();
            if (length < 1 || length > MaxManifestBytes || input.Length < 44L + length + 8)
                throw new InvalidDataException("Invalid scene manifest length");
            var expected = reader.ReadBytes(32);
            var raw = reader.ReadBytes(length);
            using var hash = SHA256.Create();
            string signature = Hex(hash.ComputeHash(raw));
            if (raw.Length != length || signature != Hex(expected))
                throw new InvalidDataException("Damaged scene manifest");
            long offset = input.Position;
            if (Encoding.ASCII.GetString(reader.ReadBytes(8)) != UnityHeader)
                throw new InvalidDataException("Missing UnityFS scene payload");
            var spec = JsonUtility.FromJson<SceneManifest>(Utf8.GetString(raw));
            if (spec == null) throw new InvalidDataException("Invalid scene manifest");
            spec.Validate(expectedId ?? spec.id);
            if (input.Length - offset != spec.bytes) throw new InvalidDataException("Wrong scene payload length");
            spec.bundleOffset = offset;
            spec.bundleFile = Path.GetFileName(path);
            spec.manifestDigest = signature;
            return spec;
        }

#if UNITY_EDITOR
        public static void Write(string file, string bundlePath, SceneManifest spec)
        {
            using var input = File.OpenRead(bundlePath);
            using var hash = SHA256.Create();
            spec.bytes = input.Length;
            spec.sha256 = Hex(hash.ComputeHash(input));
            spec.Validate(spec.id);
            input.Position = 0;
            var raw = Utf8.GetBytes(JsonUtility.ToJson(spec));
            if (raw.Length > MaxManifestBytes) throw new InvalidDataException("Scene manifest is too large");
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new BinaryWriter(output);
            writer.Write(Encoding.ASCII.GetBytes(Magic));
            writer.Write(raw.Length);
            writer.Write(hash.ComputeHash(raw));
            writer.Write(raw);
            input.CopyTo(output);
        }
#endif
    }
}
