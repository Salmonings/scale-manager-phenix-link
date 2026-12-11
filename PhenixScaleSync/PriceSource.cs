using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhenixScaleSync;

public sealed class CachedUnit
{
    public int UtId { get; set; }
    public string Name { get; set; } = "";
    public decimal Equal { get; set; }
    public decimal SellPrice { get; set; }
}

public sealed class CachedItem
{
    public int MatId { get; set; }
    public string Code { get; set; } = "";     // Material_BarCode (the scale item code)
    public string Name { get; set; } = "";
    public int? CurId { get; set; }
    public List<CachedUnit> Units { get; set; } = [];
}

sealed class ItemCache
{
    public string Key { get; set; } = "";
    public long Cursor { get; set; }
    public DateTime FullLoadedAt { get; set; }
    public Dictionary<int, CachedItem> Items { get; set; } = [];
}

/// <summary>One weighed item's price per kg, ready to compare with the scales.</summary>
public sealed record PhenixPrice(string Code, int MatId, string Name, decimal KgPrice, string Source);

public sealed class PriceSnapshot
{
    public Dictionary<string, PhenixPrice> ByCode { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];
    public int WeighedItemCount { get; set; }
}

/// <summary>
/// Keeps a local cache of Phenix weighed items. First run downloads every item (slow: ~165 pages);
/// later runs ask only for changes since the last cursor. A full reload happens every FullReloadHours as a safety net.
/// </summary>
public sealed class PriceSource(AppConfig cfg)
{
    static string CachePath => Path.Combine(AppConfig.DataDir, "phenix_items_cache.json");

    string CacheKey => $"{cfg.PhenixHost.Trim().ToLowerInvariant()}:{cfg.PhenixPort}|c{cfg.CompanyId}|{cfg.BarcodePattern}|{cfg.KiloUnitName.Trim()}";

    public async Task<PriceSnapshot> GetPricesAsync(PhenixClient client, bool forceFull, IProgress<string>? progress, CancellationToken ct)
    {
        var rx = new Regex(cfg.BarcodePattern);
        var kilo = cfg.KiloUnitName.Trim();
        bool IsWeighed(CachedItem it) => rx.IsMatch(it.Code) && it.Units.Any(u => u.Name == kilo);

        var cache = LoadCache();
        bool full = forceFull || cache == null || cache.Key != CacheKey ||
                    DateTime.Now - cache.FullLoadedAt > TimeSpan.FromHours(Math.Max(1, cfg.FullReloadHours));

        if (full)
        {
            cache = new ItemCache { Key = CacheKey, FullLoadedAt = DateTime.Now };
            int page = 1, pageCount = 1;
            long? firstCursor = null;
            do
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Downloading Phenix items: page {page}/{pageCount}…");
                var p = await client.CallAsync("ItemsGetAllList", [0, page], ct);
                var batch = p?["items"] as JsonArray ?? [];
                pageCount = Math.Max(1, PhenixClient.Int(p?["pagecount"]) ?? 1);
                // Use the cursor of the FIRST page: changes made while paging are picked up by the next incremental call.
                firstCursor ??= PhenixClient.Long(p?["max_trnlg_id"]);
                foreach (var n in batch)
                    if (Parse(n) is { } it && IsWeighed(it)) cache.Items[it.MatId] = it;
                if (batch.Count == 0) break;
                page++;
            } while (page <= pageCount);
            cache.Cursor = firstCursor ?? throw new PhenixException("ItemsGetAllList returned no max_trnlg_id cursor.");
            Log.Info($"Full Phenix item load done: {cache.Items.Count} weighed items, cursor {cache.Cursor}.");
        }
        else
        {
            progress?.Report("Fetching Phenix item changes…");
            var ch = await client.CallAsync("ItemsGetChanges", [cache!.Cursor], ct)
                     ?? throw new PhenixException("ItemsGetChanges returned nothing.");
            int up = 0, del = 0;
            foreach (var key in new[] { "added", "edited" })
                foreach (var n in ch[key] as JsonArray ?? [])
                {
                    if (Parse(n) is not { } it) continue;
                    if (IsWeighed(it)) { cache.Items[it.MatId] = it; up++; }
                    else if (cache.Items.Remove(it.MatId)) del++;
                }
            foreach (var n in ch["deleted"] as JsonArray ?? [])
                if (int.TryParse(PhenixClient.Str(n?["val"]), out var id) && cache.Items.Remove(id)) del++;
            var newCursor = PhenixClient.Long(ch["max_trnlg_id"]) ?? throw new PhenixException("ItemsGetChanges returned no max_trnlg_id.");
            if (up + del > 0) Log.Info($"Phenix changes: {up} weighed items added/updated, {del} removed (cursor {cache.Cursor} → {newCursor}).");
            cache.Cursor = newCursor;
        }

