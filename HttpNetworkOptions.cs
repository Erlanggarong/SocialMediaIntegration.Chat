// ============================================================
// HttpNetworkOptions — konfigurasi parameterisasi Multi-TLS & Multi-Proxy
// SocialMediaIntegration.Chat / Bank Indonesia (BICARA)
//
// Mendukung 2 prefix environment variable independen:
//   - X_*   : koneksi keluar ke X API (api.x.com, ton.twitter.com, dll.)
//   - CRM_* : koneksi internal ke Dynamics CRM on-premise
//
// Parameter yang didukung (ganti <PREFIX> dengan X atau CRM):
//   <PREFIX>_TLS_PROTOCOL                 : default|auto|tls12|tls13|tls12,tls13|tls11|tls10
//   <PREFIX>_TLS_IGNORE_CERT_ERRORS       : true|false (default: false; khusus uji/CA internal)
//   <PREFIX>_PROXY_MODE                   : auto|system|none|direct|custom
//   <PREFIX>_PROXY_URL                    : http://host:port | https://... | socks5://... | socks4://... | none
//                                           (mendukung kredensial inline http://user:pass@host:port)
//   <PREFIX>_PROXY_USERNAME               : username proxy (mendukung DOMAIN\user)
//   <PREFIX>_PROXY_PASSWORD               : password proxy
//   <PREFIX>_PROXY_DOMAIN                 : domain AD/NTLM proxy (opsional)
//   <PREFIX>_PROXY_AUTH_TYPE              : auto|basic|ntlm|negotiate|digest (default: auto)
//   <PREFIX>_PROXY_USE_DEFAULT_CREDENTIALS: true|false (pakai akun Windows/AD service account)
//   <PREFIX>_PROXY_BYPASS                 : daftar host bypass dipisah koma/titik koma (mis. localhost,*.internal)
//   <PREFIX>_PROXY_BYPASS_LOCAL           : true|false (default: true)
//   <PREFIX>_HTTP_TIMEOUT_SEC             : timeout HTTP dalam detik (default: 60)
//   CRM_BYPASS_PROXY                      : shortcut true|false untuk memaksa koneksi CRM direct (tanpa proxy)
// ============================================================

using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SocialMediaIntegration.Chat;

public enum ProxyMode
{
    System,
    Direct,
    Custom,
}

public sealed class HttpNetworkOptions
{
    public required string Prefix { get; init; }
    public SslProtocols TlsProtocols { get; init; } = SslProtocols.None;
    public string TlsProtocolsRaw { get; init; } = "default (OS)";
    public bool IgnoreCertificateErrors { get; init; }
    public ProxyMode ProxyMode { get; init; } = ProxyMode.System;
    public Uri? ProxyUri { get; init; }
    public string? ProxyUsername { get; init; }
    public string? ProxyPassword { get; init; }
    public string? ProxyDomain { get; init; }
    public string ProxyAuthType { get; init; } = "auto";
    public bool ProxyUseDefaultCredentials { get; init; }
    public bool ProxyBypassLocal { get; init; } = true;
    public IReadOnlyList<string> ProxyBypassList { get; init; } = Array.Empty<string>();
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    public static HttpNetworkOptions ForXApi() => FromEnvironment("X");
    public static HttpNetworkOptions ForCrm() => FromEnvironment("CRM");

