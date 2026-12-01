using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Selfrun.Tests;

// Static exposure and wiring checks for the packaged self-hosting Compose bundle.
public sealed class SelfHostingComposeBundleTests
{
    private static readonly string Bundle = Path.Combine(FindRepository(), "packaging", "server", "bundle");
    private static readonly YamlMappingNode Compose = Load("compose.yml");
    private static readonly YamlMappingNode Services = (YamlMappingNode)Compose["services"];

    [Fact]
    public void Only_caddy_publishes_host_ports_and_no_service_escapes_isolation()
    {
        foreach (var (name, service) in AllServices())
        {
            Assert.False(service.Children.ContainsKey("ports") && name != "caddy", $"{name} publishes ports");
            Assert.False(service.Children.ContainsKey("expose"), $"{name} exposes ports");
            foreach (var key in new[] { "build", "privileged", "network_mode", "pid", "ipc", "cap_add", "devices" })
                Assert.False(service.Children.ContainsKey(key), $"{name} sets {key}");
            Assert.Equal(["private"], Sequence(service, "networks"));
            Assert.Matches(@"^\$\{SELFRUN_[A-Z]+_IMAGE:\?set SELFRUN_[A-Z]+_IMAGE\}$", Scalar(service, "image"));
        }

        Assert.Equal(["80:80", "443:443", "443:443/udp"], Sequence(Service("caddy"), "ports"));
        var caddyfile = File.ReadAllText(Path.Combine(Bundle, "Caddyfile"));
        Assert.Equal(["api:8080"],
            Regex.Matches(caddyfile, @"reverse_proxy\s+(\S+)").Select(match => match.Groups[1].Value).Order());
        Assert.Equal(["maintenance"], Sequence(Service("openbao-configure"), "profiles"));
    }

    [Fact]
    public void Referenced_secrets_bind_sources_and_configuration_files_exist_and_are_mounted()
    {
        var definedSecrets = (YamlMappingNode)Compose["secrets"];
        foreach (var (name, definition) in definedSecrets.Children.Select(x => (Text(x.Key), (YamlMappingNode)x.Value)))
            Assert.StartsWith("${SELFRUN_SECRETS_DIR:?set SELFRUN_SECRETS_DIR}/", Scalar(definition, "file"));

        foreach (var (name, service) in AllServices())
        {
            var secrets = Sequence(service, "secrets");
            Assert.All(secrets, secret => Assert.True(definedSecrets.Children.ContainsKey(secret), $"{name}: undefined secret {secret}"));
            var mounts = Mounts(service);
            foreach (var (source, target, readOnly) in mounts.Where(m => m.Source.StartsWith("./", StringComparison.Ordinal)))
            {
                Assert.True(File.Exists(Path.Combine(Bundle, source[2..])) || source == "./server-release.json",
                    $"{name}: missing bundle file {source}");
                Assert.True(readOnly, $"{name}: bundle file {source} must be read-only");
            }

            // Every /run/secrets path used by environment or mounted configuration must be granted.
            var text = string.Join('\n', Environment(service).Values) + '\n' + string.Join('\n', mounts
                .Where(m => m.Source.StartsWith("./", StringComparison.Ordinal) && File.Exists(Path.Combine(Bundle, m.Source[2..])))
                .Where(m => !m.Source.EndsWith(".sh", StringComparison.Ordinal))
                .Select(m => File.ReadAllText(Path.Combine(Bundle, m.Source[2..]))));
            foreach (Match match in Regex.Matches(text, @"/run/secrets/([A-Za-z0-9._-]+)"))
                Assert.True(secrets.Contains(match.Groups[1].Value), $"{name}: references ungranted secret {match.Groups[1].Value}");
        }

        Assert.Equal(["app-db-password"], Sequence(Service("api-migrate"), "secrets"));
        Assert.Empty(Mounts(Service("api-migrate")));
        Assert.DoesNotContain("SSL_CERT_FILE", File.ReadAllText(Path.Combine(Bundle, "compose.yml")));
    }

