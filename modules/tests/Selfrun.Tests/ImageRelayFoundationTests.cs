using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Selfrun.Common.Contracts;
using Selfrun.Common.Models;
using Selfrun.Common.Registry;
using Selfrun.Common.Validation;

namespace Selfrun.Tests;

public sealed class ImageRelayFoundationTests
{
    [Fact]
    public void Registry_signing_paths_follow_the_artifact_root_unless_configured()
    {
        RegistryOptions Bind(Dictionary<string, string?> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var options = new RegistryOptions();
            configuration.GetSection("Registry").Bind(options.UseArtifactRoot(configuration["DeploymentArtifacts:RootPath"]));
            return options;
        }

        var derived = Bind(new() { ["DeploymentArtifacts:RootPath"] = "/var/lib/minicloud/artifacts/" });
        Assert.Equal("/var/lib/minicloud/artifacts/registry-auth/cert.pem", derived.CertificatePath);
        Assert.Equal("/var/lib/minicloud/artifacts/registry-auth/key.pem", derived.KeyPath);
        Assert.Equal("/var/lib/minicloud/artifacts/registry", derived.StoragePath);

        var explicitPaths = Bind(new()
        {
            ["DeploymentArtifacts:RootPath"] = "/var/lib/minicloud/artifacts",
            ["Registry:CertificatePath"] = "/run/secrets/registry-signing.crt",
            ["Registry:KeyPath"] = "/run/secrets/registry-signing.key"
        });
        Assert.Equal("/run/secrets/registry-signing.crt", explicitPaths.CertificatePath);
        Assert.Equal("/run/secrets/registry-signing.key", explicitPaths.KeyPath);
        Assert.Equal("/var/lib/selfrun/artifacts/registry-auth/key.pem", Bind([]).KeyPath);
    }