    public static HttpNetworkOptions FromEnvironment(string prefix)
    {
        var p = prefix.Trim().ToUpperInvariant();
        string? Env(string suffix) => Environment.GetEnvironmentVariable($"{p}_{suffix}")?.Trim();

        var tlsRaw = Env("TLS_PROTOCOL");
        var tlsProtocols = ParseTlsProtocols(tlsRaw, $"{p}_TLS_PROTOCOL");
        var ignoreCert = ParseBool(Env("TLS_IGNORE_CERT_ERRORS"), defaultValue: false);

        var timeoutSec = 60;
        var timeoutRaw = Env("HTTP_TIMEOUT_SEC");
        if (!string.IsNullOrWhiteSpace(timeoutRaw))
        {
            if (!int.TryParse(timeoutRaw, out timeoutSec) || timeoutSec < 5 || timeoutSec > 600)
                throw new ArgumentException($"{p}_HTTP_TIMEOUT_SEC harus angka antara 5 dan 600 detik (nilai: '{timeoutRaw}').");
        }

        // Shortcut khusus CRM_BYPASS_PROXY=true agar trafik CRM on-prem tidak terseret proxy OS/HTTPS_PROXY.
        var crmBypassShortcut = p == "CRM" && ParseBool(Env("BYPASS_PROXY"), defaultValue: false);

        var modeRaw = Env("PROXY_MODE");
        var urlRaw = Env("PROXY_URL");

        ProxyMode proxyMode;
        Uri? proxyUri = null;
        string? inlineUser = null;
        string? inlinePass = null;

        if (crmBypassShortcut || IsDirectKeyword(modeRaw) || IsDirectKeyword(urlRaw))
        {
            proxyMode = ProxyMode.Direct;
        }
        else if (!string.IsNullOrWhiteSpace(urlRaw))
        {
            proxyMode = ProxyMode.Custom;
            (proxyUri, inlineUser, inlinePass) = ParseProxyUri(urlRaw, $"{p}_PROXY_URL");
        }
        else if (string.Equals(modeRaw, "custom", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{p}_PROXY_MODE=custom membutuhkan {p}_PROXY_URL.");
        }
        else if (string.IsNullOrWhiteSpace(modeRaw) ||
                 string.Equals(modeRaw, "auto", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(modeRaw, "system", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(modeRaw, "default", StringComparison.OrdinalIgnoreCase))
        {
            proxyMode = ProxyMode.System;
        }
        else
        {
            throw new ArgumentException(
                $"{p}_PROXY_MODE tidak valid: '{modeRaw}'. Gunakan: auto, system, none/direct, atau custom.");
        }

        var username = Env("PROXY_USERNAME");
        var password = Environment.GetEnvironmentVariable($"{p}_PROXY_PASSWORD"); // jangan Trim() password
        var domain = Env("PROXY_DOMAIN");

        if (string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(inlineUser))
        {
            username = inlineUser;
            password ??= inlinePass;
        }

        if (!string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(domain))
        {
            var slash = username.IndexOf('\\');
            if (slash > 0 && slash < username.Length - 1)
            {
                domain = username[..slash];
                username = username[(slash + 1)..];
            }
        }

        var authType = NormalizeAuthType(Env("PROXY_AUTH_TYPE"), $"{p}_PROXY_AUTH_TYPE");
        var useDefaultCreds = ParseBool(Env("PROXY_USE_DEFAULT_CREDENTIALS"), defaultValue: false);
        var bypassLocal = ParseBool(Env("PROXY_BYPASS_LOCAL"), defaultValue: true);
        var bypassList = ParseBypassList(Env("PROXY_BYPASS"));

        return new HttpNetworkOptions
        {
            Prefix = p,
            TlsProtocols = tlsProtocols,
            TlsProtocolsRaw = string.IsNullOrWhiteSpace(tlsRaw) ? "default (OS)" : FormatTlsProtocols(tlsProtocols),
            IgnoreCertificateErrors = ignoreCert,
            ProxyMode = proxyMode,
            ProxyUri = proxyUri,
            ProxyUsername = string.IsNullOrWhiteSpace(username) ? null : username,
            ProxyPassword = password,
            ProxyDomain = string.IsNullOrWhiteSpace(domain) ? null : domain,
            ProxyAuthType = authType,
            ProxyUseDefaultCredentials = useDefaultCreds,
            ProxyBypassLocal = bypassLocal,
            ProxyBypassList = bypassList,
            Timeout = TimeSpan.FromSeconds(timeoutSec),
        };
    }

    /// <summary>
    /// Bangun SocketsHttpHandler sesuai konfigurasi Multi-TLS &amp; Multi-Proxy.
    /// Opsional: terima callback tambahan untuk inspeksi sertifikat (mis. perintah check-network).
    /// </summary>
    public SocketsHttpHandler CreateHandler(
        ICredentials? serverCredentials = null,
        bool preAuthenticate = false,
        Action<X509Certificate2?, SslPolicyErrors>? certInspector = null)
    {
        var handler = new SocketsHttpHandler
        {
            PreAuthenticate = preAuthenticate,
        };

        if (serverCredentials is not null)
            handler.Credentials = serverCredentials;

        // 1. Konfigurasi TLS (single maupun multi-TLS, mis. Tls12 | Tls13)
        if (TlsProtocols != SslProtocols.None)
            handler.SslOptions.EnabledSslProtocols = TlsProtocols;

        if (IgnoreCertificateErrors || certInspector is not null)
        {
            if (IgnoreCertificateErrors)
            {
                Console.Error.WriteLine(
                    $"  [peringatan keamanan] {Prefix}_TLS_IGNORE_CERT_ERRORS=true aktif — validasi sertifikat TLS dilewati.");
            }

            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            {
                if (certInspector is not null)
                {
                    var cert2 = cert as X509Certificate2 ?? (cert is not null ? new X509Certificate2(cert) : null);
                    certInspector(cert2, errors);
                }
                return IgnoreCertificateErrors || errors == SslPolicyErrors.None;
            };
        }

        // 2. Konfigurasi Proxy (Direct / System / Custom HTTP, HTTPS, SOCKS4, SOCKS4a, SOCKS5)
        switch (ProxyMode)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                break;

            case ProxyMode.System:
                handler.UseProxy = true;
                var sysCreds = BuildProxyCredentials(proxyUri: null);
                if (sysCreds is not null)
                    handler.DefaultProxyCredentials = sysCreds;
                break;

            case ProxyMode.Custom:
                handler.UseProxy = true;
                var webProxy = new WebProxy(ProxyUri!)
                {
                    BypassProxyOnLocal = ProxyBypassLocal,
                };
                if (ProxyBypassList.Count > 0)
                    webProxy.BypassList = ProxyBypassList.ToArray();

                var customCreds = BuildProxyCredentials(ProxyUri);
                if (customCreds is not null)
                {
                    webProxy.Credentials = customCreds;
                    handler.DefaultProxyCredentials = customCreds;
                }
                else if (ProxyUseDefaultCredentials)
                {
                    webProxy.UseDefaultCredentials = true;
                    handler.DefaultProxyCredentials = CredentialCache.DefaultNetworkCredentials;
                }
                handler.Proxy = webProxy;
                break;
        }

        return handler;
    }

    /// <summary>Buat HttpClient lengkap dengan timeout &amp; handler TLS/Proxy.</summary>
    public HttpClient CreateHttpClient(
        Uri? baseAddress = null,
        ICredentials? serverCredentials = null,
        bool preAuthenticate = false,
        Action<X509Certificate2?, SslPolicyErrors>? certInspector = null)
    {
        var handler = CreateHandler(serverCredentials, preAuthenticate, certInspector);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout,
        };
        if (baseAddress is not null)
            client.BaseAddress = baseAddress;
        return client;
    }

    /// <summary>
    /// Sinkronkan HTTPS_PROXY untuk library native Rust (chat_xdk_ffi.dll pada unlock-pin)
    /// bila X_PROXY_URL diset dan HTTPS_PROXY belum diisi.
    /// </summary>
    public void ApplyProcessEnvForNativeClientIfNeeded()
    {
        if (ProxyMode != ProxyMode.Custom || ProxyUri is null) return;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PROXY")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("https_proxy")))
            return;

        var builder = new UriBuilder(ProxyUri);
        if (!string.IsNullOrWhiteSpace(ProxyUsername))
        {
            var user = string.IsNullOrWhiteSpace(ProxyDomain)
                ? ProxyUsername
                : $"{ProxyDomain}\\{ProxyUsername}";
            builder.UserName = Uri.EscapeDataString(user);
            if (ProxyPassword is not null)
                builder.Password = Uri.EscapeDataString(ProxyPassword);
        }
        Environment.SetEnvironmentVariable("HTTPS_PROXY", builder.Uri.AbsoluteUri);
    }

    /// <summary>Ringkasan aman untuk log (password selalu dimasking).</summary>
    public string Describe()
    {
        var proxyDesc = ProxyMode switch
        {
            ProxyMode.Direct => "direct (bypass proxy)",
            ProxyMode.System => "system/env default" + (ProxyUseDefaultCredentials ? " [auth: Windows AD/default]" :
                !string.IsNullOrWhiteSpace(ProxyUsername) ? $" [auth: {ProxyAuthType}, user: {FormatUser()}]" : ""),
            ProxyMode.Custom => $"{ProxyUri}" +
                (ProxyUseDefaultCredentials ? " [auth: Windows AD/default]" :
                 !string.IsNullOrWhiteSpace(ProxyUsername) ? $" [auth: {ProxyAuthType}, user: {FormatUser()}]" : " [tanpa auth]"),
            _ => ProxyMode.ToString(),
        };

        var certNote = IgnoreCertificateErrors ? ", IgnoreCertErrors=TRUE" : "";
        return $"TLS={TlsProtocolsRaw}{certNote} | Proxy={proxyDesc} | Timeout={(int)Timeout.TotalSeconds}s";
    }

    private string FormatUser() =>
        string.IsNullOrWhiteSpace(ProxyDomain) ? (ProxyUsername ?? "") : $"{ProxyDomain}\\{ProxyUsername}";

    private ICredentials? BuildProxyCredentials(Uri? proxyUri)
    {
        if (ProxyUseDefaultCredentials)
            return CredentialCache.DefaultNetworkCredentials;

        if (string.IsNullOrWhiteSpace(ProxyUsername))
            return null;

        var netCred = string.IsNullOrWhiteSpace(ProxyDomain)
            ? new NetworkCredential(ProxyUsername, ProxyPassword ?? "")
            : new NetworkCredential(ProxyUsername, ProxyPassword ?? "", ProxyDomain);

        if (ProxyAuthType == "auto" || proxyUri is null)
            return netCred;

        // Kunci metode autentikasi spesifik (Basic / NTLM / Negotiate / Digest) via CredentialCache.
        var scheme = ProxyAuthType switch
        {
            "basic" => "Basic",
            "ntlm" => "NTLM",
            "negotiate" => "Negotiate",
            "digest" => "Digest",
            _ => "Basic",
        };
        var cache = new CredentialCache();
        cache.Add(proxyUri, scheme, netCred);
        return cache;
    }

    public static SslProtocols ParseTlsProtocols(string? raw, string envVarName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return SslProtocols.None;

        var result = SslProtocols.None;
        var tokens = raw.Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var norm = token.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
            if (norm is "default" or "auto" or "system" or "os" or "none")
                return SslProtocols.None;

#pragma warning disable SYSLIB0039 // Izinkan konfigurasi eksplisit TLS 1.0/1.1 hanya jika diminta server lama
            SslProtocols flag = norm switch
            {
                "tls12" or "tls1.2" or "1.2" => SslProtocols.Tls12,
                "tls13" or "tls1.3" or "1.3" => SslProtocols.Tls13,
                "tls11" or "tls1.1" or "1.1" => SslProtocols.Tls11,
                "tls10" or "tls1.0" or "tls" or "1.0" => SslProtocols.Tls,
                _ => throw new ArgumentException(
                    $"{envVarName} berisi nilai TLS tidak dikenal: '{token}'. " +
                    "Nilai valid: default, tls12, tls13, tls12,tls13 (atau tls11, tls10)."),
            };
#pragma warning restore SYSLIB0039

            result |= flag;
        }
        return result;
    }

