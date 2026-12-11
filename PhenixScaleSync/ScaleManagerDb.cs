using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Npgsql;
using NpgsqlTypes;

namespace PhenixScaleSync;

public sealed class SmPlu
{
    public string Id { get; init; } = "";
    public int FolderNo { get; init; }
    public string StoreNo { get; init; } = "";
    public int DeptNo { get; init; }
    public int PluNo { get; init; }
    public string ItemNo { get; init; } = "";
    public string Name { get; init; } = "";
    public decimal UnitPrice { get; init; }
    public string PriceUnit { get; init; } = "";
    public short PriceChangeFlag { get; init; }
    public int? CategoryNo { get; init; }
    public int GroupNo { get; init; }
    public bool ReadOnly { get; init; }
}

public sealed record PriceWrite(SmPlu Plu, decimal OldPrice, decimal NewPrice);

public sealed record SendResult(bool Started, bool Finished, int? Result, string Message);

/// <summary>
/// Access to the local Scale Manager database (PostgreSQL) and its ShellCommand.exe.
/// Writes are limited to t_plu.unit_price_a (+ modifier, m_datetime) and t_plu_change_log, in one transaction.
/// </summary>
public sealed class ScaleManagerDb(AppConfig cfg)
{
    public const string Operator = "PhenixSync";

