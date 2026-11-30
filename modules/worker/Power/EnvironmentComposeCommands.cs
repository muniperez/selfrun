namespace Selfrun.Worker.Power;

internal static class EnvironmentComposeCommands
{
    private const string AppRoot = "/opt/selfrun/apps";

    public static string Build(string appSlug, string command) =>
        Build(appSlug, command, AppRoot);

    internal static string Build(string appSlug, string command, string appRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appRoot);
        var appDirectory = $"{appRoot.TrimEnd('/')}/{appSlug}";
        var infraFile = $"{appDirectory}/infra.compose.json";
        var appFile = $"{appDirectory}/app.compose.json";
        var databaseAccessFile = $"{appDirectory}/compose.database-access.json";
        var project = $"selfrun-{appSlug}";

        return "set -o pipefail; compose() { " +
            "local -a args=(); " +
            $"args+=(-p {Quote(project)}); " +
            $"if [ -f {Quote(infraFile)} ]; then args+=(-f {Quote(infraFile)}); fi; " +
            $"args+=(-f {Quote(appFile)}); " +
            $"if [ -f {Quote(databaseAccessFile)} ]; then args+=(-f {Quote(databaseAccessFile)}); fi; " +
            "docker compose \"${args[@]}\" \"$@\"; " +
            "}; " + command;
    }

    public static string StopServices(string appSlug) =>
        Build(appSlug, "compose stop && sudo systemctl stop selfrun-agent.service && sync");

    public static string StartServices(
        string appSlug, IEnumerable<(int Port, string HealthPath)> healthChecks,
        IEnumerable<string> storageVolumeIds)
    {
        var preflight = BuildStorageMountCommand(storageVolumeIds);
        var targets = healthChecks.ToArray();
        var healthFunctions = string.Join("; ", targets.Select((target, index) =>
            BuildHealthCheckFunction(target, index)));
        var health = string.Join(" && ", targets.Select((_, index) => $"health_check_{index}"));
        var checks = health.Length == 0 ? string.Empty : $" && {health}";
        var functionSeparator = healthFunctions.Length == 0 ? string.Empty : "; ";

        return Build(appSlug,
            $"{healthFunctions}{functionSeparator}start_services() {{ {preflight}compose up -d --wait --wait-timeout 300 && " +
            "compose_services=\"$(compose config --services | jq -R -s 'split(\"\\n\") | map(select(length > 0))')\" && " +
            "compose ps --all --format json | jq -s -e --argjson expected \"$compose_services\" " +
            "'(if length == 1 and (.[0] | type) == \"array\" then .[0] else . end) as $containers | " +
            "($expected | length) > 0 and all($containers[]; type == \"object\") and " +
            "all($expected[]; . as $service | " +
            "[$containers[] | select(.Service == $service and " +
            "(((.Labels // \"\") | contains(\"com.docker.compose.oneoff=True\")) | not))] as $matches | " +
            "($matches | length) > 0 and all($matches[]; .State == \"running\" and " +
            "(.Health == null or .Health == \"\" or .Health == \"healthy\")))' >/dev/null" +
            checks +
            " && sudo systemctl start selfrun-agent.service; }; start_services");
    }

    private static string BuildStorageMountCommand(IEnumerable<string> storageVolumeIds)
    {
        var volumeIds = storageVolumeIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (volumeIds.Length == 0)
            return string.Empty;

        var checks = volumeIds.Select(id =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "\\A[1-9][0-9]*\\z"))
                throw new InvalidOperationException("The durable storage provider volume ID is invalid.");

            var mountPath = $"/var/lib/selfrun/customer-storage/{id}";
            var devicePath = $"/dev/disk/by-id/scsi-0HC_Volume_{id}";
            var quotedMountPath = Quote(mountPath);
            // Uniq removes overmounted entries, including the protective systemd automount.
            var query = $"--uniq --target {quotedMountPath}";
            return $"test \"$(findmnt --noheadings --output TARGET {query})\" = {quotedMountPath} && " +
                $"test \"$(findmnt --noheadings --output FSTYPE {query})\" = ext4 && " +
                $"storage_source=\"$(findmnt --noheadings --output SOURCE {query})\" && " +
                "storage_source=\"$(readlink -f \"$storage_source\")\" && " +
                $"storage_device=\"$(readlink -f {Quote(devicePath)})\" && " +
                "test -n \"$storage_device\" && test \"$storage_source\" = \"$storage_device\"";
        });

        return "sudo mount -a && " + string.Join(" && ", checks) + " && ";
    }

    private static string BuildHealthCheckFunction((int Port, string HealthPath) target, int index)
    {
        if (target.Port is < 1 or > 65535 ||
            !target.HealthPath.StartsWith("/", StringComparison.Ordinal) ||
            target.HealthPath.Any(char.IsControl))
            throw new InvalidOperationException("The current deployment contains an invalid service health check.");

        var url = Quote($"http://127.0.0.1:{target.Port}{target.HealthPath}");
        return $"health_check_{index}() {{ local attempt; for attempt in $(seq 1 30); do " +
            $"if curl -fsS --max-time 5 {url} >/dev/null; then return 0; fi; " +
            "sleep 2; done; return 1; }";
    }

    private static string Quote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
