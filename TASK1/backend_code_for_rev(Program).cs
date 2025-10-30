using Microsoft.AspNetCore.DataProtection;
using Minio;
using Minio.DataModel.Args;
using Minio.Exceptions;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BionicProAuth;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(p =>
                p.WithOrigins("http://localhost:3000", "https://localhost:3000")
                 .AllowAnyHeader()
                 .AllowAnyMethod()
                 .AllowCredentials());
        });

        var sess = new SessionOptions
        {
            CookieName = "bpa.sid",
            Secure     = (Env("COOKIE_SECURE","false") == "true"),
            SameSite   = Env("COOKIE_SAMESITE","Strict"),
            TtlMinutes = int.TryParse(Environment.GetEnvironmentVariable("SESSION_TTL_MIN"), out var m) ? m : 60
        };
        builder.Services.AddSingleton(new SessionOptionsAccessor(sess));

        var kc = new KeycloakOptions
        {
            InternalBaseUrl = Env("KEYCLOAK_URL","http://keycloak:8080/"),
            PublicBaseUrl   = Env("KEYCLOAK_PUBLIC_URL","http://localhost:8080/"),
            Realm           = Env("KEYCLOAK_REALM","reports-realm"),
            ClientId        = Env("KEYCLOAK_CLIENT_ID","bionicpro-auth"),
            ClientSecret    = Env("KEYCLOAK_CLIENT_SECRET","CHANGE_ME")
        };
        builder.Services.AddSingleton(new KeycloakOptionsAccessor(kc));

        var chCfg = new ClickHouseConfig(
            Url:      Env("CH_URL","http://clickhouse:8123"),
            Db:       Env("CH_DB","default"),
            User:     Env("CH_USER","airflow"),
            Password: Env("CH_PASSWORD","airflow")
        );
        builder.Services.AddSingleton(chCfg);

        var s3 = new S3Options
        {
            Endpoint    = Env("S3_ENDPOINT","http://minio:9000"),
            AccessKey   = Env("S3_ACCESS_KEY","minioadmin"),
            SecretKey   = Env("S3_SECRET_KEY","minioadmin"),
            Bucket      = Env("S3_BUCKET","bionic-reports"),
            Region      = Env("S3_REGION","us-east-1"),
            UseSSL      = (Env("S3_USE_SSL","false") == "true"),
            Prefix      = Env("S3_PREFIX","reports"),
            VersionKey  = Env("S3_VERSION_KEY","mart/version.txt"),
            CdnBaseUrl  = Env("CDN_BASE_URL","http://localhost:8088"),
            AdminToken  = Env("ADMIN_TOKEN","supersecret")
        };
        builder.Services.AddSingleton(s3);

        builder.Services.AddDataProtection();
        builder.Services.AddHttpClient("kc");
        builder.Services.AddHttpClient("ch");

        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddSingleton<PendingAuthStore>();
        builder.Services.AddSingleton<ConsentStore>();
        builder.Services.AddSingleton<ProfileStore>();
        builder.Services.AddScoped<KeycloakAuthService>();
        builder.Services.AddScoped<ClickHouseClient>();
        builder.Services.AddSingleton<S3Client>();

        var app = builder.Build();
        app.UseCors();

        app.MapGet("/debug/s3/ping", async (S3Client s3c, S3Options o, ILogger<Program> log) =>
        {
            try
            {
                await s3c.EnsureBucketAsync(o.Bucket);
                await s3c.PutTextAsync(o.Bucket, "health/ping.txt", "ok", "text/plain");
                return Results.Ok(new { ok = true, endpoint = o.Endpoint, bucket = o.Bucket });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "S3 ping failed");
                return Results.Problem("S3 ping failed: " + ex.Message, statusCode: 500);
            }
        });

        app.MapGet("/debug/s3/list", async (S3Client s3c, S3Options o) =>
        {
            var keys = await s3c.ListAsync(o.Bucket, prefix: TrimSlashes(o.Prefix), max: 200);
            return Results.Ok(keys);
        });

        app.MapGet("/auth/login", (HttpRequest http, KeycloakOptionsAccessor kcAcc, PendingAuthStore store) =>
        {
            var kcOpt = kcAcc.Options;
            var redirectUri = "http://localhost:8000/auth/callback";
            var (state, verifier) = store.New();
            var challenge = Sha256Base64Url(verifier);
            var idp = http.Query["provider"].ToString();

            var authUrl =
                $"{kcOpt.AuthEndpoint}" +
                $"?client_id={Uri.EscapeDataString(kcOpt.ClientId)}" +
                $"&response_type=code" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&scope=openid%20profile%20email" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                $"&code_challenge_method=S256";

            if (!string.IsNullOrWhiteSpace(idp))
                authUrl += $"&kc_idp_hint={Uri.EscapeDataString(idp)}";

            return Results.Redirect(authUrl);
        });

        app.MapGet("/auth/callback", async (HttpRequest req, HttpResponse resp,
                                            KeycloakAuthService auth, PendingAuthStore store,
                                            SessionStore session, SessionOptionsAccessor soAcc) =>
        {
            var code  = req.Query["code"].ToString();
            var state = req.Query["state"].ToString();
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
                return Results.BadRequest("Missing code/state");

            var verifier = store.Take(state);
            if (verifier is null)
                return Results.BadRequest("Invalid or expired state");

            var redirectUri = "http://localhost:8000/auth/callback";

            try
            {
                var (access, refreshEnc, exp) = await auth.ExchangeCodeAsync(code, redirectUri, verifier);
                var sid = session.NewSid();
                session.Put(sid, refreshEnc, access, exp);
                SetCookie(resp, soAcc.Options, sid);
                return Results.Redirect("http://localhost:3000");
            }
            catch (Exception ex)
            {
                resp.StatusCode = 502;
                await resp.WriteAsync("Keycloak token exchange failed: " + ex.Message);
                return Results.Empty;
            }
        });

        app.MapPost("/auth/logout", (SessionStore store, SessionOptionsAccessor soAcc, HttpRequest req, HttpResponse resp, ConsentStore cons, ProfileStore profs) =>
        {
            if (req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid))
            {
                store.Delete(sid);
                cons.DeleteBySid(sid);
                profs.DeleteBySid(sid);
            }
            resp.Cookies.Delete(soAcc.Options.CookieName, new CookieOptions { Path = "/" });
            return Results.Json(new { ok = true });
        });

        app.MapGet("/auth/me", (HttpRequest req, SessionStore store, SessionOptionsAccessor soAcc) =>
        {
            if (!req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid)) return Results.Unauthorized();
            var rec = store.Get(sid);
            if (rec is null) return Results.Unauthorized();
            var user = ParseJwt(rec.AccessToken);
            if (user is null) return Results.Unauthorized();
            return Results.Ok(user);
        });

        app.MapPost("/admin/mart/version", async (HttpRequest req, S3Client s3c, S3Options s3o) =>
        {
            var token = req.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (token != s3o.AdminToken) return Results.Unauthorized();

            var ver = req.Query["v"].ToString();
            if (string.IsNullOrWhiteSpace(ver))
                return Results.BadRequest("query ?v=ISO8601_UTC is required");

            await s3c.EnsureBucketAsync(s3o.Bucket);
            await s3c.PutTextAsync(s3o.Bucket, s3o.VersionKey, ver, "text/plain");
            return Results.Ok(new { version = ver });
        });

        app.MapPost("/admin/reports/force", async (HttpRequest req, ClickHouseClient ch, S3Client s3c, S3Options s3o, ILogger<Program> log) =>
        {
            var token = req.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (token != s3o.AdminToken) return Results.Unauthorized();

            var userId = req.Query["user_id"].ToString();
            if (string.IsNullOrWhiteSpace(userId)) return Results.BadRequest("query ?user_id=... is required");

            var version = await s3c.TryGetTextAsync(s3o.Bucket, s3o.VersionKey)
                          ?? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:00:00Z");
            await s3c.EnsureBucketAsync(s3o.Bucket);

            var key = $"{TrimSlashes(s3o.Prefix)}/{version}/{userId}.json";
            var row = await ch.QuerySingle(@"
                SELECT
                    user_id, full_name, email, segment, product_model, last_ordered_at,
                    active_prosthesis, fittings_count_30d, tune_sessions_90d, last_tune_ts,
                    events_cnt_24h, latency_p95_24h, signal_quality_avg_24h,
                    battery_avg_soc_24h, realtime_enabled_share, last_fw_version, last_event_ts
                FROM mart_user_report
                WHERE user_id = {user_id:String}
                LIMIT 1",
                new Dictionary<string, object?> { ["user_id"] = userId });

            if (row is null) return Results.NotFound(new { message = "report not found in mart", user_id = userId });

            var json = JsonSerializer.Serialize(row);
            log.LogInformation("S3 PUT {Bucket}/{Key}", s3o.Bucket, key);
            await s3c.PutTextAsync(s3o.Bucket, key, json, "application/json");

            var url = $"{s3o.CdnBaseUrl.TrimEnd('/')}/{key}";
            return Results.Ok(new { url, user_id = userId, version });
        });

   
        app.MapGet("/reports", async (SessionStore store,
                                      SessionOptionsAccessor soAcc,
                                      KeycloakAuthService auth,
                                      ClickHouseClient ch,
                                      S3Client s3c,
                                      S3Options s3o,
                                      HttpRequest req,
                                      HttpResponse resp,
                                      ILogger<Program> log) =>
        {
            if (!req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid))
                return Results.Unauthorized();

            var rec = store.Get(sid);
            if (rec is null) return Results.Unauthorized();

            if (DateTimeOffset.UtcNow >= rec.AccessExp)
            {
                var (a, r, e) = await auth.RefreshAccessAsync(rec.RefreshEnc);
                rec = rec with { AccessToken = a, RefreshEnc = r, AccessExp = e };
                store.Put(sid, rec.RefreshEnc, rec.AccessToken, rec.AccessExp);
            }

            var newSid = store.Rotate(sid);
            if (newSid is null) return Results.Unauthorized();
            SetCookie(resp, soAcc.Options, newSid);
            resp.Headers["X-Session-Id"] = newSid;

            var user = ParseJwt(rec.AccessToken);
            var userId = user?.PreferredUsername ?? user?.Sub;
            if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();

            var version = await s3c.TryGetTextAsync(s3o.Bucket, s3o.VersionKey);
            if (string.IsNullOrWhiteSpace(version))
            {
                version = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:00:00Z");
                await s3c.EnsureBucketAsync(s3o.Bucket);
                await s3c.PutTextAsync(s3o.Bucket, s3o.VersionKey, version, "text/plain");
            }

            var key = $"{TrimSlashes(s3o.Prefix)}/{version}/{userId}.json";

            if (await s3c.ExistsAsync(s3o.Bucket, key))
            {
                var url = $"{s3o.CdnBaseUrl.TrimEnd('/')}/{key}";
                log.LogInformation("S3 HIT {Bucket}/{Key}", s3o.Bucket, key);
                return Results.Ok(new { url, cached = true, version, user_id = userId });
            }

            var row = await ch.QuerySingle(@"
                SELECT
                    user_id, full_name, email, segment, product_model, last_ordered_at,
                    active_prosthesis, fittings_count_30d, tune_sessions_90d, last_tune_ts,
                    events_cnt_24h, latency_p95_24h, signal_quality_avg_24h,
                    battery_avg_soc_24h, realtime_enabled_share, last_fw_version, last_event_ts
                FROM mart_user_report
                WHERE user_id = {user_id:String}
                LIMIT 1",
                new Dictionary<string, object?> { ["user_id"] = userId });

            if (row is null) return Results.NotFound(new { message = "report not found" });

            var json = JsonSerializer.Serialize(row);
            await s3c.EnsureBucketAsync(s3o.Bucket);
            log.LogInformation("S3 MISS → PUT {Bucket}/{Key}", s3o.Bucket, key);
            await s3c.PutTextAsync(s3o.Bucket, key, json, "application/json");

            var cdnUrl = $"{s3o.CdnBaseUrl.TrimEnd('/')}/{key}";
            return Results.Ok(new { url = cdnUrl, cached = false, version, user_id = userId });
        });

      
        app.MapGet("/me/consent", (SessionStore sessStore, SessionOptionsAccessor soAcc, ConsentStore cons, HttpRequest req) =>
        {
            if (!req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid))
                return Results.Json(new { consent = false });
            return Results.Json(new { consent = cons.HasConsent(sid) });
        });

        app.MapPost("/me/consent", async (SessionStore sessStore, SessionOptionsAccessor soAcc,
                                          ConsentStore cons, ProfileStore profiles,
                                          KeycloakOptionsAccessor kcAcc, HttpRequest req) =>
        {
            if (!req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid))
                return Results.Unauthorized();

            var rec = sessStore.Get(sid);
            if (rec is null) return Results.Unauthorized();

            var kc = kcAcc.Options;
            var url = $"{kc.InternalBaseUrl.TrimEnd('/')}/realms/{kc.Realm}/broker/yandex/token";
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rec.AccessToken);
            var res = await http.GetAsync(url);
            var raw = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) return Results.Problem($"Keycloak broker token error {res.StatusCode}: {raw}", statusCode: 502);

            string? yandexToken = TryExtractAccessToken(raw);
            if (yandexToken is null) { try { yandexToken = JsonDocument.Parse(raw).RootElement.GetProperty("access_token").GetString(); } catch { } }
            if (string.IsNullOrEmpty(yandexToken)) return Results.Problem("Cannot parse Yandex access_token", statusCode: 502);

            var yi = new HttpRequestMessage(HttpMethod.Get, "https://login.yandex.ru/info?format=json");
            yi.Headers.Authorization = new AuthenticationHeaderValue("OAuth", yandexToken);
            var yres = await http.SendAsync(yi);
            var yraw = await yres.Content.ReadAsStringAsync();
            if (!yres.IsSuccessStatusCode) return Results.Problem($"Yandex info error {yres.StatusCode}: {yraw}", statusCode: 502);

            profiles.Save(sid, yraw);
            cons.SetConsent(sid, true);
            return Results.Json(new { saved = true });
        });

        app.MapGet("/me/profile", (SessionStore sessStore, SessionOptionsAccessor soAcc, ProfileStore profiles, HttpRequest req) =>
        {
            if (!req.Cookies.TryGetValue(soAcc.Options.CookieName, out var sid))
                return Results.Unauthorized();
            var json = profiles.Get(sid);
            if (json is null) return Results.NotFound();
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.Run();
    }

    private static string Env(string key, string def) =>
        (Environment.GetEnvironmentVariable(key) ?? def).Trim();

    private static string TrimSlashes(string s) => s.Trim().Trim('/');

    private static string Sha256Base64Url(string input)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.ASCII.GetBytes(input));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string? TryExtractAccessToken(string payload)
    {
        foreach (var p in payload.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 2 && kv[0] == "access_token")
                return Uri.UnescapeDataString(kv[1]);
        }
        return null;
    }

    private static void SetCookie(HttpResponse resp, SessionOptions so, string sid)
    {
        var same = so.SameSite.ToLowerInvariant() switch
        {
            "none" => SameSiteMode.None,
            "lax"  => SameSiteMode.Lax,
            _      => SameSiteMode.Strict
        };
        resp.Cookies.Append(so.CookieName, sid, new CookieOptions
        {
            HttpOnly = true,
            Secure   = so.Secure,
            SameSite = same,
            MaxAge   = TimeSpan.FromMinutes(so.TtlMinutes),
            Path     = "/"
        });
    }

    private static JwtUser? ParseJwt(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return null;
            string Pad(string s) => s + new string('=', (4 - s.Length % 4) % 4);
            var payload = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[1]).Replace('-', '+').Replace('_', '/')));
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string? Get(string name) => root.TryGetProperty(name, out var v) ? v.GetString() : null;
            return new JwtUser { Sub = Get("sub"), PreferredUsername = Get("preferred_username"), Email = Get("email"), Name = Get("name") };
        }
        catch { return null; }
    }
}

