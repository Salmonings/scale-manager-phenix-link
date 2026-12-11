using Npgsql;
using PhenixScaleSync;

// End-to-end test against a real Phenix server (read-only) and a TEST COPY of the Scale Manager database.
// Never point PST_SM_CONN at the live "scalemanager" database: this test writes prices.
//
// Env: PST_PHENIX_HOST, PST_COMPANY, PST_BRANCH, PST_PHENIX_USER, PST_PHENIX_PASS, PST_SM_CONN, PST_SM_PASS
// The test DB must contain the T-A … T-H PLUs and task 901 (see README "Testing").

static string Env(string k) => Environment.GetEnvironmentVariable(k) ?? throw new Exception($"Set {k}");

var conn = Env("PST_SM_CONN");
if (!conn.Contains("phenixtest", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Refusing: PST_SM_CONN must point at a *phenixtest* database."); return 2; }

var dataDir = Path.Combine(Path.GetTempPath(), "PhenixScaleSyncTest");
Directory.CreateDirectory(dataDir);
foreach (var f in Directory.GetFiles(Path.Combine(dataDir), "sync_*.json", SearchOption.AllDirectories)) File.Delete(f);
Environment.SetEnvironmentVariable("PHENIXSCALESYNC_DATADIR", dataDir);

var cfg = new AppConfig
{
    PhenixHost = Env("PST_PHENIX_HOST"), CompanyId = int.Parse(Env("PST_COMPANY")), BranchId = int.Parse(Env("PST_BRANCH")),
    PhenixUser = Env("PST_PHENIX_USER"), ScaleManagerConnectionString = conn, SendTaskNo = 901, SmUser = "admin",
    MatchBy = MatchBy.ItemNo, LargeChangePercent = 30,
};
cfg.PhenixPassword = Env("PST_PHENIX_PASS");
cfg.SmPassword = Env("PST_SM_PASS");

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }
var progress = new Progress<string>(_ => { });
var ct = CancellationToken.None;
int sends = 0;
SyncEngine NewEngine(AppConfig c) => new(c) { SendOverride = _ => { sends++; return Task.FromResult(new SendResult(true, true, 1, "fake send ok")); } };

async Task<decimal> Price(string id)
{
    await using var c = new NpgsqlConnection(conn); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand("select unit_price_a from t_plu where id=@i", c); cmd.Parameters.AddWithValue("i", id);
    return (decimal)(await cmd.ExecuteScalarAsync())!;
}
async Task<long> Scalar(string sql)
{
    await using var c = new NpgsqlConnection(conn); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync());
}
async Task Exec(string sql)
{
    await using var c = new NpgsqlConnection(conn); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c); await cmd.ExecuteNonQueryAsync();
}

// Reset the test rows to their starting prices.
await Exec("update t_plu set unit_price_a = case id when 'T-A' then 250 when 'T-B' then 25.5 when 'T-C' then 200 when 'T-D' then 5 when 'T-E' then 0.5 when 'T-F' then 10 when 'T-G' then 900 when 'T-H' then 950 end where id like 'T-%'");
await Exec("delete from t_plu_change_log where operator = 'PhenixSync'");

// --- 1. Setup checks
var db = new ScaleManagerDb(cfg);
Check((await db.CheckSendSetupAsync(ct)).Count == 0, "send setup check passes with task 901 + correct password");
var bad = cfg.Clone(); bad.SmPassword = "wrong";
Check((await new ScaleManagerDb(bad).CheckSendSetupAsync(ct)).Any(p => p.Contains("password")), "wrong Scale Manager password is reported");
var bad2 = cfg.Clone(); bad2.SendTaskNo = 902;
Check((await new ScaleManagerDb(bad2).CheckSendSetupAsync(ct)).Any(p => p.Contains("no task number 902")), "missing task is reported");

// --- 2. Plan (full load first run, then incremental)
var t0 = DateTime.Now;
var plan = await NewEngine(cfg).BuildPlanAsync(forceFullReload: false, progress, ct);
Console.WriteLine($"      plan built in {(DateTime.Now - t0).TotalSeconds:0}s: {plan.Summary}");
PlanRow R(SyncPlan p, string id) => p.Rows.Single(r => r.Plu.Id == id);
Check(plan.PhenixWeighedItems > 1000, $"Phenix weighed items loaded ({plan.PhenixWeighedItems})");
Check(R(plan, "T-A").Status == RowStatus.Change && R(plan, "T-A").NewPrice == 255m, "A: 250 → 255 KGM is a normal change");
Check(R(plan, "T-B").Status == RowStatus.Unchanged && R(plan, "T-B").NewPrice == 25.5m, "B: 100g price 25.5 for 255/kg is unchanged");
Check(R(plan, "T-C").Status == RowStatus.LargeChange && R(plan, "T-C").NewPrice == 385m, "C: 200 → 385 is a large change");
Check(R(plan, "T-D").Status == RowStatus.UnsupportedUnit, "D: PCS unit is skipped");
Check(R(plan, "T-E").Status == RowStatus.LargeChange && R(plan, "T-E").NewPrice == 0.8m, "E: GRM price derived as kilo/1000 = 0.8 (large change)");
Check(R(plan, "T-F").Status == RowStatus.NotInPhenix, "F: unknown item is left alone");
Check(R(plan, "T-G").Status == RowStatus.ReadOnly, "G: read-only PLU is skipped");
Check(R(plan, "T-H").Status == RowStatus.Change && R(plan, "T-H").NewPrice == 960m, "H: 950 → 960 normal change");
Check(plan.Warnings.Any(w => w.Contains("100448") && w.Contains("2 PLUs")), "warning: one Phenix item matches 2 PLUs");
Check(plan.Warnings.Any(w => w.StartsWith("100126") && w.Contains("gram price")), "warning: kilo/gram price mismatch for 100126");

