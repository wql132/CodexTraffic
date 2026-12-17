using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

internal sealed class Totals
{
    internal long ChatDown, ChatUp, CodeDown, CodeUp;
    internal long Down { get { return ChatDown + CodeDown; } }
    internal long Up { get { return ChatUp + CodeUp; } }
    internal long Sum { get { return Down + Up; } }
    internal void Add(Totals source)
    {
        ChatDown += source.ChatDown;
        ChatUp += source.ChatUp;
        CodeDown += source.CodeDown;
        CodeUp += source.CodeUp;
    }
}

internal sealed class TrafficMeter
{
    private enum Client { Other, ChatGPT, Codex }

    private struct ProcessEntry
    {
        public Client Kind;
        public long Expiry;
    }

    private readonly string path;
    private readonly Dictionary<int, ProcessEntry> cache = new Dictionary<int, ProcessEntry>();
    private readonly SortedDictionary<string, Totals> days = new SortedDictionary<string, Totals>();
    private readonly Stopwatch uptime = Stopwatch.StartNew();
    private readonly object sync = new object();
    private volatile HashSet<int> proxyPorts = new HashSet<int>();
    private long sessionDown, sessionUp, generation, saved;
    private bool readFailed;
    public string SaveError { get; private set; }
    public bool HasProxy { get { return proxyPorts.Count > 0; } }

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint rights, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr handle, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    internal TrafficMeter(string folder)
    {
        path = Path.Combine(folder, "days.tsv");
        ReadProxy();
        try
        {
            if (File.Exists(path)) Load(path);
        }
        catch (Exception)
        {
            readFailed = true;
            SaveError = "历史文件读取失败，仅统计本次";
        }
    }

    private void Load(string file)
    {
        var data = new SortedDictionary<string, Totals>();
        foreach (string line in File.ReadAllLines(file))
        {
            if (line.Length == 0) continue;
            string[] row = line.Split('\t');
            if (row.Length != 5) throw new InvalidDataException();
            DateTime.ParseExact(row[0], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var values = new Totals {
                ChatDown = long.Parse(row[1], NumberStyles.None, CultureInfo.InvariantCulture),
                ChatUp = long.Parse(row[2], NumberStyles.None, CultureInfo.InvariantCulture),
                CodeDown = long.Parse(row[3], NumberStyles.None, CultureInfo.InvariantCulture),
                CodeUp = long.Parse(row[4], NumberStyles.None, CultureInfo.InvariantCulture)
            };
            data.Add(row[0], values);
        }
        foreach (var pair in data) days.Add(pair.Key, pair.Value);
    }

    internal void Save()
    {
        if (readFailed) return;
        long version;
        var lines = new List<string>();
        lock (sync)
        {
            if (saved == generation) return;
            version = generation;
            foreach (var pair in days)
            {
                Totals value = pair.Value;
                lines.Add(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\t{4}",
                    pair.Key, value.ChatDown, value.ChatUp, value.CodeDown, value.CodeUp));
            }
        }
        try
        {
            string temp = path + ".new";
            File.WriteAllLines(temp, lines, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            saved = version;
            SaveError = null;
        }
        catch (Exception) { SaveError = "统计保存失败，正在重试"; }
    }

    private static void AddProxy(HashSet<int> ports, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (string item in raw.Split(';'))
        {
            string text = item.Trim();
            int equals = text.IndexOf('=');
            if (equals >= 0 && !text.Contains("://")) text = text.Substring(equals + 1);
            if (!text.Contains("://")) text = "http://" + text;
            Uri uri;
            if (Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.IsLoopback && uri.Port > 0)
                ports.Add(uri.Port);
        }
    }

    internal void ReadProxy()
    {
        var ports = new HashSet<int>();
        try
        {
            using (RegistryKey reg = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (reg != null && Convert.ToInt32(reg.GetValue("ProxyEnable", 0)) == 1)
                    AddProxy(ports, reg.GetValue("ProxyServer") as string);
            }
            foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
                AddProxy(ports, Environment.GetEnvironmentVariable(name));
            proxyPorts = ports;
        }
        catch (Exception) { /* Keep the last working proxy list until the next poll. */ }
    }

    private static Client Identify(int pid)
    {
        const uint QueryLimitedInformation = 0x1000;
        IntPtr process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return Client.Other;
        try
        {
            int length = 2048;
            var name = new StringBuilder(length);
            if (!QueryFullProcessImageName(process, 0, name, ref length)) return Client.Other;
            string image = name.ToString();
            string file = Path.GetFileName(image);
            if (file.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) return Client.ChatGPT;
            if (file.Equals("codex.exe", StringComparison.OrdinalIgnoreCase) ||
                image.IndexOf(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (image.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 file.StartsWith("codex-", StringComparison.OrdinalIgnoreCase))) return Client.Codex;
            return Client.Other;
        }
        finally { CloseHandle(process); }
    }

    // Only the ETW consumer thread touches this cache. Refresh also covers PID reuse.
    private Client CurrentClient(int pid)
    {
        long now = uptime.ElapsedMilliseconds;
        ProcessEntry result;
        if (cache.TryGetValue(pid, out result) && now < result.Expiry) return result.Kind;
        if (cache.Count > 1024) cache.Clear();
        result.Kind = Identify(pid);
        result.Expiry = now + 2000;
        cache[pid] = result;
        return result.Kind;
    }

    public void Count(int pid, bool download, uint bytes, bool loopback, int sourcePort, int destinationPort, long fileTime)
    {
        // Capture the application's side of the local proxy, excluding unrelated local IPC.
        if (loopback && !proxyPorts.Contains(destinationPort) && !proxyPorts.Contains(sourcePort)) return;
        Client client = CurrentClient(pid);
        if (client == Client.Other) return;
        string day = DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (sync)
        {
            Totals totals;
            if (!days.TryGetValue(day, out totals)) days.Add(day, totals = new Totals());
            if (download)
            {
                sessionDown += bytes;
                if (client == Client.ChatGPT) totals.ChatDown += bytes;
                else totals.CodeDown += bytes;
            }
            else
            {
                sessionUp += bytes;
                if (client == Client.ChatGPT) totals.ChatUp += bytes;
                else totals.CodeUp += bytes;
            }
            generation++;
        }
    }

    internal void Session(out long down, out long up)
    {
        lock (sync) { down = sessionDown; up = sessionUp; }
    }

    internal Totals Read(DateTime date, bool month)
    {
        var sum = new Totals();
        string key = date.ToString(month ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (sync)
        {
            if (month)
            {
                foreach (var pair in days)
                    if (pair.Key.StartsWith(key, StringComparison.Ordinal)) sum.Add(pair.Value);
            }
            else
            {
                Totals day;
                if (days.TryGetValue(key, out day)) sum.Add(day);
            }
        }
        return sum;
    }
}