public class SessionOptions
{
    public string CookieName { get; set; } = "bpa.sid";
    public bool Secure { get; set; } = false;
    public string SameSite { get; set; } = "Strict";
    public int TtlMinutes { get; set; } = 60;
}
public class SessionOptionsAccessor
{
    public SessionOptions Options { get; }
    public SessionOptionsAccessor(SessionOptions options) => Options = options;
}

public class KeycloakOptions
{
    public string InternalBaseUrl { get; set; } = "http://keycloak:8080/";
    public string PublicBaseUrl   { get; set; } = "http://localhost:8080/";
    public string Realm { get; set; } = "reports-realm";
    public string ClientId { get; set; } = "bionicpro-auth";
    public string ClientSecret { get; set; } = "CHANGE_ME";
    public string TokenEndpoint => $"{InternalBaseUrl.TrimEnd('/')}/realms/{Realm}/protocol/openid-connect/token";
    public string AuthEndpoint  => $"{PublicBaseUrl.TrimEnd('/')}/realms/{Realm}/protocol/openid-connect/auth";
}
public class KeycloakOptionsAccessor
{
    public KeycloakOptions Options { get; }
    public KeycloakOptionsAccessor(KeycloakOptions options) => Options = options;
}

public record SessionRecord(byte[] RefreshEnc, string AccessToken, DateTimeOffset AccessExp);
public class SessionStore
{
    private readonly Dictionary<string, SessionRecord> _data = new();
    private readonly object _lock = new();
    public string NewSid() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public void Put(string sid, byte[] refreshEnc, string access, DateTimeOffset accessExp)
    { lock (_lock) { _data[sid] = new SessionRecord(refreshEnc, access, accessExp); } }
    public SessionRecord? Get(string sid)
    { lock (_lock) { return _data.TryGetValue(sid, out var v) ? v : null; } }
    public void Delete(string sid) { lock (_lock) { _data.Remove(sid); } }
    public string? Rotate(string oldSid)
    {
        lock (_lock)
        {
            if (!_data.TryGetValue(oldSid, out var v)) return null;
            var newSid = NewSid();
            _data[newSid] = v;
            _data.Remove(oldSid);
            return newSid;
        }
    }
}

