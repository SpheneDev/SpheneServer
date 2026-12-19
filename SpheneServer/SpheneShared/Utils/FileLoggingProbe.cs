namespace SpheneShared.Utils;

/// <summary>Startup self-check for file logging: the Karambolo file provider
/// swallows write errors, so an unwritable logs directory fails silently.
/// This probe writes/deletes a marker file and reports the result on stdout
/// so `docker logs` shows why file logging works or not.</summary>
public static class FileLoggingProbe
{
    public static void Check(string rootPath)
    {
        var dir = Path.Combine(rootPath, "logs");
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            Console.WriteLine($"[LogProbe] file log dir {dir} writable (user={Environment.UserName})");
        }
        catch (Exception e)
        {
            Console.WriteLine($"[LogProbe] file log dir {dir} NOT writable: {e.GetType().Name}: {e.Message} (user={Environment.UserName})");
        }
    }
}
