// SPDX-License-Identifier: MPL-2.0

using Selfrun.Cli.Commands;
using Selfrun.Cli.Config;

namespace Selfrun.Tests;

public sealed class ServiceChecksumCalculatorTests
{
    [Fact]
    public void Declaring_workload_makes_default_deploy_detect_a_change()
    {
        var legacy = new SelfrunServiceConfig(null, null, "registry.example/web:test", 8080, true, "/", "/ready");
        Assert.NotEqual(ServiceChecksumCalculator.Compute("web", legacy),
            ServiceChecksumCalculator.Compute("web", legacy with { Workload = "stateless_http" }));
    }

    [Fact]
    public void Configuration_boundaries_and_effective_dockerfile_change_the_hash()
    {
        var image = new SelfrunServiceConfig(null, null, "example:1", 8080, true, "/", "/",
            Env: new Dictionary<string, string> { ["A"] = "a\nenv:B=b" });
        var split = image with { Env = new Dictionary<string, string> { ["A"] = "a", ["B"] = "b" } };
        Assert.NotEqual(ServiceChecksumCalculator.Compute("api", image), ServiceChecksumCalculator.Compute("api", split));
        var root = Directory.CreateTempSubdirectory("selfrun-dockerfile-hash-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "first.Dockerfile"), "FROM scratch\nLABEL selected=first\n");
            File.WriteAllText(Path.Combine(root.FullName, "second.Dockerfile"), "FROM scratch\nLABEL selected=second\n");
            var first = image with { SourcePath = root.FullName, BuildPlatform = "linux/amd64", Dockerfile = Path.Combine(root.FullName, "first.Dockerfile") };
            var second = first with { Dockerfile = Path.Combine(root.FullName, "second.Dockerfile") };
            Assert.NotEqual(ServiceChecksumCalculator.Compute("api", first), ServiceChecksumCalculator.Compute("api", second));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Compute_is_deterministic_for_identical_files_and_config()
    {
        var tempDir = Directory.CreateTempSubdirectory("selfrun-checksum-test-");
        try
        {
            var srcDir = Path.Combine(tempDir.FullName, "src");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "index.js"), "console.log('hello');");
            File.WriteAllText(Path.Combine(srcDir, "Dockerfile"), "FROM node:20\nCMD [\"node\", \"index.js\"]");

            var config1 = new SelfrunServiceConfig(
                SourcePath: srcDir,
                Dockerfile: "Dockerfile",
                Image: null,
                Port: 3000,
                Public: true,
                Path: "/",
                HealthPath: "/health",
                Env: new Dictionary<string, string> { ["NODE_ENV"] = "production" }, BuildPlatform: "linux/amd64");

            var config2 = new SelfrunServiceConfig(
                SourcePath: srcDir,
                Dockerfile: "Dockerfile",
                Image: null,
                Port: 3000,
                Public: true,
                Path: "/",
                HealthPath: "/health",
                Env: new Dictionary<string, string> { ["NODE_ENV"] = "production" }, BuildPlatform: "linux/amd64");

            var hash1 = ServiceChecksumCalculator.Compute("web", config1);
            var hash2 = ServiceChecksumCalculator.Compute("web", config2);

            Assert.Equal(hash1, hash2);
            Assert.Equal(64, hash1.Length);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void Compute_changes_when_source_code_changes()
    {
        var tempDir = Directory.CreateTempSubdirectory("selfrun-checksum-test-");
        try
        {
            var srcDir = Path.Combine(tempDir.FullName, "src");
            Directory.CreateDirectory(srcDir);
            var indexFile = Path.Combine(srcDir, "index.js");
            File.WriteAllText(indexFile, "console.log('version 1');");
            File.WriteAllText(Path.Combine(srcDir, "Dockerfile"), "FROM node:20\nCMD [\"node\", \"index.js\"]");

            var config = new SelfrunServiceConfig(
                SourcePath: srcDir,
                Dockerfile: "Dockerfile",
                Image: null,
                Port: 3000,
                Public: true,
                Path: "/",
                HealthPath: "/health", BuildPlatform: "linux/amd64");

            var hash1 = ServiceChecksumCalculator.Compute("web", config);

            File.WriteAllText(indexFile, "console.log('version 2');");
            var hash2 = ServiceChecksumCalculator.Compute("web", config);

            Assert.NotEqual(hash1, hash2);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void Compute_changes_when_config_changes()
    {
        var tempDir = Directory.CreateTempSubdirectory("selfrun-checksum-test-");
        try
        {
            var srcDir = Path.Combine(tempDir.FullName, "src");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "index.js"), "console.log('hello');");
            File.WriteAllText(Path.Combine(srcDir, "Dockerfile"), "FROM node:20\nCMD [\"node\", \"index.js\"]");

            var config1 = new SelfrunServiceConfig(
                SourcePath: srcDir,
                Dockerfile: "Dockerfile",
                Image: null,
                Port: 3000,
                Public: true,
                Path: "/",
                HealthPath: "/health", BuildPlatform: "linux/amd64");

            var config2 = config1 with { Port = 8080 };
            var config3 = config1 with { Env = new Dictionary<string, string> { ["NEW_VAR"] = "val" } };

            var hash1 = ServiceChecksumCalculator.Compute("web", config1);
            var hash2 = ServiceChecksumCalculator.Compute("web", config2);
            var hash3 = ServiceChecksumCalculator.Compute("web", config3);

            Assert.NotEqual(hash1, hash2);
            Assert.NotEqual(hash1, hash3);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void Compute_ignores_gitignored_and_excluded_files()
    {
        var tempDir = Directory.CreateTempSubdirectory("selfrun-checksum-test-");
        try
        {
            var srcDir = Path.Combine(tempDir.FullName, "src");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "index.js"), "console.log('hello');");
            File.WriteAllText(Path.Combine(srcDir, "Dockerfile"), "FROM node:20\nCMD [\"node\", \"index.js\"]");
            File.WriteAllText(Path.Combine(srcDir, ".gitignore"), "temp.txt\n");

            var config = new SelfrunServiceConfig(
                SourcePath: srcDir,
                Dockerfile: "Dockerfile",
                Image: null,
                Port: 3000,
                Public: true,
                Path: "/",
                HealthPath: "/health", BuildPlatform: "linux/amd64");

            var hash1 = ServiceChecksumCalculator.Compute("web", config);

            // Add gitignored file
            File.WriteAllText(Path.Combine(srcDir, "temp.txt"), "ignored contents");
            // Add forced excluded directory (e.g. node_modules)
            var nodeModules = Directory.CreateDirectory(Path.Combine(srcDir, "node_modules"));
            File.WriteAllText(Path.Combine(nodeModules.FullName, "pkg.js"), "package code");

            var hash2 = ServiceChecksumCalculator.Compute("web", config);

            Assert.Equal(hash1, hash2);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void Compute_hashes_image_backed_services()
    {
        var config1 = new SelfrunServiceConfig(
            SourcePath: null,
            Dockerfile: null,
            Image: "redis:7-alpine",
            Port: 6379,
            Public: false,
            Path: "/",
            HealthPath: "/");

        var config2 = config1 with { Image = "redis:8-alpine" };

        var hash1 = ServiceChecksumCalculator.Compute("cache", config1);
        var hash2 = ServiceChecksumCalculator.Compute("cache", config2);

        Assert.Equal(64, hash1.Length);
        Assert.NotEqual(hash1, hash2);
    }
}