public class PendingAuthStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (string Verifier, DateTimeOffset Exp)> _map = new();
    public (string State, string Verifier) New(int ttlSeconds = 300)
    {
        string state = Base64Url(RandomNumberGenerator.GetBytes(32));
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        lock (_lock) { _map[state] = (verifier, DateTimeOffset.UtcNow.AddSeconds(ttlSeconds)); }
        return (state, verifier);
    }
    public string? Take(string state)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(state, out var v))
            {
                _map.Remove(state);
                if (DateTimeOffset.UtcNow <= v.Exp) return v.Verifier;
            }
            return null;
        }
    }
    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public class ConsentStore
{
    private readonly HashSet<string> _sids = new();
    private readonly object _lock = new();
    public bool HasConsent(string sid) { lock (_lock) return _sids.Contains(sid); }
    public void SetConsent(string sid, bool value)
    { lock (_lock) { if (value) _sids.Add(sid); else _sids.Remove(sid); } }
    public void DeleteBySid(string sid) { lock (_lock) _sids.Remove(sid); }
}

public class ProfileStore
{
    private readonly Dictionary<string, string> _profiles = new(); // raw json by sid
    private readonly object _lock = new();
    public void Save(string sid, string rawJson) { lock (_lock) _profiles[sid] = rawJson; }
    public string? Get(string sid) { lock (_lock) return _profiles.TryGetValue(sid, out var j) ? j : null; }
    public void DeleteBySid(string sid) { lock (_lock) _profiles.Remove(sid); }
}

