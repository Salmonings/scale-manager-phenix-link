using System.Text.Json;

namespace PhenixScaleSync;

public enum RowStatus { Change, LargeChange, Unchanged, NotInPhenix, UnsupportedUnit, ReadOnly }

public sealed class PlanRow
{
    public required SmPlu Plu { get; init; }
    public PhenixPrice? Phenix { get; init; }
    public RowStatus Status { get; init; }
    public decimal? NewPrice { get; init; }
    public string Note { get; init; } = "";
    /// <summary>Large changes are only written when the user ticks them in the preview.</summary>
    public bool Approved { get; set; }
    public bool WillWrite => Status == RowStatus.Change || (Status == RowStatus.LargeChange && Approved);
}

public sealed class SyncPlan
{
    public DateTime CreatedAt { get; } = DateTime.Now;
    public List<PlanRow> Rows { get; } = [];
    public List<string> Warnings { get; } = [];
    public int PhenixWeighedItems { get; set; }
    public int PhenixPricedItems { get; set; }
    public int PhenixItemsNotOnScales { get; set; }
    public string Summary =>
        $"Scale Manager PLUs: {Rows.Count}. To update: {Rows.Count(r => r.Status == RowStatus.Change)}, " +
        $"large changes needing approval: {Rows.Count(r => r.Status == RowStatus.LargeChange)}, " +
        $"unchanged: {Rows.Count(r => r.Status == RowStatus.Unchanged)}, not in Phenix: {Rows.Count(r => r.Status == RowStatus.NotInPhenix)}, " +
        $"skipped (unit/read-only): {Rows.Count(r => r.Status is RowStatus.UnsupportedUnit or RowStatus.ReadOnly)}. " +
        $"Phenix weighed items: {PhenixWeighedItems} ({PhenixItemsNotOnScales} not on the scales).";
}

public sealed class JournalEntry
{
    public string PluId { get; set; } = "";
    public int PluNo { get; set; }
    public string ItemNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "";
    public decimal OldPrice { get; set; }
    public decimal NewPrice { get; set; }
}

public sealed class Journal
{
    public DateTime At { get; set; }
    public string Kind { get; set; } = "sync";   // sync | undo
    public bool Undone { get; set; }
    public List<JournalEntry> Entries { get; set; } = [];
}

/// <summary>Compares Phenix prices with Scale Manager PLUs, writes the differences, and asks Scale Manager to send them.</summary>
public sealed class SyncEngine(AppConfig cfg)
{
    /// <summary>Tests only: replaces the real "run Scale Manager task" step.</summary>
    internal Func<CancellationToken, Task<SendResult>>? SendOverride { get; set; }

    Task<SendResult> SendAsync(ScaleManagerDb db, IProgress<string>? progress, CancellationToken ct) =>
        SendOverride != null ? SendOverride(ct) : db.SendToScalesAsync(progress, ct);

    static string JournalDir { get { var d = Path.Combine(AppConfig.DataDir, "journal"); Directory.CreateDirectory(d); return d; } }

