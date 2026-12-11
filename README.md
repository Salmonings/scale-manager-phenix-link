# Phenix → Mettler Toledo scales: price sync

`PhenixScaleSync.exe` copies the **price per kg** of weighed items from Phenix to the PLUs that Scale Manager sends to the
scales. It only changes prices. It never creates, deletes or renames PLUs, and never touches label, barcode or other PLU
settings.

**Contents:** [How it works](#how-it-works) · [Building](#building) · [Installing](#installing-on-the-scale-manager-pc) ·
[First-time setup](#first-time-setup) · [Running automatically](#running-automatically) ·
[Updating](#updating-to-a-new-version) · [Troubleshooting](#troubleshooting) · [Files](#files) · [Testing](#testing)

## How it works

1. **Phenix (read-only).** Logs in to the Phenix server and reads the items. A **weighed item** is one whose item barcode
   (`Material_BarCode`) matches the pattern (default: exactly 6 digits) **and** that has a unit named `كيلو`.
   The price of that unit is the price per kg. If the chosen branch has its own price for that unit, the branch price is
   used.
   - The first run downloads all items (≈80,000 items, about 10 minutes). After that only changes are fetched (a few
     seconds), with a full reload once a day as a safety net.
2. **Scale Manager.** Reads the PLUs from Scale Manager's database and matches each PLU to a Phenix item by
   **PLU number + 100000** (default: PLU 1149 ↔ Phenix item 101149), **item number** or **PLU number** (setting). The new price is converted to the PLU's own price unit:
   kg = price/kg, 100g = ÷10, 500g = ÷2, g = ÷1000. PLUs priced per piece or per pound are skipped.
3. **Preview.** Shows every price that would change. Changes bigger than the "large change" limit (default 30%)
   are only written if you tick them; automatic sync never writes them.
4. **Update.** Writes all new prices in **one transaction**. If any PLU was edited in Scale Manager after the
   preview, nothing is written. Each change is also logged in Scale Manager's own *price change log*.
5. **Send.** Runs your Scale Manager send task (through Scale Manager's `ShellCommand.exe`) and waits for its result,
   so the scales get the new prices. The result (success / partly / failed) is shown and logged.
6. **Undo.** "Undo last update" puts back the prices from before the most recent update and sends them again.

## Building

You can build on any Windows PC. It does not need to be the Scale Manager PC.

**You need:** Windows 10/11 x64 and the **.NET 10 SDK or newer**
(<https://dotnet.microsoft.com/download>). Check what you have with `dotnet --list-sdks`. A 10.x or later line is enough.
The first build downloads the `Npgsql` package from NuGet, so the PC needs internet access once.

From the repository folder (PowerShell):

```powershell
dotnet publish PhenixScaleSync -c Release
```

The result is **one file**:

```
PhenixScaleSync\bin\Release\net10.0-windows\win-x64\publish\PhenixScaleSync.exe
```

It is self-contained: the PC that runs it does **not** need .NET installed. The `.pdb` file next to it is only for
debugging, so you don't need to copy it.

For a quick debug build while developing, use `dotnet build`. Its output is a folder of many files, not the single exe.
Use `dotnet publish` for anything you copy to the shop PC.

The version shown to Windows comes from `<Version>` in `PhenixScaleSync/PhenixScaleSync.csproj`. Raise it before
publishing a new release so you can tell builds apart (right-click the exe → Properties → Details).

## Installing on the Scale Manager PC

The app **must run on the PC where Scale Manager is installed**. It reads Scale Manager's database settings from
`C:\Program Files (x86)\Scale Manager\Bin\Scale Manager.exe.config` and runs `ShellCommand.exe` from the same folder.

Before you install, check:

- [ ] Scale Manager is installed in `C:\Program Files (x86)\Scale Manager` and opens normally.
- [ ] The Windows service **JStar Store Task** is running (`services.msc`). Scale Manager uses it to run tasks; without
      it the prices are written but never sent to the scales.
- [ ] From this PC you can reach the Phenix server: open `http://<phenix-ip>:8282` in a browser, or run
      `Test-NetConnection <phenix-ip> -Port 8282` in PowerShell (`TcpTestSucceeded : True`).
- [ ] You have a Phenix username and password for this app. It only reads.
- [ ] You have a Scale Manager user that may run tasks (`admin` works). Its username and password must **not contain
      spaces** or the text `-U`, `-P`, `-T` or `-K`, because `ShellCommand.exe` cannot handle them.

Then:

1. Create a folder, e.g. `C:\PhenixScaleSync\`, and copy `PhenixScaleSync.exe` into it. Any folder works. Settings and
   logs are kept in `C:\ProgramData\PhenixScaleSync\`, not next to the exe.
2. **Back up the Scale Manager database** before the first real update (open PowerShell **as administrator**):

   ```powershell
   cd "C:\Program Files (x86)\Scale Manager\Database\bin"
   # The password is the Password=… part of db.connectionString in ..\..\Bin\Scale Manager.exe.config
   $env:PGPASSWORD = '<scale manager db password>'
   New-Item -ItemType Directory -Force C:\Backup | Out-Null
   .\pg_dump.exe -h 127.0.0.1 -p 5438 -U scalemanager -Fc -f "C:\Backup\scalemanager_$(Get-Date -f yyyyMMdd_HHmm).dump" scalemanager
   Remove-Item Env:PGPASSWORD
   ```

   Keep this file. The app's own Undo covers its last update, but this backup covers everything.

## First-time setup

1. **Load the PLUs into Scale Manager.** Add the scales and **retrieve the PLUs from each scale** (or load them the way
   you normally do), so Scale Manager holds the scales' current PLUs. The app only updates PLUs that already exist in
   Scale Manager.
2. **Create the send task in Scale Manager.** Create a new **scheduled** task that sends **PLU** data to **all scales**,
   for example repeating daily at night. The app can also start it at any time. Write down its **task number**.
   It must be a normal scheduled task that you create yourself: not a system task, not disabled, and with no end date
   that has already passed. The app checks all of this and says exactly what is wrong.
3. **Start `PhenixScaleSync.exe`** and open the **Settings** tab.

   **Phenix**
   - Server address (e.g. `192.168.4.25`). Leave the port at `8282` unless your Phenix server uses another one.
   - Press **Load companies** and pick the company.
   - Press **Load branches** and pick the branch whose prices the scales should use.
   - Enter the Phenix username and password, then press **Test Phenix login**.

   **Matching**
   - *Match PLUs by*: choose **PLU number + offset** (default, offset `100000`) if the Phenix item code is the PLU
     number plus 100000, e.g. PLU `1149` → Phenix item `101149`. Choose **item number** if the scale PLUs carry the
     6-digit Phenix code as item number. Choose **PLU number** if the PLU number itself is the Phenix code.

   **Scale Manager**
   - Send task number (from step 2), then the Scale Manager username and password.
   - Press **Test Scale Manager**. Fix anything it reports before you go on.

   Press **Save settings**.
4. **Do a first manual sync.** On the **Sync** tab press **1. Preview changes**. The first preview downloads all Phenix
   items and takes about 10 minutes. Then:
   - Use the filter to look at **Show: all PLUs** and **Show: not in Phenix**. If many PLUs are "not in Phenix", the
     *Match PLUs by* setting is probably wrong.
   - Read the warnings, e.g. one Phenix item matching several PLUs, or kilo and gram prices that don't agree.
   - Tick any **LARGE change** you really want, then press **2. Update scales**.
   - Check that a scale shows the new price.
5. When the preview looks right, set up automatic sync (next section).

## Running automatically

Pick **one** of these two ways. Don't use both: only one copy of the app can run at a time. While the window is open
(including in the tray), `PhenixScaleSync.exe --sync` exits at once with code `2` and does nothing.

**A. The window (simplest).** In Settings turn on **Sync automatically every N minutes** and save. Minimising the window
hides it to the tray, and it keeps syncing there. To start it with Windows, press `Win+R`, type `shell:startup`, and put
a shortcut to `PhenixScaleSync.exe` in that folder. To close it for real, right-click the tray icon and choose **Exit**.

**B. Windows Task Scheduler (no window, runs even when nobody is logged in).** Leave *Sync automatically* off and make
sure the window is closed.

1. Open **Task Scheduler** → *Create Task…* (not *Basic Task*).
2. *General*: name it `Phenix scale price sync`. Choose *Run whether user is logged on or not*, and use the **same
   Windows account** that you used for the setup above. The settings and logs in `C:\ProgramData\PhenixScaleSync` belong
   to that account.
3. *Triggers*: *New…* → *Daily*, *Repeat task every* 10 minutes (or what you need), *for a duration of* Indefinitely.
4. *Actions*: *Start a program*. Program: `C:\PhenixScaleSync\PhenixScaleSync.exe`, arguments: `--sync`, start in:
   `C:\PhenixScaleSync`.
5. *Settings*: *If the task is already running*: **Do not start a new instance**.

Command-line modes:

```
PhenixScaleSync.exe --preview   # print the changes, write nothing
PhenixScaleSync.exe --sync      # write normal changes (never large ones) and send to the scales
```

Exit codes: `0` = done, `1` = error (see the log), `2` = another copy is already running.
Large changes are never written in `--sync` mode. They appear in the log as `LARGE (not applied)`. To approve them,
open the window and do a manual sync.

## Updating to a new version

1. Build the new exe (see [Building](#building)).
2. On the Scale Manager PC, close the app: tray icon → **Exit**. If you use Task Scheduler, disable the task.
3. Replace `PhenixScaleSync.exe` with the new one. Settings, the Phenix cache and the undo history in
   `C:\ProgramData\PhenixScaleSync` are kept.
4. Start it again (or re-enable the task) and run one **Preview** to check.

## Troubleshooting

| Message / symptom | What to do |
|---|---|
| `Scale Manager config not found` | Scale Manager is not in `C:\Program Files (x86)\Scale Manager`, or this is not the Scale Manager PC. |
| `ShellCommand.exe not found` | Same as above: the app must run on the Scale Manager PC. |
| `Scale Manager has no task number N` / `is not a scheduled task` / `is disabled` / `is finished` | Fix or recreate the send task in Scale Manager (setup step 2) and enter its number in Settings. |
| `password … is wrong` / `has no permission to run tasks` | Use a Scale Manager user that can log in and run tasks (e.g. `admin`). |
| `must not contain spaces` / `"-P"` … | Change the Scale Manager password so it has no spaces and none of `-U -P -T -K`. |
| `Scale Manager did not start the send task` | Start the **JStar Store Task** service and check the task in Scale Manager. |
| Send result **PARTLY** / **FAILED** | Some scales did not receive the data. Open the task log in Scale Manager to see which ones (often a scale that is off or not on the network). |
| `… was changed in Scale Manager after it was read. Nothing was written` | Someone edited a PLU during the sync. Run Preview again, then Update. |
| Phenix login / load companies fails | Check the address and port, the network (`Test-NetConnection <ip> -Port 8282`) and the username/password. |
| Many PLUs **not in Phenix** | Try the other *Match PLUs by* setting, and check that the Phenix items have a 6-digit barcode and a `كيلو` unit. |
| Prices look wrong after an update | Press **Undo last update**. The log shows each old → new price. |
| `--sync` does nothing, exit code 2 | The window is still open, perhaps in the tray. Exit it, or use only one way of running (see above). |

Every error is also written to `C:\ProgramData\PhenixScaleSync\logs\<date>.log`.

## Files

Everything lives in `C:\ProgramData\PhenixScaleSync\`:

| Path | Contents |
|---|---|
| `config.json` | settings; passwords are encrypted for this PC (Windows DPAPI), so copying the file to another PC does not copy the passwords |
| `logs\yyyy-MM-dd.log` | every price change (PLU, item, old → new), every send result, every error |
| `journal\sync_*.json` | old/new prices of each update, used by Undo |
| `phenix_items_cache.json` | local copy of the Phenix weighed items; delete it to force a full reload |

Set the environment variable `PHENIXSCALESYNC_DATADIR` to use a different folder (the test does this).

## Testing

`PhenixScaleSync.Tests` is an end-to-end test. It reads from a real Phenix server (read-only) and **writes prices** to
a **copy** of the Scale Manager database. It refuses to run unless the connection string contains `phenixtest`.
**Never point it at the live `scalemanager` database.** Send-to-scales is faked, so no scale is contacted. It must still
run on a PC with Scale Manager installed, because the setup check looks for `ShellCommand.exe`.

### 1. Make the test database

Make the send task (setup step 2) in Scale Manager **before** you copy, so the copy contains it. Then, in PowerShell
as administrator:

```powershell
cd "C:\Program Files (x86)\Scale Manager\Database\bin"
$env:PGPASSWORD = '<scale manager db password>'
.\pg_dump.exe    -h 127.0.0.1 -p 5438 -U scalemanager -Fc -f C:\Backup\sm_for_test.dump scalemanager
.\createdb.exe   -h 127.0.0.1 -p 5438 -U scalemanager scalemanager_phenixtest
.\pg_restore.exe -h 127.0.0.1 -p 5438 -U scalemanager -d scalemanager_phenixtest --no-owner C:\Backup\sm_for_test.dump
```

If `createdb` is refused, the `scalemanager` user is not allowed to create databases. Run it as the PostgreSQL
superuser instead.

### 2. Add task 901 and the test PLUs to the copy

Open `.\psql.exe -h 127.0.0.1 -p 5438 -U scalemanager -d scalemanager_phenixtest` and **check that the prompt says
`scalemanager_phenixtest`** before you run anything.

Renumber your send task to 901 (in the copy only):

```sql
update t_task set task_no = 901 where task_no = <your send task number>;
```

Make sure **no** task 902 exists. The test uses 902 as "missing task".

The test expects eight PLUs with ids `T-A` … `T-H`. The quickest way is to copy an existing PLU row and change it, so
every other column stays valid:

```sql
create temp table src as select * from t_plu where id = '<id of any existing weighed PLU>';
-- repeat for each row in the table below:
create temp table x as select * from src;
update x set id = 'T-A', plu_no = 1149, item_no = '<code>', price_unit_a = 'KGM', unit_price_a = 250, is_readonly = 0;
insert into t_plu select * from x;
drop table x;
```

All `plu_no` values must have **3–4 digits** and must not clash with existing PLUs in the same folder/department.
The prices in the test are the **Phenix prices at the time the test was written**. Choose Phenix items that give these
results, or change the expected values in `PhenixScaleSync.Tests/Program.cs` to match current prices:

| id | plu_no | item_no | price_unit_a | start price | is_readonly | Phenix item it needs | Expected result |
|---|---|---|---|---|---|---|---|
| T-A | **1149** | weighed item at **255/kg** | `KGM` | 250 | 0 | 255/kg | change → 255 |
| T-B | any | same 255/kg item | `100g` | 25.5 | 0 | 255/kg | unchanged |
| T-C | any | weighed item | `KGM` | 200 | 0 | 385/kg | large change → 385 |
| T-D | any | weighed item | `PCS` | 5 | 0 | any | skipped (unit) |
| T-E | any | weighed item | `GRM` | 0.5 | 0 | 800/kg | large change → 0.8 |
| T-F | any | a code that is **not** in Phenix | `KGM` | 10 | 0 | none | not in Phenix |
| T-G | any | weighed item | `KGM` | 900 | **1** | any | skipped (read-only) |
| T-H | any | weighed item | `KGM` | 950 | 0 | 960/kg | change → 960 |

The test also expects two warnings, which depend on the data. Adjust them in the test if your data differs:
Phenix item `100448` matches 2 PLUs, and Phenix item `100126` has a gram price that disagrees with its kilo price.

### 3. Run it

```powershell
$env:PST_PHENIX_HOST = '192.168.4.25'          # Phenix server
$env:PST_COMPANY     = '<company id>'           # numbers, as chosen in Settings (see config.json CompanyId/BranchId)
$env:PST_BRANCH      = '<branch id>'
$env:PST_PHENIX_USER = '<phenix user>'
$env:PST_PHENIX_PASS = '<phenix password>'
$env:PST_SM_CONN     = 'Host=127.0.0.1;Port=5438;Database=scalemanager_phenixtest;Username=scalemanager;Password=<db password>'
$env:PST_SM_PASS     = '<password of Scale Manager user admin>'
dotnet run --project PhenixScaleSync.Tests
```

The first run downloads all Phenix items (~10 minutes). The output is one `PASS`/`FAIL` line per check, ending in
`ALL TESTS PASSED` (exit code 0) or `N TEST(S) FAILED` (exit code 1). The test resets the `T-*` prices at start, so you
can run it again. Its cache and journal go to `%TEMP%\PhenixScaleSyncTest`, not to `C:\ProgramData`.