public class KeycloakAuthService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly IDataProtector _protector;
    private readonly KeycloakOptions _kc;

    public KeycloakAuthService(IHttpClientFactory httpFactory, IDataProtectionProvider dp, KeycloakOptionsAccessor kcAccessor)
    {
        _httpFactory = httpFactory;
        _protector = dp.CreateProtector("bpa.refresh");
        _kc = kcAccessor.Options;
    }

    public async Task<(string access, byte[] refreshEnc, DateTimeOffset accessExp)>
        ExchangeCodeAsync(string code, string redirectUri, string codeVerifier)
    {
        var client = _httpFactory.CreateClient("kc");
        var dict = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = _kc.ClientId,
            ["client_secret"] = _kc.ClientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier
        };
        var resp = await client.PostAsync(_kc.TokenEndpoint, new FormUrlEncodedContent(dict));
        var json = await EnsureOk(resp);

        var access = json.GetProperty("access_token").GetString()!;
        var refresh = json.GetProperty("refresh_token").GetString()!;
        var expiresIn = json.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 120;
        var expAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn - 5);
        var enc = _protector.Protect(Encoding.UTF8.GetBytes(refresh));
        return (access, enc, expAt);
    }

    public async Task<(string access, byte[] refreshEnc, DateTimeOffset accessExp)>
        RefreshAccessAsync(byte[] refreshEnc)
    {
        var client = _httpFactory.CreateClient("kc");
        var refresh = Encoding.UTF8.GetString(_protector.Unprotect(refreshEnc));

        var dict = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _kc.ClientId,
            ["client_secret"] = _kc.ClientSecret,
            ["refresh_token"] = refresh
        };
        var resp = await client.PostAsync(_kc.TokenEndpoint, new FormUrlEncodedContent(dict));
        var json = await EnsureOk(resp);

        var access = json.GetProperty("access_token").GetString()!;
        var newRefresh = json.TryGetProperty("refresh_token", out var r) ? r.GetString()! : refresh;
        var expiresIn = json.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 120;
        var expAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn - 5);
        var enc = _protector.Protect(Encoding.UTF8.GetBytes(newRefresh));
        return (access, enc, expAt);
    }

    private static async Task<JsonElement> EnsureOk(HttpResponseMessage resp)
    {
        var payload = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Keycloak {resp.StatusCode}: {payload}");
        return JsonDocument.Parse(payload).RootElement;
    }
}