    [Fact]
    public void Registry_signing_check_requires_a_readable_certificate_and_key()
    {
        var directory = Directory.CreateTempSubdirectory("selfrun-registry-auth-");
        try
        {
            var options = new RegistryOptions().UseArtifactRoot(directory.FullName);
            Assert.False(RegistryTokens.CanSign(options));

            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=selfrun-registry", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            Directory.CreateDirectory(Path.GetDirectoryName(options.CertificatePath)!);
            File.WriteAllText(options.CertificatePath, cert.ExportCertificatePem());
            Assert.False(RegistryTokens.CanSign(options));

            File.WriteAllText(options.KeyPath, key.ExportPkcs8PrivateKeyPem());
            Assert.True(RegistryTokens.CanSign(options));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Publication_transport_defaults_to_direct_and_rejects_unknown_values()
    {
        var target = new ImageBuildTarget(new string('a', 64), "linux/amd64");
        var request = new CreateImagePublicationRequest(
            "api",
            new string('b', 64),
            target,
            Guid.NewGuid().ToString("D")
        );

        Assert.Equal(ImagePublicationTransports.Direct, request.Transport);
        Assert.True(ImagePublicationValidation.Validate(request).IsValid);
        Assert.False(
            ImagePublicationValidation.Validate(request with { Transport = "unknown" }).IsValid
        );
        Assert.True(ImagePublicationTransports.IsSupported(ImagePublicationTransports.Relay));
    }

    [Fact]
    public void Importing_status_is_exposed_as_a_contract_string()
    {
        var response = ImagePublicationService.Response(
            new ImagePublication
            {
                Id = "img_test",
                AppId = "app_test",
                ServiceName = "api",
                Status = ImagePublicationStatus.Importing,
                Repository = "org/org_test/app/app_test/service/api",
                CandidateTag = "img_test",
                TargetVersion = new string('a', 64),
                Platform = "linux/amd64",
                InputSha256 = new string('b', 64),
                Transport = ImagePublicationTransports.Relay,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            }
        );

        Assert.Equal("importing", response.Status);
        Assert.Equal(ImagePublicationTransports.Relay, response.Transport);
    }

    [Fact]
    public void Relay_url_contracts_redact_presigned_urls_from_string_output()
    {
        const string signedUrl =
            "https://storage.example.test/object?X-Amz-Signature=synthetic-secret";
        var plan = new ImageRelayPlanResponse(
            "sha256:test",
            10,
            5,
            DateTimeOffset.UtcNow,
            [
                new ImageRelayBlobPlan(
                    "sha256:test",
                    10,
                    false,
                    signedUrl,
                    null,
                    [new ImageRelayPartUrl(1, 10, signedUrl)]
                ),
            ]
        );

        Assert.DoesNotContain("synthetic-secret", plan.ToString());
        Assert.DoesNotContain("synthetic-secret", plan.Blobs[0].ToString());
        Assert.DoesNotContain("synthetic-secret", plan.Blobs[0].Parts[0].ToString());
    }

    [Fact]
    public void Image_build_target_response_adds_transports_without_changing_flat_target_fields()
    {
        var response = new ImageBuildTargetResponse(
            new string('a', 64),
            "linux/amd64",
            [ImagePublicationTransports.Direct, ImagePublicationTransports.Relay]
        );
        var json = System.Text.Json.JsonSerializer.Serialize(
            response,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        );
        var legacy = System.Text.Json.JsonSerializer.Deserialize<ImageBuildTarget>(
            json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        );

        Assert.Equal(response.Version, legacy!.Version);
        Assert.Equal(response.Platform, legacy.Platform);
    }

    [Fact]
    public void Relay_options_require_https_unless_loopback_override_is_enabled()
    {
        var options = ValidRelayOptions("http://storage.example.test");
        options.Relay.AllowInsecureLoopback = true;

        var failures = new RegistryOptionsValidator().Validate(null, options).Failures ?? [];

        Assert.Contains(failures, failure => failure.Contains("HTTPS", StringComparison.Ordinal));
    }

    [Fact]
    public void Relay_cannot_be_enabled_when_registry_is_disabled()
    {
        var options = ValidRelayOptions("https://storage.example.test");
        options.Enabled = false;

        var failures = new RegistryOptionsValidator().Validate(null, options).Failures ?? [];

        Assert.Contains(
            failures,
            failure => failure.Contains("Registry:Enabled", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void Relay_options_allow_explicit_http_loopback_test_override()
    {
        var options = ValidRelayOptions("http://127.0.0.1:9000");
        options.Relay.AllowInsecureLoopback = true;

        var result = new RegistryOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" ", result.Failures ?? []));
    }

    [Fact]
    public void Relay_options_bind_compose_environment_property_names()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Registry:Relay:Enabled"] = "true",
                    ["Registry:Relay:AllowInsecureLoopback"] = "true",
                    ["Registry:Relay:Endpoint"] = "http://127.0.0.1:9000",
                    ["Registry:Relay:Region"] = "auto",
                    ["Registry:Relay:Bucket"] = "relay-bucket",
                    ["Registry:Relay:Prefix"] = "selfrun-relay/",
                    ["Registry:Relay:AccessKeyIdFile"] = "access-key",
                    ["Registry:Relay:SecretAccessKeyFile"] = "secret-key",
                    ["Registry:Relay:PartSizeBytes"] = "5242880",
                    ["Registry:Relay:UrlLifetime"] = "00:30:00",
                    ["Registry:Relay:ObjectMaxAge"] = "1.00:00:00",
                }
            )
            .Build();
        var options = new RegistryOptions();
        configuration.GetSection("Registry").Bind(options);

        Assert.True(options.Relay.Enabled);
        Assert.True(options.Relay.AllowInsecureLoopback);
        Assert.Equal("http://127.0.0.1:9000", options.Relay.Endpoint);
        Assert.Equal("auto", options.Relay.Region);
        Assert.Equal("relay-bucket", options.Relay.Bucket);
        Assert.Equal("selfrun-relay/", options.Relay.Prefix);
        Assert.Equal("access-key", options.Relay.AccessKeyIdFile);
        Assert.Equal("secret-key", options.Relay.SecretAccessKeyFile);
        Assert.Equal(5L * 1024 * 1024, options.Relay.PartSizeBytes);
        Assert.Equal(TimeSpan.FromMinutes(30), options.Relay.UrlLifetime);
        Assert.Equal(TimeSpan.FromHours(24), options.Relay.ObjectMaxAge);
    }

