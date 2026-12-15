using System.Text.RegularExpressions;
using Orbit.Core.Providers;
using Orbit.Shared.Contracts;

namespace Orbit.Core.Services;

/// <summary>App-service management: creates, inspects and removes the systemd unit that runs the app a
/// proxied site forwards to. Everything (name, port, paths, env) is validated server-side and written
/// into the unit via an unquoted heredoc whose only expansions are Orbit-controlled shell variables.</summary>
public sealed partial class DropletManagementService
{
    private static readonly string[] AppRuntimes = ["dotnet", "node", "binary"];
    private static readonly Regex AppNameRegex = new("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.Compiled);
    private static readonly Regex AppEntryRegex = new(@"^[A-Za-z0-9._][A-Za-z0-9._\-]*$", RegexOptions.Compiled);
    private static readonly Regex EnvKeyRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public async Task<AppServiceStatusDto> GetAppServiceAsync(long dropletId, string name, int? port, CancellationToken ct = default)
    {
        if (!AppNameRegex.IsMatch(name ?? ""))
            throw new ProviderException("Invalid app service name.", 400);
        if (port is not null and (< 1 or > 65535))
            throw new ProviderException("Invalid port.", 400);

        var host = await ResolveHostAsync(dropletId, ct);

        // Find the backing unit two ways: first the conventional <name>.service, then — so a service you
        // named differently still shows up — the admin-authored unit that owns whatever is listening on
        // the site's proxy port. Only units with a file in /etc/systemd/system are adopted.
        var byPort = port is { } pnum
            ? "if [ -z \"$UNIT\" ]; then\n" +
              $"  pid=$(ss -ltnpH 'sport = :{pnum}' 2>/dev/null | grep -oE 'pid=[0-9]+' | head -1 | cut -d= -f2)\n" +
              "  if [ -n \"$pid\" ] && [ -r /proc/$pid/cgroup ]; then\n" +
              "    u=$(grep -aoE '[A-Za-z0-9@._-]+\\.service' /proc/$pid/cgroup 2>/dev/null | tail -1)\n" +
              "    if [ -n \"$u\" ] && [ -f /etc/systemd/system/$u ]; then UNIT=$u; fi\n" +
              "  fi\n" +
              "fi\n"
            : "";

        var command =
            $"NAME='{name}'\nUNIT=\"\"\n" +
            "if [ -f /etc/systemd/system/$NAME.service ]; then UNIT=$NAME.service; fi\n" +
            byPort +
            "if [ -z \"$UNIT\" ]; then echo EXISTS=0; exit 0; fi\n" +
            "U=/etc/systemd/system/$UNIT\n" +
            "echo EXISTS=1\n" +
            "echo \"NAME=${UNIT%.service}\"\n" +
            "echo \"RUNNING=$(systemctl is-active $UNIT 2>/dev/null)\"\n" +
            "echo \"ENABLED=$(systemctl is-enabled $UNIT 2>/dev/null)\"\n" +
            "echo \"EXEC=$(sed -n 's/^ExecStart=//p' \"$U\" | head -1)\"\n" +
            "echo \"WDIR=$(sed -n 's/^WorkingDirectory=//p' \"$U\" | head -1)\"\n" +
            "echo \"SVCUSER=$(sed -n 's/^User=//p' \"$U\" | head -1)\"\n" +
            "echo \"PORT=$(grep -oE '127\\.0\\.0\\.1:[0-9]+|PORT=[0-9]+' \"$U\" | grep -oE '[0-9]+$' | head -1)\"\n";

        var result = await ssh.RunAsync(host, command, ct);
        var kv = ParseKeyValues(result.Output);

        if (result.ExitStatus != 0 || !kv.TryGetValue("EXISTS", out var exists) || exists != "1")
            return AppServiceStatusDto.None(name!);

        var running = kv.GetValueOrDefault("RUNNING", "");
        return new AppServiceStatusDto
        {
            Name = kv.GetValueOrDefault("NAME", name!),
            Exists = true,
            Running = running == "active",
            Failed = running == "failed",
            Enabled = kv.GetValueOrDefault("ENABLED", "") == "enabled",
            Port = int.TryParse(kv.GetValueOrDefault("PORT", ""), out var p) ? p : null,
            ExecStart = NullIfEmpty(kv.GetValueOrDefault("EXEC", "")),
            WorkingDirectory = NullIfEmpty(kv.GetValueOrDefault("WDIR", "")),
            User = NullIfEmpty(kv.GetValueOrDefault("SVCUSER", "")),
        };
    }

    public async Task<CommandResultDto> CreateAppServiceAsync(long dropletId, CreateAppServiceRequest request, CancellationToken ct = default)
    {
        var name = (request.Name ?? "").Trim().ToLowerInvariant();
        if (!AppNameRegex.IsMatch(name))
            throw new ProviderException("Name must be lowercase letters, digits or hyphens, e.g. gb-electrical-com.", 400);

        var runtime = (request.Runtime ?? "").Trim().ToLowerInvariant();
        if (!AppRuntimes.Contains(runtime))
            throw new ProviderException("Runtime must be dotnet, node or binary.", 400);

        var wdir = (request.WorkingDirectory ?? "").Trim();
        if (!SafePathRegex().IsMatch(wdir) || wdir.Contains(".."))
            throw new ProviderException("Enter a valid working directory, e.g. /var/www/example.com.", 400);

        if (request.Port is < 1 or > 65535)
            throw new ProviderException("Enter the local port the app listens on (1–65535).", 400);

        var entry = (request.Entry ?? "").Trim();
        if (entry.Length > 0 && !AppEntryRegex.IsMatch(entry))
            throw new ProviderException("Entry must be a single file name (no slashes), e.g. App.dll.", 400);
        if (entry.Length == 0 && runtime != "dotnet")
            throw new ProviderException($"Entry is required for a {runtime} app (e.g. server.js).", 400);

        var envBlock = BuildEnvBlock(runtime, request.EnvVars);

        var host = await ResolveHostAsync(dropletId, ct);
        var command = BuildCreateCommand(name, runtime, wdir, request.Port, entry, envBlock);
        var result = await ssh.RunAsync(host, command, ct);

        if (result.ExitStatus != 0)
            return ToCommandResult(result);

        await activity.RecordAsync("service", $"Created app service {name}", dropletId, "success", ct);

        var probe = ParseKeyValues(result.Output).GetValueOrDefault("PROBE", "");
        var output = $"Service {name} created and started on 127.0.0.1:{request.Port}.";
        output += probe is "" or "000" or "502"
            ? $"\n\n⚠ It isn't answering on :{request.Port} yet — give it a few seconds, then check the Logs tab (unit {name}.service) if it stays down."
            : $"\nResponding on 127.0.0.1:{request.Port} (HTTP {probe}).";
        return new CommandResultDto { ExitStatus = 0, Output = output };
    }

    public async Task<CommandResultDto> DeleteAppServiceAsync(long dropletId, string name, bool removeUser, CancellationToken ct = default)
    {
        name = (name ?? "").Trim().ToLowerInvariant();
        if (!AppNameRegex.IsMatch(name))
            throw new ProviderException("Invalid app service name.", 400);

        var host = await ResolveHostAsync(dropletId, ct);
        var cleanup = removeUser
            ? $"id {name} >/dev/null 2>&1 && userdel {name} 2>/dev/null || true\nrm -rf /var/lib/{name}\n"
            : "";
        var command =
            $"systemctl disable --now {name}.service 2>/dev/null || true\n" +
            $"rm -f /etc/systemd/system/{name}.service\n" +
            "systemctl daemon-reload\n" +
            cleanup +
            "echo APP_SERVICE_DELETED";

        var result = await ssh.RunAsync(host, command, ct);
        if (result.ExitStatus == 0)
            await activity.RecordAsync("service", $"Deleted app service {name}", dropletId, "info", ct);
        return ToCommandResult(result);
    }

    // Build the setup script. The heredoc that writes the unit is UNQUOTED, so only the shell variables
    // below ($NAME, $PORT, $WDIR, $EXEC) expand — all derived from validated inputs; env values are
    // screened for shell metacharacters by BuildEnvBlock so nothing in the block can expand or break out.
    private static string BuildCreateCommand(string name, string runtime, string wdir, int port, string entry, string envBlock)
    {
        var runtimeProbe = runtime switch
        {
            "dotnet" => "BIN=$(command -v dotnet || true); [ -n \"$BIN\" ] || { echo 'dotnet runtime is not installed on this droplet'; exit 1; }",
            "node"   => "BIN=$(command -v node || true); [ -n \"$BIN\" ] || { echo 'node is not installed on this droplet'; exit 1; }",
            _         => "BIN=",
        };
        var exec = runtime == "binary" ? "EXEC=\"$WDIR/$ENTRY\"" : "EXEC=\"$BIN $WDIR/$ENTRY\"";

        return
            "set -e\n" +
            $"NAME='{name}'\nPORT={port}\nWDIR='{wdir}'\nRUNTIME='{runtime}'\nENTRY='{entry}'\n" +
            "[ -d \"$WDIR\" ] || { echo \"working directory $WDIR does not exist\"; exit 1; }\n" +
            "if [ -f /etc/systemd/system/$NAME.service ]; then echo \"a service named $NAME already exists — pick another name or delete it first\"; exit 1; fi\n" +
            runtimeProbe + "\n" +
            "if [ -z \"$ENTRY\" ]; then\n" +
            // Prefer the runtimeconfig that targets ASP.NET Core — the SERVER — so a Blazor Web App
            // doesn't get pointed at its browser-side *.Client.dll (which can't run under dotnet).
            "  rc=$(grep -lE 'Microsoft\\.AspNetCore\\.App' \"$WDIR\"/*.runtimeconfig.json 2>/dev/null | head -1)\n" +
            "  [ -n \"$rc\" ] || rc=$(ls -1 \"$WDIR\"/*.runtimeconfig.json 2>/dev/null | head -1)\n" +
            "  [ -n \"$rc\" ] || { echo 'no .NET app found (no *.runtimeconfig.json) — set the entry dll'; exit 1; }\n" +
            "  ENTRY=$(basename \"${rc%.runtimeconfig.json}.dll\")\n" +
            "fi\n" +
            "[ -e \"$WDIR/$ENTRY\" ] || { echo \"entry $ENTRY not found in $WDIR\"; exit 1; }\n" +
            "[ \"$RUNTIME\" = binary ] && chmod +x \"$WDIR/$ENTRY\"\n" +
            exec + "\n" +
            "id \"$NAME\" >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin \"$NAME\"\n" +
            "install -d -o \"$NAME\" -g \"$NAME\" -m 0750 /var/lib/\"$NAME\"\n" +
            // Give the run-user OWNERSHIP of its app folder. chgrp alone fails when a published
            // folder is owned www-data:www-data — the run-user falls through to "other" (often no
            // execute) and systemd dies with 200/CHDIR. Owning it guarantees traverse + read.
            "chown -R \"$NAME\":\"$NAME\" \"$WDIR\" 2>/dev/null || true\n" +
            "chmod -R u+rX \"$WDIR\" 2>/dev/null || true\n" +
            "cat > /etc/systemd/system/$NAME.service <<EOF\n" +
            "[Unit]\n" +
            "Description=$NAME (managed by Orbit)\n" +
            "After=network.target\n" +
            "\n" +
            "[Service]\n" +
            "Type=simple\n" +
            "User=$NAME\n" +
            "Group=$NAME\n" +
            "WorkingDirectory=$WDIR\n" +
            "ExecStart=$EXEC\n" +
            "Restart=always\n" +
            "RestartSec=5\n" +
            "KillSignal=SIGINT\n" +
            "TimeoutStopSec=15\n" +
            "SyslogIdentifier=$NAME\n" +
            envBlock +
            "NoNewPrivileges=true\n" +
            "\n" +
            "[Install]\n" +
            "WantedBy=multi-user.target\n" +
            "EOF\n" +
            "systemctl daemon-reload\n" +
            "systemctl enable --now $NAME.service >/dev/null 2>&1 || true\n" +
            "sleep 4\n" +
            "act=$(systemctl is-active $NAME.service 2>/dev/null)\n" +
            "echo \"ACTIVE=$act\"\n" +
            "if [ \"$act\" != active ]; then echo '--- recent logs ---'; journalctl -u $NAME.service -n 15 --no-pager 2>/dev/null | tail -15; exit 1; fi\n" +
            "echo \"PROBE=$(curl -s -o /dev/null -w '%{http_code}' --max-time 6 http://127.0.0.1:$PORT/ || echo 000)\"\n" +
            "echo APP_SERVICE_READY";
    }

    // Environment= lines for the unit. Runtime defaults first, then any user KEY=VALUE pairs. $PORT/$NAME
    // are left for the heredoc to expand; user values are rejected if they carry shell metacharacters.
    private static string BuildEnvBlock(string runtime, string? userEnv)
    {
        var lines = new List<string>();
        switch (runtime)
        {
            case "dotnet":
                lines.Add("Environment=ASPNETCORE_URLS=http://127.0.0.1:$PORT");
                lines.Add("Environment=ASPNETCORE_ENVIRONMENT=Production");
                lines.Add("Environment=DOTNET_NOLOGO=1");
                lines.Add("Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1");
                break;
            case "node":
                lines.Add("Environment=PORT=$PORT");
                lines.Add("Environment=NODE_ENV=production");
                break;
            default: // binary — cover both .NET-style and PORT conventions
                lines.Add("Environment=ASPNETCORE_URLS=http://127.0.0.1:$PORT");
                lines.Add("Environment=PORT=$PORT");
                break;
        }
        lines.Add("Environment=HOME=/var/lib/$NAME");

        foreach (var raw in (userEnv ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0) throw new ProviderException($"Environment line '{raw}' must be KEY=VALUE.", 400);
            var key = raw[..eq].Trim();
            var value = raw[(eq + 1)..];
            if (!EnvKeyRegex.IsMatch(key))
                throw new ProviderException($"'{key}' isn't a valid environment variable name.", 400);
            if (value.IndexOfAny(['"', '$', '`', '\\', '\r']) >= 0)
                throw new ProviderException($"The value of {key} contains a character that isn't allowed ($, \", `, \\).", 400);
            lines.Add($"Environment={key}={value}");
        }

        return string.Join('\n', lines) + "\n";
    }

    private static Dictionary<string, string> ParseKeyValues(string output)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            dict[line[..eq]] = line[(eq + 1)..].Trim();
        }
        return dict;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
