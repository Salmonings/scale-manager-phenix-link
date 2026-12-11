namespace PhenixScaleSync;

/// <summary>Daily log files under %ProgramData%\PhenixScaleSync\logs, plus an event for the UI.</summary>
public static class Log
{
    static readonly object Gate = new();
    public static event Action<string>? Line;

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg) => Write("ERROR", msg);

    static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {msg}";
        lock (Gate)
        {
            try
            {
                var dir = Path.Combine(AppConfig.DataDir, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
            }
            catch { /* logging must never break a sync */ }
        }
        Line?.Invoke(line);
    }
}