    [Theory]
    [InlineData(5L * 1024 * 1024 - 1, 1800)]
    [InlineData(5L * 1024 * 1024, 7201)]
    public void Relay_options_enforce_multipart_and_presign_limits(
        long partSize,
        int lifetimeSeconds
    )
    {
        var options = ValidRelayOptions("https://storage.example.test");
        options.Relay.PartSizeBytes = partSize;
        options.Relay.UrlLifetime = TimeSpan.FromSeconds(lifetimeSeconds);

        var failures = new RegistryOptionsValidator().Validate(null, options).Failures ?? [];

        Assert.NotEmpty(failures);
        Assert.Contains(
            failures,
            failure =>
                failure.Contains("PartSizeBytes", StringComparison.Ordinal)
                || failure.Contains("UrlLifetime", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void Presigned_urls_are_put_only_and_scoped_to_the_requested_key_or_part()
    {
        var client = Client();
        using var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );
        const string key = "org/org_test/app/app_test/img_test/sha256/abc";
        const string lifetime = "00:20:00";

        var putUrl = new Uri(
            storage.CreatePresignedPutUrl(
                key,
                "application/octet-stream",
                123,
                TimeSpan.Parse(lifetime)
            )
        );
        var putQuery = Query(putUrl);
        var getUrl = new Uri(
            client.GetPreSignedURL(
                new GetPreSignedUrlRequest
                {
                    BucketName = "relay-bucket",
                    Key = key,
                    Verb = HttpVerb.GET,
                    Expires = DateTime.UtcNow.AddMinutes(20),
                }
            )
        );
        var partUrl = new Uri(
            storage.CreatePresignedPartUrl(key, "upload-test", 3, 10, TimeSpan.FromMinutes(20))
        );

        Assert.Equal("/relay-bucket/" + key, putUrl.AbsolutePath);
        Assert.Contains("content-length", putQuery["X-Amz-SignedHeaders"]);
        Assert.NotEqual(putQuery["X-Amz-Signature"], Query(getUrl)["X-Amz-Signature"]);
        Assert.Equal("/relay-bucket/" + key, partUrl.AbsolutePath);
        Assert.Contains("partNumber=3", partUrl.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("uploadId=upload-test", partUrl.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("content-length", Query(partUrl)["X-Amz-SignedHeaders"]);
    }

    [Fact]
    public async Task Failed_canary_probe_returns_unavailable_instead_of_throwing()
    {
        const string privateDetail =
            "https://storage.example.test/object?X-Amz-Signature=synthetic-secret";
        var logger = new CapturingLogger<S3ImageRelayStorage>();
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            FailingS3Client(new AmazonS3Exception(privateDetail)),
            logger
        );

        var result = await storage.ProbeAsync(CancellationToken.None);

        Assert.False(result.Available);
        Assert.Equal("relay_probe_failed", result.FailureCode);
        Assert.Contains(logger.Entries, entry => entry.Contains("AmazonS3Exception"));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Contains(privateDetail, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task Canary_probe_can_use_a_store_that_rejects_chunked_puts()
    {
        var client = ProbeS3Client();
        using var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            (IAmazonS3)client
        );

        var result = await storage.ProbeAsync(CancellationToken.None);

        Assert.True(result.Available, result.FailureCode);
        Assert.Null(client.Canary);
    }

    [Fact]
    public async Task Canary_probe_logs_provider_and_cleanup_failures_without_sensitive_details()
    {
        const string privateDetail =
            "https://storage.example.test/object?X-Amz-Signature=synthetic-secret";
        var client = ProbeS3Client();
        client.GetFailure = new AmazonS3Exception(privateDetail);
        client.DeleteFailure = new AmazonS3Exception(privateDetail);
        var logger = new CapturingLogger<S3ImageRelayStorage>();
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            (IAmazonS3)client,
            logger
        );

        var result = await storage.ProbeAsync(CancellationToken.None);

        Assert.False(result.Available);
        Assert.Equal("relay_probe_failed", result.FailureCode);
        Assert.Contains(logger.Entries, entry => entry.Contains("probe failed"));
        Assert.Contains(logger.Entries, entry => entry.Contains("cleanup failed"));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Contains(privateDetail, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task Canary_probe_does_not_convert_unexpected_exceptions_to_unavailable()
    {
        var logger = new CapturingLogger<S3ImageRelayStorage>();
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            FailingS3Client(new InvalidOperationException("Unexpected programming error.")),
            logger
        );

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.ProbeAsync(CancellationToken.None)
        );

        Assert.Equal("Unexpected programming error.", error.Message);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Disabled_relay_probe_does_not_require_credentials_or_fail()
    {
        using var storage = new S3ImageRelayStorage(Options.Create(new RegistryOptions()));

        var result = await storage.ProbeAsync(CancellationToken.None);

        Assert.False(result.Available);
        Assert.Equal("relay_disabled", result.FailureCode);
    }

    [Fact]
    public async Task Object_content_length_uses_metadata_without_getting_object_bytes()
    {
        var client = MetadataS3Client();
        var proxy = (MetadataS3Proxy)client;
        proxy.ContentLength = 123;
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var contentLength = await storage.GetObjectContentLengthAsync(
            "selfrun-relay/org/app/image/blob",
            CancellationToken.None
        );

        Assert.Equal(123, contentLength);
        Assert.Equal("selfrun-relay/org/app/image/blob", proxy.RequestedKey);
        Assert.False(proxy.GetObjectCalled);
    }

    [Fact]
    public async Task Object_content_length_returns_null_only_for_not_found()
    {
        var client = MetadataS3Client();
        var proxy = (MetadataS3Proxy)client;
        proxy.MetadataFailure = new AmazonS3Exception("Missing")
        {
            StatusCode = HttpStatusCode.NotFound,
            ErrorCode = "NoSuchKey"
        };
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        Assert.Null(
            await storage.GetObjectContentLengthAsync(
                "selfrun-relay/org/app/image/missing",
                CancellationToken.None
            )
        );
    }

    [Fact]
    public async Task Object_content_length_propagates_unexpected_metadata_errors()
    {
        var client = MetadataS3Client();
        ((MetadataS3Proxy)client).MetadataFailure =
            new InvalidOperationException("Unexpected programming error.");
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.GetObjectContentLengthAsync(
                "selfrun-relay/org/app/image/blob",
                CancellationToken.None
            )
        );

        Assert.Equal("Unexpected programming error.", error.Message);
    }

    [Fact]
    public async Task Prefix_listing_reports_key_and_last_modified()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.Objects =
        [
            new Amazon.S3.Model.S3Object
            {
                Key = "selfrun-relay/org/app/image/sha256/blob",
                LastModified = DateTime.UtcNow.AddMinutes(-3),
            },
        ];
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var items = new List<ImageRelayListedObject>();
        await foreach (
            var item in storage.ListObjectsByPrefixAsync(
                "selfrun-relay/org/app/",
                CancellationToken.None
            )
        )
        {
            items.Add(item);
        }

        var listed = Assert.Single(items);
        Assert.Equal("selfrun-relay/org/app/image/sha256/blob", listed.Key);
        Assert.NotNull(listed.LastModified);
        Assert.True(listed.LastModified.Value < DateTimeOffset.UtcNow.AddMinutes(-2));
        Assert.Equal("selfrun-relay/org/app/", proxy.RequestedPrefix);
    }

    [Fact]
    public async Task Prefix_listing_treats_a_missing_object_collection_as_empty()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.ReturnNullObjects = true;
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var items = new List<ImageRelayListedObject>();
        await foreach (
            var item in storage.ListObjectsByPrefixAsync(
                "selfrun-relay/org/app/",
                CancellationToken.None
            )
        )
        {
            items.Add(item);
        }

        Assert.Empty(items);
    }

    [Fact]
    public async Task Prefix_cleanup_surfaces_per_object_delete_errors()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.Objects =
        [
            new Amazon.S3.Model.S3Object
            {
                Key = "selfrun-relay/org/app/image/sha256/blob",
                LastModified = DateTime.UtcNow,
            },
        ];
        proxy.DeleteErrors =
        [
            new Amazon.S3.Model.DeleteError { Key = proxy.Objects[0].Key, Code = "AccessDenied" },
        ];
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.DeleteObjectsByPrefixAsync("selfrun-relay/org/app/", CancellationToken.None)
        );