    /// <summary>Price-unit conversion from a per-kg price. Units not listed here are never touched.</summary>
    static readonly Dictionary<string, decimal> UnitFactor = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KGM"] = 1m, ["100g"] = 0.1m, ["500g"] = 0.5m, ["GRM"] = 0.001m,
    };

    public async Task<SyncPlan> BuildPlanAsync(bool forceFullReload, IProgress<string>? progress, CancellationToken ct)
    {
        var errs = cfg.Validate(forApply: false);
        if (errs.Count > 0) throw new InvalidOperationException(string.Join(" ", errs));

        PriceSnapshot snap;
        using (var client = new PhenixClient(cfg.PhenixHost, cfg.PhenixPort))
        {
            progress?.Report("Logging in to Phenix…");
            await client.LoginAsync(cfg.CompanyId, cfg.BranchId, cfg.PhenixUser, cfg.PhenixPassword, ct);
            try { snap = await new PriceSource(cfg).GetPricesAsync(client, forceFullReload, progress, ct); }
            finally { await client.LogoutAsync(); }
        }

        progress?.Report("Reading Scale Manager PLUs…");
        var plus = await new ScaleManagerDb(cfg).ReadPlusAsync(ct);

        var plan = new SyncPlan { PhenixWeighedItems = snap.WeighedItemCount, PhenixPricedItems = snap.ByCode.Count };
        plan.Warnings.AddRange(snap.Warnings);
        var matched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in plus.OrderBy(p => p.FolderNo).ThenBy(p => p.PluNo))
        {
            var key = cfg.MatchBy == MatchBy.ItemNo ? p.ItemNo.Trim() : p.PluNo.ToString();
            snap.ByCode.TryGetValue(key, out var ph);
            if (ph == null) { plan.Rows.Add(new PlanRow { Plu = p, Status = RowStatus.NotInPhenix }); continue; }
            matched.Add(key);
            if (p.ReadOnly) { plan.Rows.Add(new PlanRow { Plu = p, Phenix = ph, Status = RowStatus.ReadOnly, Note = "PLU is read-only in Scale Manager" }); continue; }
            if (!UnitFactor.TryGetValue(p.PriceUnit, out var factor))
            {
                plan.Rows.Add(new PlanRow { Plu = p, Phenix = ph, Status = RowStatus.UnsupportedUnit, Note = $"price unit {p.PriceUnit} cannot be derived from a per-kg price" });
                continue;
            }
            var newPrice = Math.Round(ph.KgPrice * factor, 4, MidpointRounding.AwayFromZero);
            var oldPrice = p.UnitPrice;
            if (Math.Round(oldPrice, 4, MidpointRounding.AwayFromZero) == newPrice)
            { plan.Rows.Add(new PlanRow { Plu = p, Phenix = ph, Status = RowStatus.Unchanged, NewPrice = newPrice }); continue; }

            bool large = oldPrice <= 0 || Math.Abs(newPrice - oldPrice) / oldPrice * 100m > cfg.LargeChangePercent;
            plan.Rows.Add(new PlanRow
            {
                Plu = p, Phenix = ph, NewPrice = newPrice, Status = large ? RowStatus.LargeChange : RowStatus.Change,
                Note = large ? (oldPrice <= 0 ? "current scale price is 0" : $"change is {Math.Abs(newPrice - oldPrice) / oldPrice * 100m:0.#}% (limit {cfg.LargeChangePercent}%)") : ph.Source,
            });
        }

        // Several PLUs with the same match key (e.g. same item in two departments) are all updated; say so.
        foreach (var g in plan.Rows.Where(r => r.Phenix != null).GroupBy(r => r.Phenix!.Code).Where(g => g.Count() > 1))
            plan.Warnings.Add($"Phenix item {g.Key} matches {g.Count()} PLUs in Scale Manager (PLU {string.Join(", ", g.Select(r => r.Plu.PluNo))}); all of them get the same price.");

        plan.PhenixItemsNotOnScales = snap.ByCode.Keys.Count(k => !matched.Contains(k));
        return plan;
    }

    /// <summary>Writes the approved rows, saves a journal for undo, then asks Scale Manager to send. Returns a human summary.</summary>
    public async Task<string> ApplyAsync(SyncPlan plan, IProgress<string>? progress, CancellationToken ct)
    {
        var errs = cfg.Validate(forApply: true);
        if (errs.Count > 0) throw new InvalidOperationException(string.Join(" ", errs));
        var db = new ScaleManagerDb(cfg);

        var setup = await db.CheckSendSetupAsync(ct);   // fail before writing anything if we could not send afterwards
        if (setup.Count > 0) throw new InvalidOperationException("Not written. " + string.Join(" ", setup));

        var rows = plan.Rows.Where(r => r.WillWrite).ToList();
        if (rows.Count == 0) return "No price changes to write.";

        progress?.Report($"Writing {rows.Count} prices to Scale Manager…");
        await db.ApplyAsync(rows.Select(r => new PriceWrite(r.Plu, r.Plu.UnitPrice, r.NewPrice!.Value)).ToList(), ct);
        foreach (var r in rows)
            Log.Info($"Price PLU {r.Plu.PluNo} item {r.Plu.ItemNo} \"{r.Plu.Name}\" ({r.Plu.PriceUnit}): {r.Plu.UnitPrice:0.####} → {r.NewPrice:0.####}  [Phenix {r.Phenix?.Code}, {r.Phenix?.Source}]");
        SaveJournal(new Journal
        {
            At = DateTime.Now, Kind = "sync",
            Entries = rows.Select(r => new JournalEntry
            { PluId = r.Plu.Id, PluNo = r.Plu.PluNo, ItemNo = r.Plu.ItemNo, Name = r.Plu.Name, Unit = r.Plu.PriceUnit, OldPrice = r.Plu.UnitPrice, NewPrice = r.NewPrice!.Value }).ToList(),
        });

        var send = await SendAsync(db, progress, ct);
        var msg = $"{rows.Count} prices written to Scale Manager. {send.Message}";
        if (send.Result == 1) Log.Info(msg); else Log.Warn(msg);
        return msg;
    }

    /// <summary>Puts back the prices from the most recent sync that has not been undone, then sends to the scales.</summary>
    public async Task<string> UndoLastAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var errs = cfg.Validate(forApply: true);
        if (errs.Count > 0) throw new InvalidOperationException(string.Join(" ", errs));
        var (path, j) = LastUndoable() ?? throw new InvalidOperationException("There is no sync to undo.");
        var db = new ScaleManagerDb(cfg);
        var setup = await db.CheckSendSetupAsync(ct);
        if (setup.Count > 0) throw new InvalidOperationException("Not undone. " + string.Join(" ", setup));

        var current = (await db.ReadPlusAsync(ct)).ToDictionary(p => p.Id);
        var writes = new List<PriceWrite>();
        foreach (var e in j.Entries)
        {
            if (!current.TryGetValue(e.PluId, out var p))
                throw new InvalidOperationException($"PLU {e.PluNo} no longer exists in Scale Manager; undo cancelled, nothing written.");
            if (p.UnitPrice != e.NewPrice || p.PriceUnit != e.Unit)
                throw new InvalidOperationException($"PLU {e.PluNo} price was changed again after that sync ({p.UnitPrice:0.####} {p.PriceUnit}); undo cancelled, nothing written.");
            writes.Add(new PriceWrite(p, e.NewPrice, e.OldPrice));
        }
        progress?.Report($"Restoring {writes.Count} prices…");
        await db.ApplyAsync(writes, ct);
        j.Undone = true;
        File.WriteAllText(path, JsonSerializer.Serialize(j, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var w in writes) Log.Info($"Undo PLU {w.Plu.PluNo} item {w.Plu.ItemNo}: {w.OldPrice:0.####} → {w.NewPrice:0.####}");
        var send = await SendAsync(db, progress, ct);
        return $"Undid the sync of {j.At:yyyy-MM-dd HH:mm}: {writes.Count} prices restored. {send.Message}";
    }

    public static string? LastUndoableDescription() =>
        LastUndoable() is { } x ? $"{x.j.At:yyyy-MM-dd HH:mm} ({x.j.Entries.Count} prices)" : null;

    static (string path, Journal j)? LastUndoable()
    {
        // Only the most recent sync can be undone (older ones may have been overwritten by it).
        var newest = Directory.GetFiles(JournalDir, "sync_*.json").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault();
        if (newest == null) return null;
        try
        {
            var j = JsonSerializer.Deserialize<Journal>(File.ReadAllText(newest));
            return j != null && !j.Undone && j.Entries.Count > 0 ? (newest, j) : null;
        }
        catch { return null; }
    }

    static void SaveJournal(Journal j)
    {
        try
        {
            File.WriteAllText(Path.Combine(JournalDir, $"sync_{j.At:yyyyMMdd_HHmmss_fff}.json"),
                JsonSerializer.Serialize(j, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Error("Could not save the undo journal (prices are also in Scale Manager's price change log): " + ex.Message); }
    }
}
