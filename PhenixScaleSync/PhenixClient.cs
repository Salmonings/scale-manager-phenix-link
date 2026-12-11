using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace PhenixScaleSync;

public sealed class PhenixException(string message) : Exception(message);

/// <summary>
/// Read-only client for the Phenix DataSnap REST API (http://host:8282/api/rest/TPhenixApi/...).
/// Only GET calls are made: list companies/branches, login, read items, read branch prices, logout.
/// </summary>
public sealed class PhenixClient : IDisposable
{
    // Fixed app-level credential used by the Phenix LAN apps (see PHENIX_API_NOTES.md). Not the ERP login.
    const string BasicUser = "emenuapi";
    const string BasicPass = "n4!t6UJnl-L";

    readonly HttpClient _http;
    readonly string _base;
    string _session = "";
    (int company, int branch, string user, string pass)? _login;

    public PhenixClient(string host, int port)
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BasicUser}:{BasicPass}")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _base = $"http://{host.Trim()}:{port}/api/rest/TPhenixApi";
    }

    string Url(string method, params object[] args)
    {
        var sb = new StringBuilder(_base).Append('/').Append(method);
        foreach (var a in args)
            sb.Append('/').Append(Uri.EscapeDataString(Convert.ToString(a, CultureInfo.InvariantCulture) ?? ""));
        return sb.ToString();
    }

    /// <summary>GET a method; returns result[0]. Re-logs in once if the session expired.</summary>
    public async Task<JsonNode?> CallAsync(string method, object[] args, CancellationToken ct, bool retry = true)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Url(method, args));
        req.Headers.TryAddWithoutValidation("Pragma", _session.Length > 0 ? "dssession=" + _session : "");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        bool expired = body.Contains("SessionExpired") || body.Contains("Session has expired") || body.Contains("Not initialised session");
        if (expired && retry && _login is { } l)
        {
            Log.Warn("Phenix session expired, logging in again.");
            await LoginAsync(l.company, l.branch, l.user, l.pass, ct);
            return await CallAsync(method, args, ct, retry: false);
        }
        if (!resp.IsSuccessStatusCode)
            throw new PhenixException($"{method}: HTTP {(int)resp.StatusCode}: {Trim(body)}");

        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch { throw new PhenixException($"{method}: response is not JSON: {Trim(body)}"); }

        var result = root?["result"] as JsonArray;
        if (result == null || result.Count == 0) return null;
        var payload = result[0];
        // Some methods return the payload as a JSON-encoded string.
        if (payload is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && (s[0] == '{' || s[0] == '['))
        {
            try { payload = JsonNode.Parse(s); } catch { /* keep as string */ }
        }
        if (payload is JsonObject o && o["result"] is JsonValue rv && rv.TryGetValue<string>(out var r) &&
            r.Equals("error", StringComparison.OrdinalIgnoreCase))
            throw new PhenixException($"{method}: {Str(o["value"])} (errorcode {Str(o["errorcode"])})");
        return payload;
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    public async Task<List<(int id, string name)>> CompaniesAsync(CancellationToken ct)
    {
        var p = await CallAsync("CompanyGetlist", [], ct);
        return (p?["companies"] as JsonArray ?? [])
            .Select(c => (Int(c?["companyid"]) ?? -1, Str(c?["companyname"]))).Where(c => c.Item1 >= 0).ToList();
    }

    public async Task<List<(int id, string name)>> BranchesAsync(int companyId, CancellationToken ct)
    {
        var p = await CallAsync("BranchesGetBranchList", [companyId], ct);
        return (p?["branches"] as JsonArray ?? [])
            .Select(b => (Int(b?["branch_id"]) ?? -1, Str(b?["branchname"]))).Where(b => b.Item1 >= 0).ToList();
    }

    public async Task LoginAsync(int company, int branch, string user, string pass, CancellationToken ct)
    {
        _session = "";
        var p = await CallAsync("initialize", [company, branch, user, pass, ""], ct, retry: false);
        var sid = Str(p?["session"]);
        if (sid.Length == 0) throw new PhenixException("Login failed: the server returned no session.");
        _session = sid;
        _login = (company, branch, user, pass);
        try { await CallAsync("SetSessionOption", ["roundresults", "0"], ct, retry: false); }   // turn off server-side rounding
        catch (Exception ex) { Log.Warn("SetSessionOption/roundresults/0 failed: " + ex.Message); }
    }

    public async Task LogoutAsync()
    {
        if (_session.Length == 0) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Url("logout"));
            req.Headers.TryAddWithoutValidation("Pragma", "dssession=" + _session);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var _ = await _http.SendAsync(req, cts.Token);
        }
        catch { /* best effort */ }
        _session = "";
    }

    public void Dispose() => _http.Dispose();

    // --- JSON helpers (Phenix sends numbers sometimes as strings) ---

    public static string Str(JsonNode? n)
    {
        if (n is not JsonValue v) return "";
        if (v.TryGetValue<string>(out var s)) return s;
        return n.ToJsonString().Trim('"');
    }

    public static int? Int(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d)) return (int)d;
        return int.TryParse(Str(n), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d)) return (long)d;
        return long.TryParse(Str(n), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static decimal? Dec(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var m)) return m;
        if (v.TryGetValue<double>(out var d)) return (decimal)d;
        return decimal.TryParse(Str(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }
}