        Assert.Contains("failed to delete", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Prefix_cleanup_sets_a_checksum_for_object_deletes()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.Objects =
        [
            new Amazon.S3.Model.S3Object
            {
                Key = "selfrun-relay/org/app/image/sha256/blob",
                LastModified = DateTime.UtcNow,
            },
        ];
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        await storage.DeleteObjectsByPrefixAsync(
            "selfrun-relay/org/app/",
            CancellationToken.None
        );

        Assert.Equal(Amazon.S3.ChecksumAlgorithm.SHA256, proxy.DeleteObjectsChecksumAlgorithm);
    }

    [Fact]
    public async Task Prefix_cleanup_treats_missing_upload_and_delete_error_collections_as_empty()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.Objects =
        [
            new Amazon.S3.Model.S3Object
            {
                Key = "selfrun-relay/org/app/image/sha256/blob",
                LastModified = DateTime.UtcNow,
            },
        ];
        proxy.ReturnNullMultipartUploads = true;
        proxy.ReturnNullDeleteErrors = true;
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var aborted = await storage.AbortMultipartUploadsByPrefixAsync(
            "selfrun-relay/org/app/",
            DateTimeOffset.UtcNow,
            CancellationToken.None
        );
        await storage.DeleteObjectsByPrefixAsync(
            "selfrun-relay/org/app/",
            CancellationToken.None
        );

