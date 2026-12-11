namespace PhenixScaleSync;

static class Program
{
    /// <summary>
    /// No arguments: open the window.
    /// --preview : build the change list and print it (writes nothing).
    /// --sync    : build the change list, write normal changes (never large ones) and send to the scales.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Global\PhenixScaleSync", out bool first);
        if (!first)
        {
            if (args.Length == 0) MessageBox.Show("Phenix scale price sync is already running (check the tray).", "Phenix scale sync");
            return 2;
        }

        if (args.Length > 0) return RunConsole(args[0].ToLowerInvariant());

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(AppConfig.Load()));
        return 0;
    }

    static int RunConsole(string mode)
    {
        AttachConsole(-1);
        Log.Line += Console.WriteLine;
        if (mode is not ("--preview" or "--sync")) { Console.WriteLine("Usage: PhenixScaleSync.exe [--preview | --sync]"); return 1; }
        try
        {
            var cfg = AppConfig.Load();
            var engine = new SyncEngine(cfg);
            var progress = new Progress<string>(Console.WriteLine);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(60));
            var plan = engine.BuildPlanAsync(false, progress, cts.Token).GetAwaiter().GetResult();
            Console.WriteLine(plan.Summary);
            foreach (var w in plan.Warnings) Console.WriteLine("  warning: " + w);
            foreach (var r in plan.Rows.Where(r => r.Status is RowStatus.Change or RowStatus.LargeChange))
                Console.WriteLine($"  {(r.Status == RowStatus.LargeChange ? "LARGE (not applied)" : "update")}  PLU {r.Plu.PluNo} item {r.Plu.ItemNo} {r.Plu.Name}: {r.Plu.UnitPrice:0.####} → {r.NewPrice:0.####} {r.Plu.PriceUnit}");
            if (mode == "--sync")
                Console.WriteLine(engine.ApplyAsync(plan, progress, cts.Token).GetAwaiter().GetResult());
            return 0;
        }
        catch (Exception ex) { Log.Error(ex.Message); return 1; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AttachConsole(int pid);
}
