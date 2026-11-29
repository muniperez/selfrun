namespace Selfrun.Worker.Power;

internal static class EnvironmentComposeCommands
{
    private const string AppRoot = "/opt/selfrun/apps";

    public static string Build(string appSlug, string command)
    {
        var appDirectory = $"{AppRoot}/{appSlug}";
        var infraFile = $"{appDirectory}/infra.compose.json";
        var appFile = $"{appDirectory}/app.compose.json";
        var databaseAccessFile = $"{appDirectory}/compose.database-access.json";
        var project = $"selfrun-{appSlug}";

        return "compose() { " +
            "local files=''; " +
            $"if [ -f {Quote(infraFile)} ]; then files={Quote(infraFile)}; fi; " +
            "if [ -n \"$files\" ]; then files=\"$files:\"; fi; " +
            $"files=\"$files\"{Quote(appFile)}; " +
            $"if [ -f {Quote(databaseAccessFile)} ]; then files=\"$files:\"{Quote(databaseAccessFile)}; fi; " +
            $"COMPOSE_FILE=\"$files\" docker compose -p {Quote(project)} \"$@\"; " +
            "}; " + command;
    }

    public static string StopServices(string appSlug) =>
        Build(appSlug, "compose stop && sudo systemctl stop selfrun-agent.service && sync");

    public static string StartServices(
        string appSlug, IEnumerable<(int Port, string HealthPath)> healthChecks,
        IEnumerable<string> storageVolumeIds)
    {
        var preflight = BuildStorageMountCommand(storageVolumeIds);
        var health = string.Join(" && ", healthChecks.Select(BuildHealthCheckCommand));
        var checks = health.Length == 0 ? string.Empty : $" && {health}";

        return Build(appSlug,
            $"{preflight}compose up -d --wait --wait-timeout 300 && " +
            "compose ps --format json | jq -e 'all(.[]; .State == \"running\" and (.Health == null or .Health == \"\" or .Health == \"healthy\"))' >/dev/null" +
            checks +
            " && sudo systemctl start selfrun-agent.service");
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
            return $"test \"$(findmnt --noheadings --output TARGET --mountpoint {quotedMountPath})\" = {quotedMountPath} && " +
                $"test \"$(readlink -f \"$(findmnt --noheadings --output SOURCE --mountpoint {quotedMountPath})\")\" = " +
                $"\"$(readlink -f {Quote(devicePath)})\"";
        });

        return "sudo mount -a && " + string.Join(" && ", checks) + " && ";
    }

    private static string BuildHealthCheckCommand((int Port, string HealthPath) target)
    {
        if (target.Port is < 1 or > 65535 ||
            !target.HealthPath.StartsWith("/", StringComparison.Ordinal) ||
            target.HealthPath.Any(char.IsControl))
            throw new InvalidOperationException("The current deployment contains an invalid service health check.");

        var url = Quote($"http://127.0.0.1:{target.Port}{target.HealthPath}");
        return $"healthy=0; for attempt in $(seq 1 30); do " +
            $"if curl -fsS --max-time 5 {url} >/dev/null; then healthy=1; break; fi; " +
            "sleep 2; done; test \"$healthy\" -eq 1";
    }

    private static string Quote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