public record JwtUser
{
    public string? Sub { get; init; }
    public string? PreferredUsername { get; init; }
    public string? Email { get; init; }
    public string? Name { get; init; }
}

public record ClickHouseConfig(string Url, string Db, string User, string Password);

public class ClickHouseClient
{
    private readonly IHttpClientFactory _http;
    private readonly ClickHouseConfig _cfg;
    public ClickHouseClient(IHttpClientFactory http, ClickHouseConfig cfg) { _http = http; _cfg = cfg; }

    public async Task<Dictionary<string, object?>?> QuerySingle(string sql, IDictionary<string, object?> args)
    {
        foreach (var kv in args)
        {
            var placeholder = "{" + kv.Key + ":String}";
            if (sql.Contains(placeholder))
            {
                var val = kv.Value?.ToString() ?? "";
                var escaped = val.Replace("\\", "\\\\").Replace("'", "\\'");
                sql = sql.Replace(placeholder, $"'{escaped}'");
            }
        }

        var url = $"{_cfg.Url}/?user={Uri.EscapeDataString(_cfg.User)}&password={Uri.EscapeDataString(_cfg.Password)}&database={Uri.EscapeDataString(_cfg.Db)}&query={Uri.EscapeDataString(sql)}&default_format=JSONEachRow";
        using var client = _http.CreateClient("ch");
        client.Timeout = TimeSpan.FromSeconds(15);
        var resp = await client.GetAsync(url);
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"ClickHouse {resp.StatusCode}: {text}");

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var row = JsonSerializer.Deserialize<Dictionary<string, object?>>(lines[0], new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        return row;
    }
}

