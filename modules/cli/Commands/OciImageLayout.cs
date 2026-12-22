// SPDX-License-Identifier: MPL-2.0

using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using Selfrun.Common.Contracts;

namespace Selfrun.Cli.Commands;

internal sealed record OciImageLayout(
    byte[] Manifest,
    byte[] Config,
    string ManifestDigest,
    IReadOnlyList<ImageRelayBlobDescriptor> Layers,
    IReadOnlyDictionary<string, string> LayerPaths)
{
    public static async Task ExtractAsync(string archivePath, string destination, CancellationToken ct)
    {
        try { await ExtractCoreAsync(archivePath, destination, ct); }
        catch (CliCommandException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an invalid OCI image layout.");
        }
    }

    private static async Task ExtractCoreAsync(string archivePath, string destination, CancellationToken ct)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        await using var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new TarReader(archive);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.Name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) { name = name[2..]; }
            name = name.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(name) && entry.EntryType == TarEntryType.Directory) { continue; }
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("/", StringComparison.Ordinal) ||
                name.Split('/').Any(part => part is "" or "." or ".."))
            {
                throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an invalid OCI image layout.");
            }

            var path = Path.GetFullPath(Path.Combine(destination, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.Ordinal))
            {
                throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an invalid OCI image layout.");
            }

            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile))
            {
                throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an unsupported entry in the OCI image layout.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (entry.DataStream is not null) { await entry.DataStream.CopyToAsync(output, ct); }
        }
    }

    public static async Task<OciImageLayout> ReadAsync(string directory, string targetPlatform, CancellationToken ct)
    {
        try { return await ReadCoreAsync(directory, targetPlatform, ct); }
        catch (CliCommandException) { throw; }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an invalid OCI image layout.");
        }
    }

    private static async Task<OciImageLayout> ReadCoreAsync(string directory, string targetPlatform, CancellationToken ct)
    {
        var indexPath = Path.Combine(directory, "index.json");
        var manifestDescriptor = SelectManifest(await File.ReadAllBytesAsync(indexPath, ct), targetPlatform);
        var manifest = await ReadVerifiedDescriptorAsync(directory, manifestDescriptor, ct);
        var manifestDigest = Digest(manifest);
        using var manifestJson = JsonDocument.Parse(manifest);
        var root = manifestJson.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 2)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an unsupported OCI image manifest.");
        }

        var configDescriptor = ReadDescriptor(root.GetProperty("config"));
        var config = await ReadVerifiedDescriptorAsync(directory, configDescriptor, ct);
        var layers = new List<ImageRelayBlobDescriptor>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var layerElement in root.GetProperty("layers").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var descriptor = ReadDescriptor(layerElement);
            var path = BlobPath(directory, descriptor.Digest);
            await VerifyFileAsync(path, descriptor.Digest, descriptor.SizeBytes, ct);
            if (!paths.ContainsKey(descriptor.Digest))
            {
                layers.Add(new ImageRelayBlobDescriptor(descriptor.Digest, descriptor.SizeBytes, descriptor.MediaType));
                paths.Add(descriptor.Digest, path);
            }
        }

        return new OciImageLayout(manifest, config, manifestDigest, layers, paths);
    }

    private static Descriptor ReadDescriptor(JsonElement value)
    {
        var digest = value.GetProperty("digest").GetString() ?? "";
        var mediaType = value.GetProperty("mediaType").GetString() ?? "";
        var size = value.GetProperty("size").GetInt64();
        if (!IsSha256Digest(digest) || string.IsNullOrWhiteSpace(mediaType) || size < 0)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an invalid OCI image descriptor.");
        }
        return new Descriptor(digest, size, mediaType);
    }

    private static Descriptor SelectManifest(byte[] indexBytes, string targetPlatform)
    {
        using var index = JsonDocument.Parse(indexBytes);
        var descriptors = index.RootElement.GetProperty("manifests").EnumerateArray().ToArray();
        if (descriptors.Length == 0)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an OCI layout without an image manifest.");
        }

        var platformParts = targetPlatform.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool MatchesPlatform(JsonElement descriptor)
        {
            if (!descriptor.TryGetProperty("platform", out var platform) || platformParts.Length < 2) { return false; }
            var os = platform.TryGetProperty("os", out var osNode) ? osNode.GetString() : null;
            var architecture = platform.TryGetProperty("architecture", out var architectureNode) ? architectureNode.GetString() : null;
            var variant = platform.TryGetProperty("variant", out var variantNode) ? variantNode.GetString() : null;
            return os == platformParts[0] && architecture == platformParts[1] &&
                (platformParts.Length < 3 || variant == platformParts[2]);
        }

        var matching = descriptors.Where(MatchesPlatform).ToArray();

        var selected = matching.Length == 1 ? matching[0] :
            descriptors.Length == 1 && !descriptors[0].TryGetProperty("platform", out _) ? descriptors[0] :
            (JsonElement?)null;
        if (selected is null)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an ambiguous OCI image layout for the target platform.");
        }
        return ReadDescriptor(selected.Value);
    }

    private static async Task<byte[]> ReadVerifiedDescriptorAsync(string directory, Descriptor descriptor, CancellationToken ct)
    {
        var path = BlobPath(directory, descriptor.Digest);
        await VerifyFileAsync(path, descriptor.Digest, descriptor.SizeBytes, ct);
        return await File.ReadAllBytesAsync(path, ct);
    }

    private static async Task VerifyFileAsync(string path, string expectedDigest, long expectedSize, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an incomplete OCI image layout.");
        }
        var info = new FileInfo(path);
        if (info.Length != expectedSize)
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an OCI blob with an unexpected size.");
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct);
        var actualDigest = "sha256:" + Convert.ToHexStringLower(hash);
        if (!string.Equals(actualDigest, expectedDigest, StringComparison.Ordinal))
        {
            throw new CliCommandException(CliExitCodes.ValidationError, "Docker produced an OCI blob with an invalid digest.");
        }
    }

    private static string BlobPath(string directory, string digest) =>
        Path.Combine(directory, "blobs", "sha256", digest["sha256:".Length..]);

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool IsSha256Digest(string digest) =>
        digest.Length == 71 && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
        digest.AsSpan(7).ToArray().All(Uri.IsHexDigit);

    private sealed record Descriptor(string Digest, long SizeBytes, string MediaType);
}
