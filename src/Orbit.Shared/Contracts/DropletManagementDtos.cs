using System.ComponentModel.DataAnnotations;

namespace Orbit.Shared.Contracts;

/// <summary>A systemd service unit on a droplet.</summary>
public sealed record ServiceUnitDto
{
    public string Unit { get; init; } = "";
    public string Load { get; init; } = "";
    public string Active { get; init; } = "";
    public string Sub { get; init; } = "";
    public string Description { get; init; } = "";

    /// <summary>True when this is one of your own / app services (admin-installed or a known web/app/db server), as opposed to stock OS machinery.</summary>
    public bool App { get; init; }

    public bool IsRunning => Active.Equals("active", StringComparison.OrdinalIgnoreCase)
                             && Sub.Equals("running", StringComparison.OrdinalIgnoreCase);
    public bool IsFailed => Active.Equals("failed", StringComparison.OrdinalIgnoreCase)
                            || Sub.Equals("failed", StringComparison.OrdinalIgnoreCase);
}

public sealed class ServiceActionRequest
{
    public string Unit { get; set; } = "";

    /// <summary>start | stop | restart.</summary>
    public string Action { get; set; } = "restart";
}

/// <summary>A web site/vhost discovered on a droplet (nginx).</summary>
public sealed record SiteDto
{
    public string Server { get; init; } = "nginx";
    public string PrimaryDomain { get; init; } = "";
    public IReadOnlyList<string> Domains { get; init; } = [];
    public string Root { get; init; } = "";
    /// <summary>Reverse-proxy upstream, if the site proxies (e.g. http://localhost:5000).</summary>
    public string? ProxyPass { get; init; }
    public string Listen { get; init; } = "";
    public bool Ssl { get; init; }
    public DateTimeOffset? SslExpiresAt { get; init; }
    public string ConfigPath { get; init; } = "";

    public int? SslDaysLeft => SslExpiresAt is { } e ? (int)Math.Floor((e - DateTimeOffset.UtcNow).TotalDays) : null;
}

/// <summary>Output of a log tail command.</summary>
public sealed record LogOutputDto
{
    public string Source { get; init; } = "";
    public string Content { get; init; } = "";
}

/// <summary>Whether the DigitalOcean monitoring agent (do-agent) — which backs the live CPU/RAM/disk graphs — is present on a droplet.</summary>
public sealed record MonitoringStatusDto
{
    public bool Installed { get; init; }
    public bool Running { get; init; }

    public static MonitoringStatusDto Absent { get; } = new();
}

/// <summary>A command run result surfaced to the UI.</summary>
public sealed record CommandResultDto
{
    public int ExitStatus { get; init; }
    public string Output { get; init; } = "";
    public string Error { get; init; } = "";
    public bool Ok => ExitStatus == 0;
}

// ---- Actions: create a site, enable HTTPS ----

public sealed class CreateSiteRequest
{
    [Required] public string Domain { get; set; } = "";
    /// <summary>Extra domains for the same site (space or comma separated), e.g. "www.example.com".</summary>
    public string? Aliases { get; set; }
    /// <summary>"proxy" (reverse proxy to a local port) or "static" (serve files from a folder).</summary>
    public string Mode { get; set; } = "proxy";
    public int? UpstreamPort { get; set; }
    public string? Root { get; set; }
}

public sealed class EnableHttpsRequest
{
    [Required] public string Domain { get; set; } = "";
    [Required, EmailAddress] public string Email { get; set; } = "";
}

public sealed class SiteToggleRequest
{
    [Required] public string ConfigPath { get; set; } = "";
    public bool Enabled { get; set; }
}

/// <summary>A Let's Encrypt certificate managed by certbot on the droplet.</summary>
public sealed record CertDto
{
    public string Name { get; init; } = "";
    public IReadOnlyList<string> Domains { get; init; } = [];
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool Wildcard { get; init; }
    public int? DaysLeft => ExpiresAt is { } e ? (int)Math.Floor((e - DateTimeOffset.UtcNow).TotalDays) : null;
}

public sealed class WildcardHttpsRequest
{
    [Required] public string Domain { get; set; } = "";
    [Required] public string Email { get; set; } = "";
}

public sealed class CertNameRequest
{
    [Required] public string Name { get; set; } = "";
}