// ==================== S3/MinIO ====================
public class S3Options
{
    public string Endpoint   { get; set; } = "http://minio:9000";
    public string AccessKey  { get; set; } = "minioadmin";
    public string SecretKey  { get; set; } = "minioadmin";
    public string Bucket     { get; set; } = "bionic-reports";
    public string Region     { get; set; } = "us-east-1";
    public bool   UseSSL     { get; set; } = false;
    public string Prefix     { get; set; } = "reports";
    public string VersionKey { get; set; } = "mart/version.txt";
    public string CdnBaseUrl { get; set; } = "http://localhost:8088";
    public string AdminToken { get; set; } = "supersecret";
}

public class S3Client
{
    private readonly IMinioClient _minio;
    private readonly S3Options _opt;

    public S3Client(S3Options opt)
    {
        _opt = opt;
        var ep = new Uri(opt.Endpoint);
        var builder = new MinioClient().WithEndpoint(ep.Host, ep.Port).WithCredentials(opt.AccessKey, opt.SecretKey);
        if (_opt.UseSSL) builder = builder.WithSSL();
        _minio = builder.Build();
    }

    public async Task EnsureBucketAsync(string bucket)
    {
        var exists = await _minio.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucket));
        if (!exists)
            await _minio.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket));
    }

    public async Task<bool> ExistsAsync(string bucket, string key)
    {
        try
        {
            await _minio.StatObjectAsync(new StatObjectArgs().WithBucket(bucket).WithObject(key));
            return true;
        }
        catch (MinioException) { return false; }
    }

    public async Task PutTextAsync(string bucket, string key, string text, string contentType)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await _minio.PutObjectAsync(new PutObjectArgs()
            .WithBucket(bucket)
            .WithObject(key)
            .WithStreamData(ms)
            .WithObjectSize(ms.Length)
            .WithContentType(contentType));
    }

    public async Task<string?> TryGetTextAsync(string bucket, string key)
    {
        try
        {
            using var ms = new MemoryStream();
            await _minio.GetObjectAsync(new GetObjectArgs().WithBucket(bucket).WithObject(key).WithCallbackStream(s => s.CopyTo(ms)));
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (MinioException) { return null; }
    }

    public async Task<List<string>> ListAsync(string bucket, string? prefix = null, int max = 100)
    {
        var keys = new List<string>();
        var args = new ListObjectsArgs().WithBucket(bucket).WithRecursive(true);
        if (!string.IsNullOrWhiteSpace(prefix)) args = args.WithPrefix(prefix);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var item in _minio.ListObjectsEnumAsync(args, cts.Token))
        {
            if (!item.IsDir && item.Key is not null) keys.Add(item.Key);
            if (keys.Count >= max) break;
        }
        return keys;
    }
}