t0 = DateTime.Now;
var plan2 = await NewEngine(cfg).BuildPlanAsync(false, progress, ct);
Check((DateTime.Now - t0).TotalSeconds < 60, $"second plan uses incremental changes ({(DateTime.Now - t0).TotalSeconds:0}s)");
Check(R(plan2, "T-A").NewPrice == 255m, "incremental plan gives the same prices");

// --- 3. Apply: only normal changes are written
var msg = await NewEngine(cfg).ApplyAsync(plan2, progress, ct);
Console.WriteLine("      " + msg);
Check(await Price("T-A") == 255m && await Price("T-H") == 960m, "A and H written");
Check(await Price("T-C") == 200m && await Price("T-E") == 0.5m, "large changes C and E NOT written without approval");
Check(await Price("T-B") == 25.5m && await Price("T-D") == 5m && await Price("T-F") == 10m && await Price("T-G") == 900m, "other PLUs untouched");
Check(await Scalar("select count(*) from t_plu_change_log where operator='PhenixSync'") == 2, "2 rows in Scale Manager price change log");
Check(await Scalar("select count(*) from t_plu_change_log where operator='PhenixSync' and plu_no=1149 and unit_price_before=250 and unit_price_now=255 and price_unit_now='KGM' and change_type=1") == 1, "change log row for A is correct");
Check(sends == 1, "send to scales called once");

// --- 4. Approving a large change
var plan3 = await NewEngine(cfg).BuildPlanAsync(false, progress, ct);
Check(plan3.Rows.Count(r => r.Status == RowStatus.Change) == 0, "after apply, no normal changes remain");
R(plan3, "T-C").Approved = true;
await NewEngine(cfg).ApplyAsync(plan3, progress, ct);
Check(await Price("T-C") == 385m && await Price("T-E") == 0.5m, "approved C written, unapproved E not");

// --- 5. Undo the last sync
Check(SyncEngine.LastUndoableDescription()?.Contains("1 prices") == true, "undo offers the last sync (1 price)");
await NewEngine(cfg).UndoLastAsync(progress, ct);
Check(await Price("T-C") == 200m && await Price("T-A") == 255m, "undo restored C only");
Check(SyncEngine.LastUndoableDescription() == null, "nothing more to undo");

// --- 6. Conflict: PLU changed in Scale Manager between preview and apply → nothing written
await Exec("update t_plu set unit_price_a = case id when 'T-A' then 250 else 950 end where id in ('T-A','T-H')");   // both stale again
var plan4 = await NewEngine(cfg).BuildPlanAsync(false, progress, ct);
Check(R(plan4, "T-A").Status == RowStatus.Change && R(plan4, "T-H").Status == RowStatus.Change, "conflict setup: A and H are both normal changes");
await Exec("update t_plu set unit_price_a = 951 where id = 'T-H'");             // someone edits H in Scale Manager meanwhile
long logBefore = await Scalar("select count(*) from t_plu_change_log where operator='PhenixSync'");
try { await NewEngine(cfg).ApplyAsync(plan4, progress, ct); Check(false, "conflict raises an error"); }
catch (InvalidOperationException ex) { Check(ex.Message.Contains("Nothing was written"), "conflict raises an error: " + ex.Message); }
Check(await Price("T-A") == 250m && await Price("T-H") == 951m, "conflict: no row written (whole transaction rolled back)");
Check(await Scalar("select count(*) from t_plu_change_log where operator='PhenixSync'") == logBefore, "conflict: no change-log rows added");

// --- 7. Match by PLU number instead of item number
var byPlu = cfg.Clone(); byPlu.MatchBy = MatchBy.PluNo;
var plan5 = await NewEngine(byPlu).BuildPlanAsync(false, progress, ct);
Check(plan5.Rows.Where(r => r.Plu.Id.StartsWith("T-")).All(r => r.Status == RowStatus.NotInPhenix), "match by PLU number: 3–4 digit PLUs do not match 6-digit codes");

// --- 7b. Match by PLU number + 100000: same key as the item number whenever item = 100000 + PLU
var byOffset = cfg.Clone(); byOffset.MatchBy = MatchBy.PluPlusOffset; byOffset.PluOffset = 100000;
Check(byOffset.PhenixCodeFor(1149, "x") == "101149" && byOffset.PhenixCodeFor(7, "") == "100007", "PLU + 100000 key: 1149 → 101149, 7 → 100007");
var plan5b = await NewEngine(byOffset).BuildPlanAsync(false, progress, ct);
var plan5i = await NewEngine(cfg).BuildPlanAsync(false, progress, ct);
var aligned = plan5i.Rows.Where(r => r.Plu.ItemNo.Trim() == (100000L + r.Plu.PluNo).ToString()).ToList();
Check(aligned.All(r => plan5b.Rows.Single(o => o.Plu.Id == r.Plu.Id).Status == r.Status), $"PLU + 100000 matches like item number where item = 100000 + PLU ({aligned.Count} PLUs)");

// --- 8. Refuses to apply when the send task is not usable (nothing written)
await Exec("update t_plu set unit_price_a = 250 where id = 'T-A'");
var plan6 = await NewEngine(cfg).BuildPlanAsync(false, progress, ct);
try { await NewEngine(bad2).ApplyAsync(plan6, progress, ct); Check(false, "apply refused without a send task"); }
catch (InvalidOperationException ex) { Check(ex.Message.StartsWith("Not written."), "apply refused without a send task"); }
Check(await Price("T-A") == 250m, "nothing written when the send task is missing");

Console.WriteLine(failures == 0 ? "\nALL TESTS PASSED" : $"\n{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;
