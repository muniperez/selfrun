// SPDX-License-Identifier: MPL-2.0
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Selfrun.Cli.Seed;

internal static partial class SeedLocalSource
{
    internal const string Trust = "operator-pinned-local-source";
    private const string SourceResource = "Selfrun.Cli.Seed.source.tar";
    internal static string? EmbeddedTag => typeof(SeedLocalSource).Assembly.GetManifestResourceInfo(SourceResource) is not null
        && SeedRelease.CliSourceRevision is { Length: 40 } revision ? "server-v0.0.1-local." + revision : null;

    internal static string PrepareEmbedded(string archive, string tag, bool allowCreate)
    {
        var revision = SeedRelease.CliSourceRevision;
        SeedGuard.Require(tag == EmbeddedTag, "This executable does not carry the selected committed source. Resume with the original executable.");
        var exists = File.Exists(archive);
        SeedGuard.Require(exists || allowCreate,
            "Original source archive is missing. Restore the protected archive; never substitute different bytes.");
        using var sha256 = SHA256.Create();
        var pending = exists ? null : archive + ".pending-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = pending is null ? Stream.Null : SeedFiles.Create(pending))
            using (var hashed = new CryptoStream(output, sha256, CryptoStreamMode.Write, leaveOpen: true))
            {
                WriteEmbeddedArchive(hashed, tag, revision);
                hashed.FlushFinalBlock();
                if (output is FileStream file) file.Flush(true);
            }
            if (pending is not null)
                SeedJournal.PublishDurably(pending, archive, overwrite: false);
        }
        finally { if (pending is not null) File.Delete(pending); }
        SeedFiles.Check(archive);
        using var input = File.OpenRead(archive);
        var digest = SHA256.HashData(input);
        SeedGuard.Require(digest.AsSpan().SequenceEqual(sha256.Hash!),
            "Source archive does not match this executable's embedded TEST source. Preserve existing state and restore the matching archive.");
        return Convert.ToHexStringLower(digest);
    }

    private static void WriteEmbeddedArchive(Stream output, string tag, string? revision)
    {
        using var source = typeof(SeedLocalSource).Assembly.GetManifestResourceStream(SourceResource)!;
        WriteSourceArchive(source, output, tag, revision);
    }

    private static void WriteSourceArchive(Stream source, Stream output, string tag, string? revision)
    {
        using var reader = new TarReader(source);
        using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);
        // git archive records the selected commit in its global PAX header.
        var header = reader.GetNextEntry() as PaxGlobalExtendedAttributesTarEntry;
        SeedGuard.Require(header?.GlobalExtendedAttributes.GetValueOrDefault("comment") == revision,
            "Embedded source revision differs from this executable.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long expanded = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name.TrimEnd('/');
            expanded += entry.Length;
            SeedGuard.Require(SeedRelease.SafeMember(name) && seen.Add(name)
                && !name.Split('/').Any(x => x is ".git" or ".local")
                && entry.EntryType is TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && entry.Length is >= 0 and <= 64 * 1024 * 1024 && expanded <= 512L * 1024 * 1024
                && seen.Count <= 20000, "Unsafe or oversized committed source archive.");
            if (entry.DataStream is { CanSeek: false } input)
            {
                using var bufferedEntry = new MemoryStream((int)entry.Length);
                input.CopyTo(bufferedEntry);
                bufferedEntry.Position = 0;
                entry.DataStream = bufferedEntry;
                writer.WriteEntry(entry);
            }
            else writer.WriteEntry(entry);
        }
        var descriptor = new
        {
            schemaVersion = 1, kind = Trust, sourceRevision = revision, serverVersion = tag[8..],
            cliCompatibility = new { protocolVersion = 1, minimumVersion = (string?)null,
                maximumExclusiveVersion = (string?)null, sourceRevisions = new[] { revision } }
        };
        using var data = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(descriptor));
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "selfrun-local-source.json")
        {
            DataStream = data, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            ModificationTime = DateTimeOffset.UnixEpoch
        });
    }

    internal static SeedVerifiedRelease Verify(string archive, string expectedDigest, string? tag, string directory, bool upgrade = false)
    {
        SeedFiles.Check(archive);
        SeedGuard.Require(Regex.IsMatch(expectedDigest, "^[0-9a-f]{64}$")
            && new FileInfo(archive).Length is > 0 and <= 256 * 1024 * 1024,
            "Local source requires an explicit SHA256 and a bounded protected archive.");
        SeedFiles.Directory(directory);
        var copy = Path.Combine(directory, "source.tar.gz");
        using (var input = File.OpenRead(archive))
        using (var output = SeedFiles.Create(copy)) input.CopyTo(output);
        using (var input = File.OpenRead(copy))
            SeedGuard.Require(Convert.ToHexStringLower(SHA256.HashData(input)) == expectedDigest,
                "Local source archive differs from the operator-approved SHA256.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        byte[]? descriptor = null, runner = null, upgradeRunner = null, upgradeManifest = null;
        long expanded = 0;
        using var file = File.OpenRead(copy);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) is not null)
        {
            var name = entry.Name.TrimEnd('/');
            expanded += entry.Length;
            SeedGuard.Require(SeedRelease.SafeMember(name) && seen.Add(name)
                && !name.Split('/').Any(x => x is ".git" or ".local")
                && entry.EntryType is TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && entry.Length is >= 0 and <= 64 * 1024 * 1024 && expanded <= 512L * 1024 * 1024
                && seen.Count <= 20000, "Unsafe or oversized local source archive.");
            if (name is not ("selfrun-local-source.json" or "scripts/self-hosting/local_source.py"
                or "scripts/self-hosting/instance_upgrade.py" or "packaging/server/upgrade.json")) continue;
            SeedGuard.Require(entry.EntryType != TarEntryType.Directory && entry.Length <= 1048576,
                "Invalid local source descriptor/runner.");
            using var bytes = new MemoryStream();
            entry.DataStream!.CopyTo(bytes);
            if (name == "selfrun-local-source.json") descriptor = bytes.ToArray();
            else if (name == "scripts/self-hosting/local_source.py") runner = bytes.ToArray();
            else if (name == "scripts/self-hosting/instance_upgrade.py") upgradeRunner = bytes.ToArray();
            else upgradeManifest = bytes.ToArray();
        }
        SeedGuard.Require(descriptor is not null && runner is not null
            && new[] { "modules/api/Dockerfile", "modules/dashboard/Dockerfile", "modules/worker/Dockerfile",
                "packaging/server/bundle/server_install.py", "packaging/server/release.json" }.All(seen.Contains),
            "Incomplete local source archive.");
        using var metadata = SeedPortable.ReadDocument(System.Text.Encoding.UTF8.GetString(descriptor));
        var root = metadata.RootElement;
        SeedGuard.Require(root.EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(
            ["schemaVersion", "kind", "sourceRevision", "serverVersion", "cliCompatibility"])
            && root.GetProperty("schemaVersion").GetInt32() == 1
            && root.GetProperty("kind").GetString() == Trust
            && (tag is null || "server-v" + root.GetProperty("serverVersion").GetString() == tag)
            && Regex.IsMatch(root.GetProperty("serverVersion").GetString() ?? "", @"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?\z")
            && Regex.IsMatch(root.GetProperty("sourceRevision").GetString() ?? "", "^[0-9a-f]{40}$"),
            "Local source identity/version differs from the selected deployment.");
        if (upgrade)
            SeedGuard.Require(root.GetProperty("cliCompatibility").GetProperty("protocolVersion").GetInt32() == 1,
                "Unsupported upgrade CLI protocol. Update the CLI before retrying.");
        else
            SeedRelease.RequireCompatible(root.GetProperty("cliCompatibility"));
        if (upgrade)
        {
            SeedGuard.Require(upgradeRunner is { Length: > 0 } && upgradeManifest is { Length: > 0 },
                "The source archive does not carry an instance upgrade runner and manifest.");
            using var manifest = SeedPortable.ReadDocument(System.Text.Encoding.UTF8.GetString(upgradeManifest));
            SeedGuard.Require(manifest.RootElement.GetProperty("schemaVersion").GetInt32() == 1
                && manifest.RootElement.GetProperty("protocolVersions").EnumerateArray().Any(x => x.GetInt32() == 1),
                "Unsupported upgrade manifest protocol. Update the CLI before retrying.");
            SeedFiles.WriteNew(Path.Combine(directory, "instance-upgrade.py"), upgradeRunner);
            SeedFiles.WriteNew(Path.Combine(directory, "selfrun-local-source.json"), descriptor);
        }
        SeedFiles.WriteNew(Path.Combine(directory, "local-source.py"), runner);
        return new(expectedDigest, root.GetProperty("sourceRevision").GetString()!);
    }
}
