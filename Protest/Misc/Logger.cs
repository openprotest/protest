using System.IO;
using System.Threading;
using System.Collections.Generic;
using Protest.Http;
using System.Net;



#if DEBUG
using System.Runtime.CompilerServices;
#endif

namespace Protest;

internal static class Logger {
    private static readonly Lock errorMutex = new Lock();
    private static readonly Lock actionMutex = new Lock();

    private static readonly StreamWriter errorWriter;
    private static StreamWriter actionWriter;
    private static string actionWriterDate;

    static Logger() {
        try {
            string path = Path.Join(Data.DIR_LOG, "error.log");
            errorWriter = new StreamWriter(path, true, System.Text.Encoding.UTF8);
        }
        catch (Exception ex) {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine(ex);
            Console.ResetColor();
        }
    }

#if DEBUG
    public static void Error(Exception ex, [CallerLineNumber] int line = 0, [CallerMemberName] string caller = null, [CallerFilePath] string file = null) {
        ReadOnlySpan<char> span = file;
        int backslashIndex = span.LastIndexOf('\\');
        if (backslashIndex < 0) {
            Error($"{caller} ({file}:{line}) \t{ex.Message}");
        }
        else {
            Error($"{caller} ({span[(backslashIndex + 1)..]}:{line}) \t{ex.Message}");
        }
    }
#else
    public static void Error(Exception ex) {
        Error(ex.Message);
    }
#endif

    public static void Error(string ex) {
        string time = DateTime.UtcNow.ToString(Data.DATETIME_FORMAT_FILE);
        string text = $"{time}\t{ex}";

        try {
            lock (errorMutex) {
                errorWriter.WriteLine(text);
                errorWriter.Flush();
            }
        }
        catch {
            Console.WriteLine("Failed to log");
        }

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static void Debug(Exception ex) {
        string time = DateTime.UtcNow.ToString(Data.DATETIME_FORMAT_FILE);
        string text = $"{time}\t{ex.Message}";

        try {
            lock (errorMutex) {
                errorWriter.WriteLine(text);
                errorWriter.Flush();
            }
        }
        catch {
            Console.WriteLine("Failed to log");
        }

#if DEBUG
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(text);
        Console.WriteLine(ex.StackTrace);
        Console.WriteLine();
        Console.ResetColor();
#endif
    }

    public static void Action(string origin, string category, string action) {
        ThreadPool.QueueUserWorkItem(static state => {
            var (origin, category, action) = ((string origin, string category, string action))state!;

            DateTime now = DateTime.UtcNow;
            string date = now.ToString(Data.DATETIME_FORMAT_FILE);
            string message = $"{date,-24}{category,-20}{origin,-28}{action}";
            lock (actionMutex) {
                try {
                    string fileDate = now.ToString(Data.DATE_FORMAT_FILE);

                    if (actionWriter is null || actionWriterDate != fileDate) {
                        actionWriter?.Dispose();
                        string path = Path.Join(Data.DIR_LOG, $"{fileDate}.log");
                        actionWriter = new StreamWriter(path, true, System.Text.Encoding.UTF8);
                        actionWriterDate = fileDate;
                    }

                    actionWriter.WriteLine(message);
                    actionWriter.Flush();
                }
                catch {
                    Console.WriteLine("Failed to log");
                }
            }

            Http.KeepAlive.Broadcast($"{{\"action\":\"log\",\"msg\":\"{Data.EscapeJsonText(message)}\"}}", "/log");

#if DEBUG
            Console.WriteLine($"{date}\t{action}");
#endif
        }, (origin, category, action));
    }

    public static byte[] List(HttpListenerContext ctx) {
        Dictionary<string, string> parameters = Listener.ParseQuery(ctx);

        try {
            if (parameters is null || !parameters.TryGetValue("last", out string last) || last.Length < 8) {
                return ListToday();
            }

            if (!int.TryParse(last, out _)) {
                return null;
            }

            FileInfo[] files = new DirectoryInfo(Data.DIR_LOG)
                .GetFiles("*.log")
                .Where(file => file.Name != "error.log" && file.Name.Length >= 8)
                .OrderBy(file => file.Name)
                .ToArray();

            int lastIndex = Array.FindLastIndex(files, file => String.Compare(file.Name[..8], last) < 0);
            if (lastIndex == -1) {
                return "end"u8.ToArray();
            }

            int firstIndex = Math.Max(0, lastIndex - 1);
            int count = lastIndex - firstIndex + 1;

            FileInfo[] selectedFiles = files
                .Skip(firstIndex)
                .Take(count)
                .ToArray();

            if (selectedFiles.Length == 0) {
                return "end"u8.ToArray();
            }

            string text = String.Concat(selectedFiles.Select(file => ReadLog(file.FullName)));
            return System.Text.Encoding.UTF8.GetBytes(text);
        }
        catch (IOException ex) {
            Logger.Error(ex);
            return null;
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return null;
        }
    }

    internal static int DeleteOlderThan(int days) {
        days = Math.Max(days, DataRetention.MIN_DAYS);
        int deletedCount = 0;

        try {
            DirectoryInfo dir = new DirectoryInfo(Data.DIR_LOG);
            if (!dir.Exists) return 0;

            DateTime cutoff = DateTime.UtcNow.AddDays(-days).Date;

            foreach (FileInfo file in dir.GetFiles("*.log")) {
                if (file.Name == "error.log") continue;

                string datePart = Path.GetFileNameWithoutExtension(file.Name);
                if (!DateTime.TryParseExact(datePart, Data.DATE_FORMAT_FILE, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime fileDate)) {
                    continue;
                }

                if (fileDate >= cutoff) continue;

                try {
                    file.Delete();
                    deletedCount++;
                }
                catch (Exception ex) {
                    Logger.Error(ex);
                }
            }
        }
        catch (Exception ex) {
            Logger.Error(ex);
        }

        return deletedCount;
    }


    private static byte[] ListToday() {
        string filename = Path.Join(Data.DIR_LOG, $"{DateTime.UtcNow.ToString(Data.DATE_FORMAT_FILE)}.log");
        if (!File.Exists(filename)) {
            return null;
        }

        try {
            string text;
            lock (actionMutex) {
                text = ReadLog(filename);
            }
            return System.Text.Encoding.UTF8.GetBytes(text);
        }
        catch (Exception ex) {
            Logger.Error(ex);
            return null;
        }
    }

    //actionWriter keeps its file open, so the read has to share write access (File.ReadAllText does not)
    private static string ReadLog(string path) {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}