    private static string FormatTlsProtocols(SslProtocols protocols)
    {
        if (protocols == SslProtocols.None) return "default (OS)";
        var parts = new List<string>();
#pragma warning disable SYSLIB0039
        if (protocols.HasFlag(SslProtocols.Tls)) parts.Add("TLS 1.0");
        if (protocols.HasFlag(SslProtocols.Tls11)) parts.Add("TLS 1.1");
#pragma warning restore SYSLIB0039
        if (protocols.HasFlag(SslProtocols.Tls12)) parts.Add("TLS 1.2");
        if (protocols.HasFlag(SslProtocols.Tls13)) parts.Add("TLS 1.3");
        return string.Join(" + ", parts);
    }

    private static (Uri CleanUri, string? User, string? Pass) ParseProxyUri(string raw, string envVarName)
    {
        var candidate = raw.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
            candidate = "http://" + candidate;

        // .NET SocketsHttpHandler memakai skema "socks5://" (DNS remote didukung otomatis);
        // konversi alias curl "socks5h://" agar ramah pengguna.
        if (candidate.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
            candidate = "socks5://" + candidate["socks5h://".Length..];

        // Izinkan backslash DOMAIN\user pada kredensial inline sebelum '@'.
        var schemeEnd = candidate.IndexOf("://", StringComparison.Ordinal);
        var atIdx = candidate.IndexOf('@', schemeEnd + 3);
        var pathIdx = candidate.IndexOf('/', schemeEnd + 3);
        if (atIdx > schemeEnd + 3 && (pathIdx < 0 || atIdx < pathIdx))
        {
            var userInfoPart = candidate[(schemeEnd + 3)..atIdx].Replace("\\", "%5C");
            candidate = candidate[..(schemeEnd + 3)] + userInfoPart + candidate[atIdx..];
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            throw new ArgumentException(
                $"{envVarName} bukan URL proxy valid: '{MaskProxyUrlSecret(raw)}'. Contoh: http://proxy.corp:8080 atau socks5://proxy.corp:1080.");

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
            throw new ArgumentException(
                $"Skema proxy pada {envVarName} tidak didukung: '{uri.Scheme}'. Gunakan http, https, socks4, socks4a, atau socks5.");

        string? user = null;
        string? pass = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colon = uri.UserInfo.IndexOf(':');
            if (colon >= 0)
            {
                user = Uri.UnescapeDataString(uri.UserInfo[..colon]);
                pass = Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
            }
            else
            {
                user = Uri.UnescapeDataString(uri.UserInfo);
            }
        }

        // Bersihkan UserInfo dari URI agar tidak pernah bocor di log/Describe().
        var cleanBuilder = new UriBuilder(uri) { UserName = "", Password = "" };
        return (cleanBuilder.Uri, user, pass);
    }

    private static string NormalizeAuthType(string? raw, string envVarName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "auto";
        var norm = raw.Trim().ToLowerInvariant();
        return norm switch
        {
            "auto" or "basic" or "ntlm" or "negotiate" or "digest" => norm,
            "kerberos" => "negotiate",
            _ => throw new ArgumentException(
                $"{envVarName} tidak valid: '{raw}'. Gunakan: auto, basic, ntlm, negotiate, atau digest."),
        };
    }

    private static IReadOnlyList<string> ParseBypassList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var entry in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0) continue;
            // WebProxy.BypassList memakai regex; ubah wildcard sederhana (*.domain) menjadi regex aman.
            var escaped = System.Text.RegularExpressions.Regex.Escape(trimmed).Replace(@"\*", ".*");
            list.Add(escaped);
        }
        return list;
    }

    private static bool IsDirectKeyword(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        raw.Trim().ToLowerInvariant() is "none" or "direct" or "off" or "false" or "disabled";

    private static string MaskProxyUrlSecret(string raw)
    {
        var at = raw.IndexOf('@');
        if (at < 0) return raw;
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        var start = schemeEnd >= 0 ? schemeEnd + 3 : 0;
        var colon = raw.IndexOf(':', start);
        if (colon >= 0 && colon < at)
            return raw[..(colon + 1)] + "***" + raw[at..];
        return raw;
    }

    private static bool ParseBool(string? raw, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        return raw.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "y" or "on" => true,
            "0" or "false" or "no" or "n" or "off" => false,
            _ => defaultValue,
        };
    }
}
