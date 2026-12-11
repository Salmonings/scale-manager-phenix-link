using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhenixScaleSync;

/// <summary>How a Scale Manager PLU finds its Phenix item.</summary>
/// <remarks>Values are saved by name in config.json, so new ones go at the end.</remarks>
public enum MatchBy
{
    /// <summary>PLU item number = Phenix code.</summary>
    ItemNo,
    /// <summary>PLU number = Phenix code.</summary>
    PluNo,
    /// <summary>PLU number + <see cref="AppConfig.PluOffset"/> = Phenix code (e.g. PLU 1149 → item 101149).</summary>
    PluPlusOffset,
}

/// <summary>All settings, saved as JSON under %ProgramData%\PhenixScaleSync. Passwords are DPAPI-protected (machine scope).</summary>
public sealed class AppConfig
{
    // Phenix
    public string PhenixHost { get; set; } = "";
    public int PhenixPort { get; set; } = 8282;
    public int CompanyId { get; set; } = -1;
    public string CompanyName { get; set; } = "";
    public int BranchId { get; set; } = -1;
    public string BranchName { get; set; } = "";
    public string PhenixUser { get; set; } = "";
    public string PhenixPasswordProtected { get; set; } = "";

    // Which Phenix items are weighed items
    public string BarcodePattern { get; set; } = @"^\d{6}$";
    public string KiloUnitName { get; set; } = "كيلو";

    // Scale Manager
    public string ScaleManagerDir { get; set; } = @"C:\Program Files (x86)\Scale Manager";
    public string ScaleManagerConnectionString { get; set; } = "";   // empty = read from Scale Manager.exe.config
    public MatchBy MatchBy { get; set; } = MatchBy.PluPlusOffset;
    public int PluOffset { get; set; } = 100000;                    // used by MatchBy.PluPlusOffset
    public int SendTaskNo { get; set; } = 0;
    public string SmUser { get; set; } = "admin";
    public string SmPasswordProtected { get; set; } = "";
    public int SendResultTimeoutMinutes { get; set; } = 15;

    // Safety
    public decimal LargeChangePercent { get; set; } = 30m;

    // Automatic sync
    public bool AutoSync { get; set; } = false;
    public int AutoSyncMinutes { get; set; } = 10;
    public int FullReloadHours { get; set; } = 24;

    [JsonIgnore] public string PhenixPassword { get => Unprotect(PhenixPasswordProtected); set => PhenixPasswordProtected = Protect(value); }
    [JsonIgnore] public string SmPassword { get => Unprotect(SmPasswordProtected); set => SmPasswordProtected = Protect(value); }

    public static string DataDir
    {
        get
        {
            var d = Environment.GetEnvironmentVariable("PHENIXSCALESYNC_DATADIR") is { Length: > 0 } over ? over
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhenixScaleSync");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    static string ConfigPath => Path.Combine(DataDir, "config.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Json) ?? new AppConfig();
        }
        catch (Exception ex) { Log.Error("Could not read settings, using defaults: " + ex.Message); }
        return new AppConfig();
    }

    public void Save()
    {
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, ConfigPath, true);
    }

    public AppConfig Clone() => JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, Json), Json)!;

    /// <summary>Settings problems that block a sync. Empty list = OK.</summary>
    public List<string> Validate(bool forApply)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(PhenixHost)) e.Add("Phenix server address is empty.");
        if (CompanyId < 0) e.Add("Choose a Phenix company.");
        if (BranchId < 0) e.Add("Choose a Phenix branch.");
        if (string.IsNullOrWhiteSpace(PhenixUser)) e.Add("Phenix username is empty.");
        try { _ = new System.Text.RegularExpressions.Regex(BarcodePattern); } catch { e.Add("Barcode pattern is not a valid regular expression."); }
        if (string.IsNullOrWhiteSpace(KiloUnitName)) e.Add("Kilo unit name is empty.");
        if (LargeChangePercent <= 0) e.Add("Large-change percent must be above 0.");
        if (MatchBy == MatchBy.PluPlusOffset && PluOffset < 0) e.Add("PLU offset must not be negative.");
        if (forApply)
        {
            if (SendTaskNo <= 0) e.Add("Scale Manager send task number is not set.");
            if (string.IsNullOrWhiteSpace(SmUser)) e.Add("Scale Manager username is empty.");
            foreach (var bad in new[] { "-U", "-P", "-T", "-K", "-u", "-p", "-t", "-k" })
                if (SmPassword.Contains(bad) || SmUser.Contains(bad))
                    e.Add($"Scale Manager username/password must not contain \"{bad}\" (ShellCommand.exe cannot parse it).");
            if (SmPassword.Contains(' ') || SmUser.Contains(' ')) e.Add("Scale Manager username/password must not contain spaces (ShellCommand.exe cannot parse it).");
        }
        return e;
    }

    /// <summary>The Phenix code a PLU should match under the current <see cref="MatchBy"/> setting.</summary>
    public string PhenixCodeFor(int pluNo, string itemNo) => MatchBy switch
    {
        MatchBy.ItemNo => itemNo.Trim(),
        MatchBy.PluNo => pluNo.ToString(),
        MatchBy.PluPlusOffset => ((long)PluOffset + pluNo).ToString(),
        _ => throw new InvalidOperationException($"Unknown match mode {MatchBy}."),
    };

    static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var b = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(b);
    }

    static string Unprotect(string prot)
    {
        if (string.IsNullOrEmpty(prot)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(prot), null, DataProtectionScope.LocalMachine)); }
        catch { return ""; }
    }
}