public sealed class SiteDeleteRequest
{
    [Required] public string ConfigPath { get; set; } = "";
    /// <summary>Also delete the site's files. For a static site that's the document root; for a proxied site (when RemoveService is set) that's the app service's WorkingDirectory. Only paths under /var/www are ever removed.</summary>
    public bool DeleteFiles { get; set; }
    /// <summary>For a proxied site, also stop, disable and remove the backing systemd app service — otherwise the app keeps running on its port after the nginx site is gone.</summary>
    public bool RemoveService { get; set; }
}

// ---- App service: the systemd unit Orbit creates & runs for a proxied app ----

/// <summary>State of the systemd service backing a proxied site (the app nginx forwards to).</summary>
public sealed record AppServiceStatusDto
{
    public string Name { get; init; } = "";
    public string Unit => $"{Name}.service";
    public bool Exists { get; init; }
    public bool Running { get; init; }
    public bool Enabled { get; init; }
    public bool Failed { get; init; }
    public int? Port { get; init; }
    public string? ExecStart { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }

    public static AppServiceStatusDto None(string name) => new() { Name = name };
}

public sealed class CreateAppServiceRequest
{
    /// <summary>Unit base name; also the system user the app runs as. Lowercase, e.g. "gb-electrical-com".</summary>
    [Required] public string Name { get; set; } = "";
    /// <summary>Folder the app's files live in, e.g. /var/www/gb-electrical.com.</summary>
    [Required] public string WorkingDirectory { get; set; } = "";
    /// <summary>"dotnet", "node" or "binary".</summary>
    [Required] public string Runtime { get; set; } = "dotnet";
    /// <summary>What to run: App.dll (dotnet), server.js (node) or the executable name (binary). Optional for dotnet — auto-detected from *.runtimeconfig.json.</summary>
    public string? Entry { get; set; }
    /// <summary>Loopback port the app listens on — the one nginx proxies to.</summary>
    [Required] public int Port { get; set; }
    /// <summary>Optional extra environment, one KEY=VALUE per line.</summary>
    public string? EnvVars { get; set; }
}

public sealed class AppServiceDeleteRequest
{
    [Required] public string Name { get; set; } = "";
    /// <summary>Also remove the system user and its /var/lib/&lt;name&gt; home. The app's files are always left in place.</summary>
    public bool RemoveUser { get; set; }
}

// ---- Firewall (ufw) ----

public sealed record FirewallRuleDto
{
    public int Number { get; init; }
    public string Raw { get; init; } = "";
}

public sealed record FirewallStatusDto
{
    public bool Installed { get; init; }
    public bool Active { get; init; }
    public IReadOnlyList<FirewallRuleDto> Rules { get; init; } = [];

    public static FirewallStatusDto NotInstalled { get; } = new() { Installed = false };
}

public sealed class AddFirewallRuleRequest
{
    /// <summary>allow | deny</summary>
    public string Action { get; set; } = "allow";
    /// <summary>Port number ("80") or a known service name ("OpenSSH").</summary>
    [Required] public string Port { get; set; } = "";
    /// <summary>tcp | udp | any</summary>
    public string Proto { get; set; } = "tcp";
}

public sealed class FirewallToggleRequest
{
    public bool Enabled { get; set; }
}

// ---- On-box database server (MySQL/MariaDB or PostgreSQL) ----

public sealed record DbServerDto
{
    public string Engine { get; init; } = "none"; // mysql | postgres | none
    public bool Installed { get; init; }
    public bool Running { get; init; }
    public string Version { get; init; } = "";
    public IReadOnlyList<string> Databases { get; init; } = [];
    public IReadOnlyList<string> Users { get; init; } = [];

    public string EngineLabel => Engine switch
    {
        "mysql" => "MySQL / MariaDB",
        "postgres" => "PostgreSQL",
        _ => "None",
    };

    public string ServiceUnit => Engine switch { "mysql" => "mysql", "postgres" => "postgresql", _ => "" };

    public static DbServerDto None { get; } = new() { Engine = "none" };
}

public sealed class DbNameRequest
{
    [Required, MinLength(1)] public string Name { get; set; } = "";
}

/// <summary>A newly created DB user — the generated password is shown once.</summary>
public sealed record CreatedDbUserDto
{
    public string Name { get; init; } = "";
    public string Password { get; init; } = "";
}
