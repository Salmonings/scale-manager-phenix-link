# Phenix → Mettler Toledo scales: price sync

`PhenixScaleSync.exe` copies the **price per kg** of weighed items from Phenix to the PLUs that Scale Manager sends to the
scales. It only changes prices. It never creates, deletes or renames PLUs, and never touches label, barcode or other PLU
settings.

## How it works

1. **Phenix (read-only).** Logs in to the Phenix server and reads the items. A **weighed item** is one whose item barcode
   (`Material_BarCode`) matches the pattern (default: exactly 6 digits) **and** that has a unit named `كيلو`.
   The price of that unit is the price per kg. If the chosen branch has its own price for that unit, the branch price is
   used.
   - The first run downloads all items (≈80,000 items, about 10 minutes). After that only changes are fetched (a few
     seconds), with a full reload once a day as a safety net.
2. **Scale Manager.** Reads the PLUs from Scale Manager's database and matches each PLU to a Phenix item by
   **item number** (default) or **PLU number** (setting). The new price is converted to the PLU's own price unit:
   kg = price/kg, 100g = ÷10, 500g = ÷2, g = ÷1000. PLUs priced per piece or per pound are skipped.
3. **Preview.** Shows every price that would change. Changes bigger than the "large change" limit (default 30%)
   are only written if you tick them; automatic sync never writes them.
4. **Update.** Writes all new prices in **one transaction**. If any PLU was edited in Scale Manager after the
   preview, nothing is written. Each change is also logged in Scale Manager's own *price change log*.
5. **Send.** Runs your Scale Manager send task (through Scale Manager's `ShellCommand.exe`) and waits for its result,
   so the scales get the new prices. The result (success / partly / failed) is shown and logged.
6. **Undo.** "Undo last update" puts back the prices from before the most recent update and sends them again.

## One-time setup on the Scale Manager PC

The app must run on the PC where Scale Manager is installed.

1. **Add the scales in Scale Manager**, and **retrieve the PLUs from each scale** (or load them the way you
   normally do), so Scale Manager holds the scales' current PLUs. The app only updates PLUs that already exist in
   Scale Manager.
2. **Create the send task in Scale Manager**: a new *scheduled* task that sends **PLU** data to **all scales**
   (for example, repeating daily at night; the app can also start it at any time). Note its **task number**.
   The app checks the task and tells you exactly what is wrong if it can't be used.
3. **Start `PhenixScaleSync.exe`** and open **Settings**:
   - Phenix server address (e.g. `192.168.4.25`), press **Load companies**, pick the company, press
     **Load branches**, pick the branch whose prices the scales should use, enter the Phenix username and password,
     press **Test Phenix login**.
   - *Match PLUs by*: **item number** if the scale PLUs carry the 6-digit Phenix code as item number (PLU numbers
     themselves may be 3–4 digits); **PLU number** if the PLU number itself is the Phenix code.
   - Send task number, Scale Manager username and password (a user allowed to run tasks), then press
     **Test Scale Manager**.
   - Press **Save settings**.
4. On the **Sync** tab press **1. Preview changes**. Check the matches (filter "all PLUs" / "not in Phenix") and the
   warnings, then press **2. Update scales**.
5. When the preview looks right, turn on **Sync automatically every N minutes** in Settings. Minimising the window
   then hides it to the tray. To start it with Windows, put a shortcut to the exe in the Startup folder.

Command line (for Windows Task Scheduler instead of the window):

```
PhenixScaleSync.exe --preview   # print the changes, write nothing
PhenixScaleSync.exe --sync      # write normal changes (never large ones) and send to the scales
```

## Files

Everything lives in `C:\ProgramData\PhenixScaleSync\`:

| Path | Contents |
|---|---|
| `config.json` | settings; passwords are encrypted for this PC (Windows DPAPI) |
| `logs\yyyy-MM-dd.log` | every price change (PLU, item, old → new), every send result, every error |
| `journal\sync_*.json` | old/new prices of each update, used by Undo |
| `phenix_items_cache.json` | local copy of the Phenix weighed items |

## Building

```
dotnet publish PhenixScaleSync -c Release      # → PhenixScaleSync\bin\Release\net10.0-windows\win-x64\publish\PhenixScaleSync.exe
```

The published exe is self-contained (no .NET install needed).

## Testing

`PhenixScaleSync.Tests` is an end-to-end test against a real Phenix server (read-only) and a **copy** of the Scale
Manager database named `*phenixtest*`. It refuses to run against any other database. Create the copy with
`pg_dump`/`createdb`/`pg_restore` (Scale Manager's `Database\bin`), add the `T-A`…`T-H` test PLUs and task 901
shown in the test file, then run it with the `PST_*` environment variables set.
