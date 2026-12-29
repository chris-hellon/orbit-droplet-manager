using System.Globalization;
using Orbit.Core.Providers;
using Orbit.Shared;
using Orbit.Shared.Contracts;

namespace Orbit.Core.Services;

// SSL certificate management: list / renew / delete certbot certs, and issue a wildcard cert
// (apex + *.apex) over the DNS-01 challenge using the account's DigitalOcean token.
public sealed partial class DropletManagementService
{
    public async Task<IReadOnlyList<CertDto>> ListCertsAsync(long dropletId, CancellationToken ct = default)
    {
        var host = await ResolveHostAsync(dropletId, ct);
        var result = await ssh.RunAsync(host,
            "command -v certbot >/dev/null 2>&1 || { echo 'NO_CERTBOT'; exit 0; }\n" +
            "certbot certificates 2>/dev/null", ct);
        return result.Output.Contains("NO_CERTBOT") ? [] : ParseCerts(result.Output);
    }

    // Parse `certbot certificates` human output into structured certs. Each block starts with
    // "Certificate Name:", followed by "Domains:" and "Expiry Date:".
    private static IReadOnlyList<CertDto> ParseCerts(string output)
    {
        var certs = new List<CertDto>();
        string? name = null;
        var domains = new List<string>();
        DateTimeOffset? expiry = null;

        void Flush()
        {
            if (name is null) return;
            certs.Add(new CertDto
            {
                Name = name,
                Domains = domains.ToArray(),
                ExpiresAt = expiry,
                Wildcard = domains.Any(d => d.StartsWith("*.", StringComparison.Ordinal)),
            });
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Certificate Name:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                name = line["Certificate Name:".Length..].Trim();
                domains = [];
                expiry = null;
            }
            else if (line.StartsWith("Domains:", StringComparison.OrdinalIgnoreCase))
            {
                domains = line["Domains:".Length..]
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
            }
            else if (line.StartsWith("Expiry Date:", StringComparison.OrdinalIgnoreCase))
            {
                var v = line["Expiry Date:".Length..].Trim();
                var cut = v.IndexOf(" (", StringComparison.Ordinal);
                if (cut > 0) v = v[..cut];
                if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    expiry = dt;
            }
        }
        Flush();
        return certs;
    }

    public async Task<CommandResultDto> RenewCertAsync(long dropletId, string certName, CancellationToken ct = default)
    {
        if (!IsValidCertName(certName)) throw new ProviderException("Invalid certificate name.", 400);
        var host = await ResolveHostAsync(dropletId, ct);
        var result = await ssh.RunAsync(host, $"certbot renew --cert-name {certName} --non-interactive 2>&1", ct);
        if (result.ExitStatus == 0) await activity.RecordAsync("cert", $"Renewed certificate {certName}", dropletId, "success", ct);
        return ToCommandResult(result);
    }

    public async Task<CommandResultDto> DeleteCertAsync(long dropletId, string certName, CancellationToken ct = default)
    {
        if (!IsValidCertName(certName)) throw new ProviderException("Invalid certificate name.", 400);
        var host = await ResolveHostAsync(dropletId, ct);
        var result = await ssh.RunAsync(host, $"certbot delete --cert-name {certName} --non-interactive 2>&1", ct);
        if (result.ExitStatus == 0) await activity.RecordAsync("cert", $"Deleted certificate {certName}", dropletId, "success", ct);
        return ToCommandResult(result);
    }

    public async Task<CommandResultDto> EnableWildcardHttpsAsync(long dropletId, string domain, string email, CancellationToken ct = default)
    {
        domain = (domain ?? "").Trim().ToLowerInvariant();
        email = (email ?? "").Trim();
        if (!HostnameRegex().IsMatch(domain)) throw new ProviderException("Enter a valid domain name.", 400);
        if (domain.StartsWith("*.", StringComparison.Ordinal))
            throw new ProviderException("Enter the base domain (e.g. example.com), not the wildcard form.", 400);
        if (!email.Contains('@') || email.Any(char.IsWhiteSpace))
            throw new ProviderException("Enter a valid email for Let's Encrypt notices.", 400);

        var token = await connections.GetTokenAsync(ProviderType.DigitalOcean, ct);
        if (string.IsNullOrWhiteSpace(token))
            throw new ProviderException("No DigitalOcean token is configured.", 400);
        // DO tokens are opaque alphanumerics; reject anything with shell-significant characters so it
        // is safe to inline into the credentials file write below (and never appears in a process list).
        if (token.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-')))
            throw new ProviderException("The stored DigitalOcean token has an unexpected format.", 400);

        var host = await ResolveHostAsync(dropletId, ct);
        var command =
            "command -v certbot >/dev/null 2>&1 || { echo 'certbot is not installed on this droplet. Install it (e.g. apt install certbot) and try again.'; exit 1; }\n" +
            // Wildcards require the DNS-01 challenge, which needs the DigitalOcean DNS plugin.
            "if ! certbot plugins 2>/dev/null | grep -q dns-digitalocean; then\n" +
            "  snap install certbot-dns-digitalocean 2>/dev/null || apt-get install -y python3-certbot-dns-digitalocean 2>/dev/null || true\n" +
            "  snap set certbot trust-plugin-with-root=ok 2>/dev/null || true\n" +
            "fi\n" +
            "certbot plugins 2>/dev/null | grep -q dns-digitalocean || { echo 'Could not install the certbot DigitalOcean DNS plugin. Install python3-certbot-dns-digitalocean (or the snap) and retry.'; exit 1; }\n" +
            // Root-only credentials file for certbot. Written with printf (never echoed) so the token
            // does not surface in output or in a process list.
            "install -d -m 700 /root/.secrets/certbot\n" +
            $"umask 077; printf 'dns_digitalocean_token = %s\\n' '{token}' > /root/.secrets/certbot/digitalocean.ini\n" +
            "chmod 600 /root/.secrets/certbot/digitalocean.ini\n" +
            $"certbot certonly --dns-digitalocean --dns-digitalocean-credentials /root/.secrets/certbot/digitalocean.ini --dns-digitalocean-propagation-seconds 60 -d {domain} -d '*.{domain}' --non-interactive --agree-tos -m {email} 2>&1\n" +
            // Best-effort: wire the new wildcard cert into any nginx vhost it covers.
            $"certbot install --nginx --cert-name {domain} --non-interactive --redirect 2>&1 || true\n";

        var result = await ssh.RunAsync(host, command, ct);
        if (result.ExitStatus == 0) await activity.RecordAsync("site", $"Enabled wildcard HTTPS for {domain}", dropletId, "success", ct);
        return ToCommandResult(result);
    }

    private static bool IsValidCertName(string name) => !string.IsNullOrWhiteSpace(name) && PortOrServiceRegexName(name);
}