        Assert.Equal(0, aborted);
    }

    [Fact]
    public async Task Prefix_multipart_sweep_lists_and_aborts_only_uploads_before_cutoff()
    {
        var client = RecordingS3Client();
        var proxy = (RecordingS3Proxy)client;
        proxy.MultipartUploads =
        [
            new Amazon.S3.Model.MultipartUpload
            {
                Key = "selfrun-relay/org/app/old/sha256/blob",
                UploadId = "abandoned-upload",
                Initiated = DateTime.UtcNow.AddDays(-2),
            },
            new Amazon.S3.Model.MultipartUpload
            {
                Key = "selfrun-relay/org/app/new/sha256/blob",
                UploadId = "active-upload",
                Initiated = DateTime.UtcNow.AddHours(-1),
            },
        ];
        var storage = new S3ImageRelayStorage(
            ValidRelayOptions("https://storage.example.test"),
            client
        );

        var aborted = await storage.AbortMultipartUploadsByPrefixAsync(
            "selfrun-relay/org/app/",
            DateTimeOffset.UtcNow.AddDays(-1),
            CancellationToken.None
        );

        Assert.Equal(1, aborted);
        Assert.Equal("selfrun-relay/org/app/", proxy.RequestedPrefix);
        var onlyAborted = Assert.Single(proxy.AbortedUploads);
        Assert.Equal("selfrun-relay/org/app/old/sha256/blob", onlyAborted.Key);
        Assert.Equal("abandoned-upload", onlyAborted.UploadId);
    }

    [Fact]
    public void Publication_blob_key_uses_scoped_digest_path()
    {
        var key = ImageRelayObjectKeys.BlobKey(
            "selfrun-relay/",
            "org_test",
            "app_test",
            "img_test",
            "sha256:" + new string('a', 64)
        );

        Assert.Equal("selfrun-relay/org_test/app_test/img_test/sha256/" + new string('a', 64), key);
        Assert.Equal(
            "selfrun-relay/org_test/app_test/img_test/",
            ImageRelayObjectKeys.PublicationPrefix(
                "selfrun-relay/",
                "org_test",
                "app_test",
                "img_test"
            )
        );
    }

    private static RegistryOptions ValidRelayOptions(string endpoint) =>
        new()
        {
            Enabled = true,
            Relay = new RegistryRelayOptions
            {
                Enabled = true,
                Endpoint = endpoint,
                Region = "auto",
                Bucket = "relay-bucket",
                Prefix = "selfrun-relay/",
                AccessKeyIdFile = typeof(ImageRelayFoundationTests).Assembly.Location,
                SecretAccessKeyFile = typeof(ImageRelayFoundationTests).Assembly.Location,
            },
        };

    private static AmazonS3Client Client() =>
        new(
            new BasicAWSCredentials("test-access-key", "test-secret-key"),
            new AmazonS3Config
            {
                ServiceURL = "https://storage.example.test",
                AuthenticationRegion = "auto",
                ForcePathStyle = true,
            }
        );

    private static IAmazonS3 FailingS3Client(Exception? failure = null)
    {
        var client = System.Reflection.DispatchProxy.Create<IAmazonS3, FailingS3Proxy>();
        ((FailingS3Proxy)client).Failure =
            failure ?? new AmazonS3Exception("Synthetic test failure.");
        return client;
    }

    private static ProbeS3Proxy ProbeS3Client()
    {
        var client = System.Reflection.DispatchProxy.Create<IAmazonS3, ProbeS3Proxy>();
        return (ProbeS3Proxy)client;
    }

    private static IAmazonS3 RecordingS3Client() =>
        System.Reflection.DispatchProxy.Create<IAmazonS3, RecordingS3Proxy>();

    private static IAmazonS3 MetadataS3Client() =>
        System.Reflection.DispatchProxy.Create<IAmazonS3, MetadataS3Proxy>();

    private static Dictionary<string, string> Query(Uri uri) =>
        uri
            .Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : ""
            );

    public class FailingS3Proxy : System.Reflection.DispatchProxy
    {
        public Exception Failure { get; set; } = new AmazonS3Exception("Synthetic test failure.");

        protected override object? Invoke(
            System.Reflection.MethodInfo? targetMethod,
            object?[]? args
        ) => throw Failure;
    }

    public class ProbeS3Proxy : System.Reflection.DispatchProxy
    {
        public Exception? GetFailure { get; set; }
        public Exception? DeleteFailure { get; set; }
        public byte[]? Canary { get; private set; }

        protected override object? Invoke(
            System.Reflection.MethodInfo? targetMethod,
            object?[]? args
        )
        {
            switch (targetMethod?.Name)
            {
                case "PutObjectAsync":
                {
                    var request = (PutObjectRequest)args![0]!;
                    if (request.UseChunkEncoding)
                    {
                        throw new AmazonS3Exception("Chunked PUT is not implemented.");
                    }
                    using var bytes = new MemoryStream();
                    request.InputStream.CopyTo(bytes);
                    Canary = bytes.ToArray();
                    return Task.FromResult(new PutObjectResponse());
                }
                case "GetObjectAsync":
                    if (GetFailure is not null)
                    {
                        throw GetFailure;
                    }
                    return Task.FromResult(
                        new GetObjectResponse { ResponseStream = new MemoryStream(Canary!) }
                    );
                case "DeleteObjectAsync":
                    if (DeleteFailure is not null)
                    {
                        throw DeleteFailure;
                    }
                    Canary = null;
                    return Task.FromResult(new DeleteObjectResponse());
                case "Dispose":
                    return null;
                default:
                    throw new NotSupportedException(
                        $"Synthetic S3 operation not supported: {targetMethod?.Name}"
                    );
            }
        }
    }

    public class MetadataS3Proxy : System.Reflection.DispatchProxy
    {
        public long ContentLength { get; set; }
        public string? RequestedKey { get; private set; }
        public bool GetObjectCalled { get; private set; }
        public Exception? MetadataFailure { get; set; }

        protected override object? Invoke(
            System.Reflection.MethodInfo? targetMethod,
            object?[]? args
        )
        {
            switch (targetMethod?.Name)
            {
                case "GetObjectMetadataAsync":
                    RequestedKey = (string)args![1]!;
                    if (MetadataFailure is not null)
                    {
                        throw MetadataFailure;
                    }
                    return Task.FromResult(
                        new GetObjectMetadataResponse { ContentLength = ContentLength }
                    );
                case "GetObjectAsync":
                    GetObjectCalled = true;
                    throw new InvalidOperationException("Object bytes must not be downloaded.");
                case "Dispose":
                    return null;
                default:
                    throw new NotSupportedException(
                        $"Synthetic S3 operation not supported: {targetMethod?.Name}"
                    );
            }
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add(formatter(state, exception));
        }
    }

    public class RecordingS3Proxy : System.Reflection.DispatchProxy
    {
        public List<Amazon.S3.Model.S3Object> Objects { get; set; } = [];
        public List<Amazon.S3.Model.MultipartUpload> MultipartUploads { get; set; } = [];
        public List<Amazon.S3.Model.DeleteError> DeleteErrors { get; set; } = [];
        public List<Amazon.S3.Model.AbortMultipartUploadRequest> AbortedUploads { get; } = [];
        public bool ReturnNullObjects { get; set; }
        public bool ReturnNullMultipartUploads { get; set; }
        public bool ReturnNullDeleteErrors { get; set; }
        public string? RequestedPrefix { get; private set; }
        public Amazon.S3.ChecksumAlgorithm? DeleteObjectsChecksumAlgorithm { get; private set; }

        protected override object? Invoke(
            System.Reflection.MethodInfo? targetMethod,
            object?[]? args
        )
        {
            switch (targetMethod?.Name)
            {
                case "ListObjectsV2Async":
                    RequestedPrefix = ((Amazon.S3.Model.ListObjectsV2Request)args![0]!).Prefix;
                    return Task.FromResult(
                        new Amazon.S3.Model.ListObjectsV2Response
                        {
                            S3Objects = ReturnNullObjects ? null! : Objects,
                        }
                    );
                case "DeleteObjectsAsync":
                    DeleteObjectsChecksumAlgorithm = (
                        (Amazon.S3.Model.DeleteObjectsRequest)args![0]!
                    ).ChecksumAlgorithm;
                    return Task.FromResult(
                        new Amazon.S3.Model.DeleteObjectsResponse
                        {
                            DeleteErrors = ReturnNullDeleteErrors ? null! : DeleteErrors,
                        }
                    );
                case "ListMultipartUploadsAsync":
                    RequestedPrefix = (
                        (Amazon.S3.Model.ListMultipartUploadsRequest)args![0]!
                    ).Prefix;
                    return Task.FromResult(
                        new Amazon.S3.Model.ListMultipartUploadsResponse
                        {
                            MultipartUploads = ReturnNullMultipartUploads ? null! : MultipartUploads,
                            IsTruncated = false,
                        }
                    );
                case "AbortMultipartUploadAsync":
                    var request = (Amazon.S3.Model.AbortMultipartUploadRequest)args![0]!;
                    AbortedUploads.Add(request);
                    return Task.FromResult(new Amazon.S3.Model.AbortMultipartUploadResponse());
                case "Dispose":
                    return null;
                default:
                    throw new NotSupportedException(
                        $"Synthetic S3 operation not supported: {targetMethod?.Name}"
                    );
            }
        }
    }
}