    [Fact]
    public void Openbao_token_and_tls_wiring_is_consistent()
    {
        var agentConfig = File.ReadAllText(Path.Combine(Bundle, "openbao-agent.hcl"));
        var sink = Regex.Match(agentConfig, "sink \"file\"[^}]*path = \"([^\"]+)\"", RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal("/run/selfrun-openbao/token", sink);
        Assert.Contains(Mounts(Service("openbao-agent")), m => m == ("openbao-agent-token", "/run/selfrun-openbao", false));
        foreach (var consumer in new[] { "api", "worker" })
        {
            var environment = Environment(Service(consumer));
            Assert.Equal(sink, environment["OpenBao__TokenFile"]);
            Assert.Equal("https://openbao:8200", environment["OpenBao__Address"]);
            Assert.Equal("/run/secrets/openbao-ca.crt", environment["OpenBao__CaCertificateFile"]);
            Assert.False(environment.ContainsKey("OpenBao__Token"));
            Assert.Contains(Mounts(Service(consumer)), m => m == ("openbao-agent-token", "/run/selfrun-openbao", true));
            Assert.Equal("service_healthy", DependencyCondition(consumer, "openbao-agent"));
        }

        var tokenVolume = (YamlMappingNode)((YamlMappingNode)Compose["volumes"])["openbao-agent-token"];
        Assert.Equal("tmpfs", Scalar((YamlMappingNode)tokenVolume["driver_opts"], "type"));
        foreach (var name in new[] { "openbao", "openbao-agent" })
            Assert.Equal("true", Environment(Service(name))["BAO_SKIP_DROP_ROOT"]);
        Assert.Contains("https://openbao:8200", agentConfig);
        Assert.Contains("/run/secrets/openbao-role-id", agentConfig);
    }

    [Fact]
    public void Identity_dashboard_and_startup_order_match_runtime_expectations()
    {
        var kratos = Load("kratos.yml");
        var publicBaseUrl = Text(((YamlMappingNode)((YamlMappingNode)kratos["serve"])["public"])["base_url"]);
        var api = Environment(Service("api"));
        Assert.Equal(api["Kratos__PublicBaseUrl"], publicBaseUrl);
        // Kratos rejects its whole config at startup when log.level is outside its schema enum.
        Assert.Contains(Text(((YamlMappingNode)kratos["log"])["level"]), new[] { "trace", "debug", "info", "warning", "error", "fatal", "panic" });
        Assert.Equal("http://kratos:4434/", api["Kratos__AdminBaseUrl"]);
        Assert.Equal("${SELFRUN_GOOGLE_OIDC_ENABLED:-false}", api["Kratos__GoogleEnabled"]);
        Assert.Equal("${SELFRUN_PASSKEY_ENABLED:-true}", api["Kratos__PasskeyEnabled"]);
        Assert.Equal("false", api["Database__RunMigrationsOnStartup"]);
        Assert.DoesNotContain("kratos\", \"healthcheck", string.Join("\", \"", Sequence((YamlMappingNode)Service("kratos")["healthcheck"], "test")));
        var kratosEnvironment = Environment(Service("kratos"));
        Assert.Equal(api["Kratos__GoogleEnabled"], kratosEnvironment["SELFSERVICE_METHODS_OIDC_ENABLED"]);
        Assert.Equal("${API_URL:?set API_URL}/api/account/oidc", kratosEnvironment["SELFSERVICE_METHODS_OIDC_CONFIG_BASE_REDIRECT_URI"]);
        Assert.Equal(api["Kratos__PasskeyEnabled"], kratosEnvironment["SELFSERVICE_METHODS_PASSKEY_ENABLED"]);
        Assert.Equal("${SELFRUN_PASSKEY_RP_DISPLAY_NAME:-Selfrun}", kratosEnvironment["SELFSERVICE_METHODS_PASSKEY_CONFIG_RP_DISPLAY_NAME"]);
        Assert.Equal("${SELFRUN_PASSKEY_RP_ID:-${CONSOLE_HOSTNAME}}", kratosEnvironment["SELFSERVICE_METHODS_PASSKEY_CONFIG_RP_ID"]);
        Assert.Equal("${CONSOLE_URL:?set CONSOLE_URL}", kratosEnvironment["SELFSERVICE_METHODS_PASSKEY_CONFIG_RP_ORIGINS"]);
        Assert.Equal("${CONSOLE_URL:?set CONSOLE_URL}/sign-in", kratosEnvironment["SELFSERVICE_FLOWS_LOGIN_UI_URL"]);
        Assert.Equal(kratosEnvironment, Environment(Service("kratos-migrate")));
        // The upstream Kratos lifespan defaults to the default remembered idle timeout so renewal can always extend it.
        Assert.Equal("${SELFRUN_KRATOS_SESSION_LIFESPAN:-10080m}", kratosEnvironment["SESSION_LIFESPAN"]);
        Assert.Equal("${SELFRUN_PORTAL_REMEMBERED_IDLE_MINUTES:-10080}", api["PortalSessions__RememberedIdleMinutes"]);
        Assert.Equal("${SELFRUN_PORTAL_KEEP_SIGNED_IN_ENABLED:-true}", api["PortalSessions__KeepSignedInEnabled"]);
        foreach (var service in new[] { "kratos", "kratos-migrate" })
            Assert.Contains(Mounts(Service(service)), m => m == ("./google-oidc.mapper.jsonnet", "/etc/config/google-oidc.mapper.jsonnet", true));
        Assert.DoesNotMatch("(?m)^(SERVE|SELFSERVICE)_", File.ReadAllText(Path.Combine(Bundle, "secrets.env.example")));
        var methods = (YamlMappingNode)((YamlMappingNode)kratos["selfservice"])["methods"];
        Assert.Equal("true", Scalar((YamlMappingNode)methods["passkey"], "enabled"));
        Assert.Equal("true", Scalar((YamlMappingNode)methods["password"], "enabled"));
        foreach (var schemaFile in new[] { "identity.schema.json", "identity.recovery.schema.json" })
        {
            using var schema = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Bundle, schemaFile)));
            var creds = schema.RootElement.GetProperty("properties").GetProperty("traits").GetProperty("properties")
                .GetProperty("email").GetProperty("ory.sh/kratos").GetProperty("credentials");
            Assert.True(creds.GetProperty("password").GetProperty("identifier").GetBoolean());
            Assert.True(creds.GetProperty("passkey").GetProperty("display_name").GetBoolean());
        }

        var dashboard = Service("dashboard");
        Assert.Equal("no", Scalar(dashboard, "restart"));
        Assert.Empty(Environment(dashboard));
        Assert.DoesNotContain(new[] { "healthcheck", "secrets", "env_file" }, key => dashboard.Children.ContainsKey(key));
        Assert.Contains(("dashboard-assets", "/srv/dashboard", false), Mounts(dashboard));
        var caddy = Service("caddy");
        Assert.Contains(("dashboard-assets", "/srv/dashboard", true), Mounts(caddy));
        Assert.Equal(["API_HOSTNAME", "API_URL", "APP_DOMAIN", "CONSOLE_HOSTNAME", "SELFRUN_SOURCE_URL"],
            Environment(caddy).Keys.Order());

        Assert.Equal("service_healthy", DependencyCondition("database-initialize", "postgres"));
        Assert.Equal("service_completed_successfully", DependencyCondition("api-migrate", "database-initialize"));
        Assert.Equal("service_completed_successfully", DependencyCondition("kratos-migrate", "database-initialize"));
        Assert.Equal("service_completed_successfully", DependencyCondition("kratos", "kratos-migrate"));
        Assert.Equal("service_completed_successfully", DependencyCondition("api", "api-migrate"));
        Assert.Equal("service_healthy", DependencyCondition("api", "kratos"));
        Assert.Equal("service_healthy", DependencyCondition("worker", "api"));
        Assert.Equal("service_completed_successfully", DependencyCondition("caddy", "dashboard"));
    }

    [Fact]
    public void Interpolated_settings_are_the_documented_operator_inputs()
    {
        var variables = Regex.Matches(File.ReadAllText(Path.Combine(Bundle, "compose.yml")), @"\$\{([A-Z_]+)")
            .Select(match => match.Groups[1].Value).Where(name => !Regex.IsMatch(name, "^SELFRUN_[A-Z]+_IMAGE$")).ToHashSet();
        Assert.Equal(
            ["API_HOSTNAME", "API_URL", "APP_DOMAIN", "CONSOLE_HOSTNAME", "CONSOLE_URL", "MANAGE_DNS_RECORDS",
             "OPENBAO_ROOT_TOKEN_FILE", "SELFRUN_GOOGLE_OIDC_ENABLED", "SELFRUN_HOST_ID", "SELFRUN_INSTALLATION_ID",
             "SELFRUN_KRATOS_SESSION_LIFESPAN", "SELFRUN_PASSKEY_ENABLED",
             "SELFRUN_PASSKEY_RP_DISPLAY_NAME", "SELFRUN_PASSKEY_RP_ID",
             "SELFRUN_PORTAL_KEEP_SIGNED_IN_ENABLED",
             "SELFRUN_PORTAL_REMEMBERED_IDLE_MINUTES", "SELFRUN_PORTAL_REMEMBERED_MAX_MINUTES",
             "SELFRUN_PORTAL_STANDARD_IDLE_MINUTES", "SELFRUN_PORTAL_STANDARD_MAX_MINUTES", "SELFRUN_SECRETS_DIR",
             "SELFRUN_SOURCE_URL"],
            variables.Order());
        var guide = File.ReadAllText(Path.Combine(FindRepository(), "docs", "self-hosting.md"));
        Assert.All(variables, variable => Assert.Contains(variable, guide));
    }

    private static IEnumerable<(string Name, YamlMappingNode Service)> AllServices() =>
        Services.Children.Select(x => (Text(x.Key), (YamlMappingNode)x.Value));

    private static YamlMappingNode Service(string name) => (YamlMappingNode)Services[name];

    private static string? DependencyCondition(string service, string dependency) =>
        Service(service).Children.TryGetValue("depends_on", out var node) &&
        ((YamlMappingNode)node).Children.TryGetValue(dependency, out var value)
            ? Scalar((YamlMappingNode)value, "condition")
            : null;

    private static Dictionary<string, string> Environment(YamlMappingNode service)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (service.Children.TryGetValue("environment", out var node)) Merge((YamlMappingNode)node, result);
        return result;
    }

    private static void Merge(YamlMappingNode mapping, Dictionary<string, string> result)
    {
        if (mapping.Children.TryGetValue("<<", out var parent)) Merge((YamlMappingNode)parent, result);
        foreach (var (key, value) in mapping.Children.Where(x => Text(x.Key) != "<<"))
            result[Text(key)] = Text(value);
    }

    private static List<(string Source, string Target, bool ReadOnly)> Mounts(YamlMappingNode service) =>
        !service.Children.TryGetValue("volumes", out var node) ? [] : ((YamlSequenceNode)node).Children.Select(volume =>
        {
            if (volume is YamlMappingNode mapping)
                return (Scalar(mapping, "source"), Scalar(mapping, "target"),
                    mapping.Children.TryGetValue("read_only", out var ro) && Text(ro) == "true");
            var parts = Text(volume).Split(':');
            return (parts[0], parts[1], parts.Length > 2 && parts[2] == "ro");
        }).ToList();

    private static List<string> Sequence(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(key, out var value) ? ((YamlSequenceNode)value).Children.Select(Text).ToList() : [];

    private static string Scalar(YamlMappingNode node, string key) => Text(node[key]);

    private static string Text(YamlNode node) => ((YamlScalarNode)node).Value ?? "";

    private static YamlMappingNode Load(string file)
    {
        var stream = new YamlStream();
        using var reader = new StreamReader(Path.Combine(Bundle, file));
        stream.Load(reader);
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Selfrun.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