        // Branch price overrides are re-read on every sync (small table, and its changes may not move the item cursor).
        progress?.Report("Reading branch prices…");
        var overrides = new Dictionary<(int mat, int ut), (decimal? price, int? cur)>();
        var rows = await client.CallAsync("TableQuery", ["branch_matprice", $"brp_brid = {cfg.BranchId}"], ct) as JsonArray ?? [];
        foreach (var r in rows)
        {
            if (r == null) continue;
            var mat = PhenixClient.Int(r["brp_matid"]); var ut = PhenixClient.Int(r["brp_utid"]);
            if (mat is null || ut is null) continue;
            overrides[(mat.Value, ut.Value)] = (PhenixClient.Dec(r["brp_sellprice"]), PhenixClient.Int(r["brp_curid"]));
        }

        SaveCache(cache);
        return Build(cache, overrides, kilo);
    }

    PriceSnapshot Build(ItemCache cache, Dictionary<(int mat, int ut), (decimal? price, int? cur)> overrides, string kilo)
    {
        var snap = new PriceSnapshot { WeighedItemCount = cache.Items.Count };
        var dupCodes = cache.Items.Values.GroupBy(i => i.Code).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var code in dupCodes)
            snap.Warnings.Add($"Code {code} is used by more than one Phenix item ({string.Join(", ", cache.Items.Values.Where(i => i.Code == code).Select(i => i.MatId))}); skipped.");

        foreach (var it in cache.Items.Values.OrderBy(i => i.Code, StringComparer.Ordinal))
        {
            if (dupCodes.Contains(it.Code)) continue;
            var kiloUnits = it.Units.Where(u => u.Name == kilo).ToList();
            if (kiloUnits.Count != 1) { snap.Warnings.Add($"{it.Code} {it.Name}: has {kiloUnits.Count} \"{kilo}\" units; skipped."); continue; }
            var ku = kiloUnits[0];

            decimal price = ku.SellPrice; string source = "item price";
            if (overrides.TryGetValue((it.MatId, ku.UtId), out var ov) && ov.price is > 0)
            {
                if (ov.cur is not null && it.CurId is not null && ov.cur != it.CurId)
                { snap.Warnings.Add($"{it.Code} {it.Name}: branch price is in another currency (cur {ov.cur} vs {it.CurId}); skipped."); continue; }
                price = ov.price.Value; source = $"branch {cfg.BranchId} price";
            }
            else if (it.Units.Any(u => u.UtId != ku.UtId && overrides.TryGetValue((it.MatId, u.UtId), out var o2) && o2.price is > 0))
            { snap.Warnings.Add($"{it.Code} {it.Name}: branch overrides another unit's price but not \"{kilo}\"; skipped (fix the branch price in Phenix)."); continue; }

            if (price <= 0) { snap.Warnings.Add($"{it.Code} {it.Name}: price per kg is {price}; skipped."); continue; }

            // Informational: kilo price should equal gram price × 1000 (when a 1-gram unit exists).
            var gram = it.Units.FirstOrDefault(u => u.UtId != ku.UtId && u.Equal > 0 && ku.Equal / u.Equal == 1000m);
            if (gram != null && source == "item price" && Math.Abs(gram.SellPrice * 1000m - ku.SellPrice) > 0.01m)
                snap.Warnings.Add($"{it.Code} {it.Name}: kilo price {ku.SellPrice} ≠ gram price × 1000 ({gram.SellPrice * 1000m}). Using the kilo price.");

            snap.ByCode[it.Code] = new PhenixPrice(it.Code, it.MatId, it.Name, price, source);
        }
        return snap;
    }

    static CachedItem? Parse(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var id = PhenixClient.Int(o["Material_id"]);
        if (id is null) return null;
        var it = new CachedItem
        {
            MatId = id.Value,
            Code = PhenixClient.Str(o["Material_BarCode"]).Trim(),
            Name = PhenixClient.Str(o["Material_aname"]).Trim(),
            CurId = PhenixClient.Int(o["Cur_Id"]),
        };
        if (it.Name.Length == 0) it.Name = PhenixClient.Str(o["Material_ename"]).Trim();
        foreach (var u in o["Funits"] as JsonArray ?? [])
        {
            if (u == null) continue;
            var utId = PhenixClient.Int(u["Ut_Id"]);
            if (utId is null) continue;
            it.Units.Add(new CachedUnit
            {
                UtId = utId.Value,
                Name = PhenixClient.Str(u["Ut_Name"]).Trim(),
                Equal = PhenixClient.Dec(u["Ut_Equal"]) ?? 0,
                SellPrice = PhenixClient.Dec(u["Ut_Sell_Price"]) ?? 0,
            });
        }
        return it;
    }

    static ItemCache? LoadCache()
    {
        try { return File.Exists(CachePath) ? JsonSerializer.Deserialize<ItemCache>(File.ReadAllText(CachePath)) : null; }
        catch (Exception ex) { Log.Warn("Item cache unreadable, doing a full reload: " + ex.Message); return null; }
    }

    static void SaveCache(ItemCache c)
    {
        var tmp = CachePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(c));
        File.Move(tmp, CachePath, true);
    }

    public static void ClearCache() { try { File.Delete(CachePath); } catch { } }
}