    public string ConnectionString
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(cfg.ScaleManagerConnectionString)) return cfg.ScaleManagerConnectionString;
            var path = Path.Combine(cfg.ScaleManagerDir, "Bin", "Scale Manager.exe.config");
            if (!File.Exists(path)) throw new InvalidOperationException($"Scale Manager config not found: {path}");
            var cs = XDocument.Load(path).Descendants("databaseSettings").Elements("add")
                .FirstOrDefault(e => (string?)e.Attribute("key") == "db.connectionString")?.Attribute("value")?.Value;
            if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("db.connectionString missing in Scale Manager config.");
            return cs;
        }
    }

    async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var b = new NpgsqlConnectionStringBuilder(ConnectionString) { Timeout = 15, CommandTimeout = 120 };
        var c = new NpgsqlConnection(b.ConnectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<List<SmPlu>> ReadPlusAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "select id, folder_no, store_no, dept_no, plu_no, coalesce(item_no,''), name_text_a, unit_price_a, price_unit_a, " +
            "coalesce(price_change_flag_a,0), category_no_a, coalesce(group_no,0), is_readonly from t_plu", c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<SmPlu>();
        while (await r.ReadAsync(ct))
            list.Add(new SmPlu
            {
                Id = r.GetString(0), FolderNo = r.GetInt32(1), StoreNo = r.GetString(2), DeptNo = r.GetInt32(3),
                PluNo = r.GetInt32(4), ItemNo = r.GetString(5), Name = r.GetString(6), UnitPrice = r.GetDecimal(7),
                PriceUnit = r.GetString(8), PriceChangeFlag = r.GetInt16(9), CategoryNo = r.IsDBNull(10) ? null : r.GetInt32(10),
                GroupNo = r.GetInt32(11), ReadOnly = r.GetInt16(12) != 0,
            });
        return list;
    }

    /// <summary>Checks that the configured task can be run by ShellCommand.exe and that the Scale Manager login works.</summary>
    public async Task<List<string>> CheckSendSetupAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        var shell = Path.Combine(cfg.ScaleManagerDir, "Bin", "ShellCommand.exe");
        if (!File.Exists(shell)) problems.Add($"ShellCommand.exe not found at {shell}.");

        await using var c = await OpenAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "select task_name, task_type, is_system, is_scheduled, is_enabled, delete_flag, coalesce(is_finished,0), task_source " +
            "from t_task where task_no = @n", c))
        {
            cmd.Parameters.AddWithValue("n", cfg.SendTaskNo);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) problems.Add($"Scale Manager has no task number {cfg.SendTaskNo}.");
            else
            {
                var name = r.IsDBNull(0) ? "" : r.GetString(0);
                string t = $"Task {cfg.SendTaskNo} \"{name}\"";
                if (r.GetString(1) != "GROUP_TASK") problems.Add($"{t} is not a normal (group) task.");
                if (r.GetInt16(2) != 0) problems.Add($"{t} is a system task.");
                if (r.GetInt16(3) != 1) problems.Add($"{t} is not a scheduled task. Create it as a scheduled task (for example daily).");
                if (r.GetInt16(4) != 1) problems.Add($"{t} is disabled.");
                if (r.GetInt16(5) != 0) problems.Add($"{t} is deleted.");
                if (Convert.ToInt32(r.GetValue(6)) != 0) problems.Add($"{t} is finished (its schedule has ended).");
                if (r.GetInt32(7) != 2) problems.Add($"{t} was not created as a manual scheduled task (task_source={r.GetInt32(7)}).");
            }
        }

        await using (var cmd = new NpgsqlCommand(
            "select u.login_pwd, coalesce(r.access_all_b,0), " +
            "exists(select 1 from t_role_page p where p.role_id = u.role_id_b and p.page_id = 'P7000F50') " +
            "from t_user u left join t_role r on r.id = u.role_id_b where u.login_name = @u", c))
        {
            cmd.Parameters.AddWithValue("u", cfg.SmUser);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) problems.Add($"Scale Manager user \"{cfg.SmUser}\" does not exist.");
            else
            {
                var md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(cfg.SmPassword))).ToLowerInvariant();
                if (!string.Equals(r.IsDBNull(0) ? "" : r.GetString(0), md5, StringComparison.Ordinal))
                    problems.Add($"Scale Manager password for \"{cfg.SmUser}\" is wrong.");
                if (Convert.ToInt32(r.GetValue(1)) != 1 && !r.GetBoolean(2))
                    problems.Add($"Scale Manager user \"{cfg.SmUser}\" has no permission to run tasks.");
            }
        }
        return problems;
    }

    /// <summary>
    /// Writes all price changes in one transaction. Each UPDATE only succeeds if the PLU still has the price and unit
    /// we read; if any row changed meanwhile, everything is rolled back.
    /// </summary>
    public async Task ApplyAsync(IReadOnlyList<PriceWrite> writes, CancellationToken ct)
    {
        if (writes.Count == 0) return;
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var now = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);

        await using var upd = new NpgsqlCommand(
            "update t_plu set unit_price_a = @new, modifier = @op, m_datetime = @now " +
            "where id = @id and unit_price_a = @old and price_unit_a = @unit", c, tx);
        var pNew = upd.Parameters.Add("new", NpgsqlDbType.Numeric);
        upd.Parameters.AddWithValue("op", Operator);
        upd.Parameters.Add("now", NpgsqlDbType.Timestamp).Value = now;
        var pId = upd.Parameters.Add("id", NpgsqlDbType.Varchar);
        var pOld = upd.Parameters.Add("old", NpgsqlDbType.Numeric);
        var pUnit = upd.Parameters.Add("unit", NpgsqlDbType.Varchar);

        await using var log = new NpgsqlCommand(
            "insert into t_plu_change_log (id, change_type, change_datetime, operator, client_ip, folder_no, dept_no, category_no, " +
            "plu_no, item_no, name_text_now, unit_price_before, unit_price_now, price_change_flag_now, sync_status, store_no, " +
            "price_unit_now, price_unit_before, group_no) values (@id, 1, @now, @op, null, @folder, @dept, @cat, @plu, @item, @name, " +
            "@before, @after, @flag, 0, @store, @unit, @unit, @grp)", c, tx);
        var lId = log.Parameters.Add("id", NpgsqlDbType.Varchar);
        log.Parameters.Add("now", NpgsqlDbType.Timestamp).Value = now;
        log.Parameters.AddWithValue("op", Operator);
        var lFolder = log.Parameters.Add("folder", NpgsqlDbType.Integer);
        var lDept = log.Parameters.Add("dept", NpgsqlDbType.Integer);
        var lCat = log.Parameters.Add("cat", NpgsqlDbType.Integer);
        var lPlu = log.Parameters.Add("plu", NpgsqlDbType.Integer);
        var lItem = log.Parameters.Add("item", NpgsqlDbType.Varchar);
        var lName = log.Parameters.Add("name", NpgsqlDbType.Varchar);
        var lBefore = log.Parameters.Add("before", NpgsqlDbType.Numeric);
        var lAfter = log.Parameters.Add("after", NpgsqlDbType.Numeric);
        var lFlag = log.Parameters.Add("flag", NpgsqlDbType.Smallint);
        var lStore = log.Parameters.Add("store", NpgsqlDbType.Varchar);
        var lUnit = log.Parameters.Add("unit", NpgsqlDbType.Varchar);
        var lGrp = log.Parameters.Add("grp", NpgsqlDbType.Integer);

        foreach (var w in writes)
        {
            pNew.Value = w.NewPrice; pId.Value = w.Plu.Id; pOld.Value = w.OldPrice; pUnit.Value = w.Plu.PriceUnit;
            var n = await upd.ExecuteNonQueryAsync(ct);
            if (n != 1)
            {
                await tx.RollbackAsync(ct);
                throw new InvalidOperationException(
                    $"PLU {w.Plu.PluNo} (item {w.Plu.ItemNo}) was changed in Scale Manager after it was read. Nothing was written; run the sync again.");
            }
            lId.Value = Guid.NewGuid().ToString(); lFolder.Value = w.Plu.FolderNo; lDept.Value = w.Plu.DeptNo;
            lCat.Value = (object?)w.Plu.CategoryNo ?? DBNull.Value; lPlu.Value = w.Plu.PluNo; lItem.Value = w.Plu.ItemNo;
            lName.Value = w.Plu.Name; lBefore.Value = w.OldPrice; lAfter.Value = w.NewPrice; lFlag.Value = w.Plu.PriceChangeFlag;
            lStore.Value = w.Plu.StoreNo; lUnit.Value = w.Plu.PriceUnit; lGrp.Value = w.Plu.GroupNo;
            await log.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Runs the configured Scale Manager task through ShellCommand.exe and waits for its result in t_group_task_log.</summary>
    public async Task<SendResult> SendToScalesAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var problems = await CheckSendSetupAsync(ct);
        if (problems.Count > 0) return new SendResult(false, false, null, string.Join(" ", problems));

        DateTime started;
        await using (var c = await OpenAsync(ct))
        await using (var cmd = new NpgsqlCommand("select localtimestamp", c))
            started = ((DateTime)(await cmd.ExecuteScalarAsync(ct))!).AddSeconds(-2);

        var bin = Path.Combine(cfg.ScaleManagerDir, "Bin");
        var psi = new ProcessStartInfo(Path.Combine(bin, "ShellCommand.exe"))
        {
            WorkingDirectory = bin, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-U", cfg.SmUser, "-P", cfg.SmPassword, "-T", cfg.SendTaskNo.ToString() }) psi.ArgumentList.Add(a);
        progress?.Report($"Asking Scale Manager to run task {cfg.SendTaskNo}…");
        using (var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ShellCommand.exe."))
        {
            using var killCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            killCts.CancelAfter(TimeSpan.FromMinutes(2));
            try { await p.WaitForExitAsync(killCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { try { p.Kill(); } catch { } }
        }

        var deadline = DateTime.Now.AddMinutes(Math.Max(1, cfg.SendResultTimeoutMinutes));
        bool seen = false;
        while (DateTime.Now < deadline)
        {
            await Task.Delay(3000, ct);
            await using var c = await OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "select b_datetime, e_datetime, result from t_group_task_log where task_no = @n and b_datetime >= @t " +
                "order by b_datetime desc limit 1", c);
            cmd.Parameters.AddWithValue("n", cfg.SendTaskNo);
            cmd.Parameters.Add("t", NpgsqlDbType.Timestamp).Value = started;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) { progress?.Report("Waiting for Scale Manager to start the send task…"); continue; }
            seen = true;
            if (r.IsDBNull(1) || r.IsDBNull(2)) { progress?.Report("Scale Manager is sending to the scales…"); continue; }
            int res = r.GetInt32(2);
            var msg = res switch
            {
                1 => "Scale Manager reports the send task succeeded.",
                0 => "Scale Manager reports the send task PARTLY succeeded (some scales failed). Check the task log in Scale Manager.",
                _ => "Scale Manager reports the send task FAILED. Check the task log in Scale Manager.",
            };
            return new SendResult(true, true, res, msg);
        }
        return new SendResult(seen, false, null, seen
            ? $"The send task is still running after {cfg.SendResultTimeoutMinutes} min. Check the task log in Scale Manager."
            : "Scale Manager did not start the send task. Check that the JStar Store Task service is running and the task settings are right.");
    }
}
