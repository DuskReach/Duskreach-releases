// Duskreach launcher / patcher (2026-12-13).
// Built with the C# compiler that ships with Windows (.NET Framework 4.8), so players need nothing extra.
//
// Player mode (no arguments): on every start it downloads manifest.txt from the newest GitHub release,
// compares it with the local files and downloads only the chunks that changed, then starts the game.
// Big files (Duskreach.pck) are cut into content-defined chunks, so a small change in the game only
// changes the few chunks around it. Unchanged chunks are copied from the player's existing files.
//
// Release mode: DuskreachLauncher.exe --make-manifest <buildDir> <outDir> <knownShaList>
// writes <outDir>/manifest.partial and gzip chunks for every chunk not in the known list.
//
// The launcher never touches bugreport.cfg or the player's saves.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Duskreach Launcher")]
[assembly: System.Reflection.AssemblyProduct("Duskreach")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

static class Config
{
    public const string Owner = "DuskReach";
    public const string Repo = "Duskreach-releases";
    public const string GameExe = "Duskreach.exe";
    public const string LauncherExe = "DuskreachLauncher.exe";
    public static string LatestUrl(string asset)
    {
        return "https://github.com/" + Owner + "/" + Repo + "/releases/latest/download/" + asset;
    }
    // Files the launcher must never write or delete.
    public static bool Protected(string rel)
    {
        string n = rel.Replace('\\', '/').ToLowerInvariant();
        return n == "bugreport.cfg" || n.StartsWith("launcher/") || n.EndsWith(".old.exe") || n.EndsWith(".new");
    }
}

class ChunkInfo
{
    public string Sha;
    public long Size;
    public string Url;
    public long Offset; // offset inside the file being built / scanned
    public long PackOffset; // where the gzip blob starts inside the pack asset at Url
    public long GzSize;     // length of the gzip blob
}

class FileEntry
{
    public string Path;
    public long Size;
    public string Sha;
    public List<ChunkInfo> Chunks = new List<ChunkInfo>();
}

class Manifest
{
    public string Version = "";
    public List<FileEntry> Files = new List<FileEntry>();

    public static Manifest Parse(string text)
    {
        Manifest m = new Manifest();
        FileEntry cur = null;
        string[] lines = text.Replace("\r", "").Split('\n');
        if (lines.Length == 0 || !lines[0].StartsWith("DUSKREACH-MANIFEST"))
            throw new Exception("Not a Duskreach manifest");
        for (int i = 1; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length == 0) continue;
            string[] p = l.Split('\t');
            if (p[0] == "version") m.Version = p[1];
            else if (p[0] == "file")
            {
                cur = new FileEntry();
                cur.Path = p[1];
                cur.Size = long.Parse(p[2]);
                cur.Sha = p[3];
                m.Files.Add(cur);
            }
            else if (p[0] == "chunk" && cur != null)
            {
                ChunkInfo c = new ChunkInfo();
                c.Sha = p[1];
                c.Size = long.Parse(p[2]);
                c.Url = p.Length > 3 ? p[3] : "";
                if (p.Length > 5) { c.PackOffset = long.Parse(p[4]); c.GzSize = long.Parse(p[5]); }
                cur.Chunks.Add(c);
            }
        }
        return m;
    }
}

static class Cdc
{
    // Content-defined chunking (gear rolling hash). Chunk sizes: min 256 KB, average about 1.3 MB, max 8 MB.
    // These numbers and the gear table are part of the format: changing them changes every chunk.
    public const int Min = 256 << 10;
    public const int Max = 8 << 20;
    const ulong Mask = 0xFFFFF00000000000UL; // top 20 bits
    static readonly ulong[] Gear = MakeGear();

    static ulong[] MakeGear()
    {
        ulong[] g = new ulong[256];
        ulong s = 0x9E3779B97F4A7C15UL ^ 0x4475736B72656163UL; // fixed seed
        for (int i = 0; i < 256; i++)
        {
            s += 0x9E3779B97F4A7C15UL;
            ulong z = s;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            g[i] = z ^ (z >> 31);
        }
        return g;
    }

    public static string Hex(byte[] h)
    {
        StringBuilder sb = new StringBuilder(h.Length * 2);
        foreach (byte b in h) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    // Scans a file, returns its chunks (sha, size, offset) and the whole-file sha.
    public static List<ChunkInfo> Scan(string path, out string fileSha, Action<long> progress)
    {
        List<ChunkInfo> list = new List<ChunkInfo>();
        byte[] buf = new byte[16 << 20];
        SHA256 whole = new SHA256CryptoServiceProvider();
        SHA256 part = new SHA256CryptoServiceProvider();
        ulong h = 0;
        long chunkStart = 0, pos = 0;
        int clen = 0;
        ulong[] gear = Gear;
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        {
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                whole.TransformBlock(buf, 0, n, null, 0);
                int start = 0;
                for (int i = 0; i < n; i++)
                {
                    h = (h << 1) + gear[buf[i]];
                    clen++;
                    if (clen >= Min && ((h & Mask) == 0 || clen >= Max))
                    {
                        part.TransformFinalBlock(buf, start, i + 1 - start);
                        ChunkInfo c = new ChunkInfo();
                        c.Sha = Hex(part.Hash);
                        c.Size = clen;
                        c.Offset = chunkStart;
                        list.Add(c);
                        part.Dispose();
                        part = new SHA256CryptoServiceProvider();
                        chunkStart += clen;
                        start = i + 1;
                        clen = 0;
                        h = 0;
                    }
                }
                if (start < n) part.TransformBlock(buf, start, n - start, null, 0);
                pos += n;
                if (progress != null) progress(pos);
            }
        }
        if (clen > 0 || list.Count == 0)
        {
            part.TransformFinalBlock(new byte[0], 0, 0);
            ChunkInfo c = new ChunkInfo();
            c.Sha = Hex(part.Hash);
            c.Size = clen;
            c.Offset = chunkStart;
            list.Add(c);
        }
        whole.TransformFinalBlock(new byte[0], 0, 0);
        fileSha = Hex(whole.Hash);
        part.Dispose();
        whole.Dispose();
        return list;
    }
}

static class ReleaseTool
{
    // --make-manifest <buildDir> <outDir> <knownShaListFile>
    public static int Run(string[] args)
    {
        string build = Path.GetFullPath(args[1]);
        string outDir = Path.GetFullPath(args[2]);
        HashSet<string> known = new HashSet<string>();
        if (args.Length > 3 && File.Exists(args[3]))
            foreach (string l in File.ReadAllLines(args[3])) if (l.Trim().Length > 0) known.Add(l.Trim());
        // New chunks are gzipped one by one and appended to pack-NN.bin files (each under 1.9 GB, the GitHub
        // asset limit is 2 GiB). Players fetch them with HTTP range requests.
        Directory.CreateDirectory(outDir);
        Dictionary<string, string> written = new Dictionary<string, string>();
        int packNo = 0;
        FileStream pack = null;
        const long PackLimit = 1900L << 20;
        StreamWriter log = new StreamWriter(Path.Combine(outDir, "make-manifest.log"));
        StringBuilder man = new StringBuilder();
        int newChunks = 0;
        long newBytes = 0;
        try
        {
            List<string> files = new List<string>(Directory.GetFiles(build, "*", SearchOption.AllDirectories));
            files.Sort(StringComparer.Ordinal);
            foreach (string f in files)
            {
                string rel = f.Substring(build.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (Config.Protected(rel)) { log.WriteLine("skip protected " + rel); continue; }
                string sha;
                List<ChunkInfo> chunks = Cdc.Scan(f, out sha, null);
                long size = new FileInfo(f).Length;
                man.Append("file\t" + rel + "\t" + size + "\t" + sha + "\n");
                using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    foreach (ChunkInfo c in chunks)
                    {
                        if (known.Contains(c.Sha)) { man.Append("chunk\t" + c.Sha + "\t" + c.Size + "\n"); continue; }
                        string loc;
                        if (!written.TryGetValue(c.Sha, out loc))
                        {
                            byte[] data = new byte[c.Size];
                            fs.Position = c.Offset;
                            ReadFull(fs, data);
                            MemoryStream ms = new MemoryStream();
                            using (GZipStream z = new GZipStream(ms, CompressionLevel.Optimal, true))
                                z.Write(data, 0, data.Length);
                            if (pack == null || pack.Length + ms.Length > PackLimit)
                            {
                                if (pack != null) pack.Dispose();
                                packNo++;
                                pack = new FileStream(Path.Combine(outDir, "pack-" + packNo.ToString("00") + ".bin"), FileMode.Create);
                            }
                            long at = pack.Length;
                            ms.Position = 0;
                            ms.CopyTo(pack);
                            loc = "@pack-" + packNo.ToString("00") + ".bin\t" + at + "\t" + ms.Length;
                            written[c.Sha] = loc;
                            newChunks++;
                            newBytes += ms.Length;
                        }
                        man.Append("chunk\t" + c.Sha + "\t" + c.Size + "\t" + loc + "\n");
                    }
                }
                log.WriteLine("file " + rel + " size " + size + " chunks " + chunks.Count);
                log.Flush();
            }
            File.WriteAllText(Path.Combine(outDir, "manifest.partial"), man.ToString(), new UTF8Encoding(false));
            log.WriteLine("new_chunks " + newChunks + " new_bytes " + newBytes);
            log.WriteLine("OK");
            return 0;
        }
        catch (Exception e)
        {
            log.WriteLine("ERROR " + e);
            return 2;
        }
        finally { if (pack != null) pack.Dispose(); log.Close(); }
    }

    public static void ReadFull(Stream s, byte[] data)
    {
        int got = 0;
        while (got < data.Length)
        {
            int n = s.Read(data, got, data.Length - got);
            if (n <= 0) throw new EndOfStreamException();
            got += n;
        }
    }
}

class LauncherForm : Form
{
    Label status;
    ProgressBar bar;
    TextBox notes;
    Button play;
    string dir;
    string stateDir;
    volatile bool playClicked;

    public LauncherForm()
    {
        dir = AppDomain.CurrentDomain.BaseDirectory;
        stateDir = Path.Combine(dir, "launcher");
        Text = "Duskreach";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        ClientSize = new Size(640, 420);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 16, 20);
        ForeColor = Color.FromArgb(225, 214, 190);

        Label title = new Label();
        title.Text = "DUSKREACH";
        title.Font = new Font("Georgia", 22, FontStyle.Bold);
        title.ForeColor = Color.FromArgb(200, 160, 90);
        title.SetBounds(20, 12, 600, 44);
        Controls.Add(title);

        Label nh = new Label();
        nh.Text = "Patch notes";
        nh.SetBounds(20, 62, 600, 18);
        Controls.Add(nh);

        notes = new TextBox();
        notes.Multiline = true;
        notes.ReadOnly = true;
        notes.ScrollBars = ScrollBars.Vertical;
        notes.BackColor = Color.FromArgb(30, 27, 33);
        notes.ForeColor = ForeColor;
        notes.BorderStyle = BorderStyle.FixedSingle;
        notes.Font = new Font("Segoe UI", 9.5f);
        notes.SetBounds(20, 82, 600, 230);
        notes.Text = "Checking for updates...";
        Controls.Add(notes);

        status = new Label();
        status.SetBounds(20, 322, 600, 20);
        status.Text = "Starting...";
        Controls.Add(status);

        bar = new ProgressBar();
        bar.SetBounds(20, 346, 600, 18);
        bar.Maximum = 1000;
        Controls.Add(bar);

        play = new Button();
        play.Text = "Play";
        play.Enabled = false;
        play.FlatStyle = FlatStyle.Flat;
        play.BackColor = Color.FromArgb(70, 40, 30);
        play.SetBounds(500, 374, 120, 32);
        play.Click += delegate { playClicked = true; };
        Controls.Add(play);

        Shown += delegate
        {
            Thread t = new Thread(Work);
            t.IsBackground = true;
            t.Start();
        };
    }

    void Ui(Action a)
    {
        try { if (IsHandleCreated) BeginInvoke(a); } catch { }
    }

    void SetStatus(string s) { Ui(delegate { status.Text = s; }); }
    void SetProgress(double f)
    {
        int v = (int)Math.Max(0, Math.Min(1000, f * 1000));
        Ui(delegate { bar.Value = v; });
    }

    static string Mb(long b) { return (b / 1048576.0).ToString("0.0") + " MB"; }

    static HttpWebRequest Req(string url)
    {
        HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
        r.UserAgent = "DuskreachLauncher/1.0";
        r.Timeout = 30000;
        r.ReadWriteTimeout = 60000;
        r.AllowAutoRedirect = true;
        return r;
    }

    static string GetText(string url)
    {
        using (WebResponse resp = Req(url).GetResponse())
        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    // ---- local state: what the launcher last installed ----
    Dictionary<string, string[]> LoadState(out string version)
    {
        version = "";
        Dictionary<string, string[]> d = new Dictionary<string, string[]>();
        string p = Path.Combine(stateDir, "state.txt");
        if (!File.Exists(p)) return d;
        foreach (string l in File.ReadAllLines(p))
        {
            string[] a = l.Split('\t');
            if (a[0] == "version" && a.Length > 1) version = a[1];
            else if (a[0] == "file" && a.Length >= 5) d[a[1]] = new string[] { a[2], a[3], a[4] }; // size, mtime ticks, sha
        }
        return d;
    }

    void SaveState(Manifest m)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("version\t" + m.Version + "\n");
        foreach (FileEntry f in m.Files)
        {
            FileInfo fi = new FileInfo(Path.Combine(dir, f.Path));
            if (!fi.Exists) continue;
            sb.Append("file\t" + f.Path + "\t" + fi.Length + "\t" + fi.LastWriteTimeUtc.Ticks + "\t" + f.Sha + "\n");
        }
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(Path.Combine(stateDir, "state.txt"), sb.ToString());
    }

    bool UpToDate(FileEntry f, Dictionary<string, string[]> st)
    {
        FileInfo fi = new FileInfo(Path.Combine(dir, f.Path));
        if (!fi.Exists || fi.Length != f.Size) return false;
        string[] s;
        if (!st.TryGetValue(f.Path, out s)) return false;
        return s[2] == f.Sha && s[0] == fi.Length.ToString() && s[1] == fi.LastWriteTimeUtc.Ticks.ToString();
    }

    void Work()
    {
        try
        {
            CleanupOldLauncher();
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288;
            ServicePointManager.DefaultConnectionLimit = 8;
            SetStatus("Checking GitHub for updates...");
            Manifest m;
            string notesText = "";
            try
            {
                m = Manifest.Parse(GetText(Config.LatestUrl("manifest.txt")));
                try { notesText = GetText(Config.LatestUrl("notes.txt")); } catch { }
            }
            catch (Exception e)
            {
                if (File.Exists(Path.Combine(dir, Config.GameExe)))
                {
                    Ui(delegate { notes.Text = "Could not reach the update server, so the game starts without updating.\r\n\r\n" + e.Message; });
                    SetStatus("Offline: click Play to start the game as it is.");
                    WaitForPlay();
                    LaunchGame();
                    return;
                }
                Fail("Could not download the game: " + e.Message + "\r\nCheck your internet connection and start the launcher again.");
                return;
            }
            string localVersion;
            Dictionary<string, string[]> st = LoadState(out localVersion);
            string shown = notesText.Replace("\r", "").Replace("\n", "\r\n");
            Ui(delegate { notes.Text = shown.StartsWith("====") ? shown : "Version " + m.Version + "\r\n\r\n" + shown; });

            List<FileEntry> todo = new List<FileEntry>();
            foreach (FileEntry f in m.Files)
            {
                if (Config.Protected(f.Path)) continue;
                if (!UpToDate(f, st)) todo.Add(f);
            }
            bool updated = false;
            bool selfUpdate = false;
            if (todo.Count > 0)
            {
                if (GameRunning()) { Fail("Duskreach is running. Close the game, then start the launcher again to update."); return; }
                foreach (FileEntry f in todo)
                {
                    if (string.Equals(f.Path, Config.LauncherExe, StringComparison.OrdinalIgnoreCase)) { selfUpdate = true; continue; }
                    PatchFile(f);
                }
                if (selfUpdate) PatchFile(FindEntry(m, Config.LauncherExe));
                RemoveDropped(m, st);
                SaveState(m);
                updated = true;
            }
            else if (localVersion != m.Version) SaveState(m);

            bool runningAsLauncher = string.Equals(Path.GetFileName(Application.ExecutablePath), Config.LauncherExe, StringComparison.OrdinalIgnoreCase);
            if (selfUpdate && runningAsLauncher && !Program.NoLaunch && RestartIntoNewLauncher()) return;

            SetProgress(1);
            // cODY 2026-12-13: keep the patch notes on screen; the game starts only when the player clicks Play.
            SetStatus(updated ? "Updated to version " + m.Version + ". Click Play when you're ready."
                              : "Up to date (version " + m.Version + "). Click Play when you're ready.");
            WaitForPlay();
            LaunchGame();
        }
        catch (Exception e)
        {
            Fail("Update failed: " + e.Message + "\r\n\r\nYour current files were left in place. Start the launcher again to retry.");
        }
    }

    void WaitForPlay()
    {
        if (Program.NoLaunch) return;
        Ui(delegate { play.Enabled = true; play.Focus(); });
        while (!playClicked) Thread.Sleep(100);
        SetStatus("Starting the game...");
    }

    static FileEntry FindEntry(Manifest m, string path)
    {
        foreach (FileEntry f in m.Files) if (string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) return f;
        return null;
    }

    void Fail(string msg)
    {
        if (Program.NoLaunch) { try { Directory.CreateDirectory(stateDir); File.WriteAllText(Path.Combine(stateDir, "last-run.txt"), "FAIL " + msg + "\n"); } catch { } Ui(delegate { Close(); }); return; }
        SetStatus("Not started.");
        Ui(delegate
        {
            notes.Text = msg;
            play.Text = "Close";
            play.Enabled = true;
            play.Click += delegate { Close(); };
        });
    }

    bool GameRunning()
    {
        string exe = Path.Combine(dir, Config.GameExe);
        foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Config.GameExe)))
        {
            try { if (string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; }
            catch { }
        }
        return false;
    }

    void PatchFile(FileEntry f)
    {
        string target = Path.Combine(dir, f.Path.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        // 1. index the chunks the player already has
        Dictionary<string, ChunkInfo> local = new Dictionary<string, ChunkInfo>();
        if (File.Exists(target))
        {
            long total = new FileInfo(target).Length;
            SetStatus("Checking " + f.Path + "...");
            string oldSha;
            List<ChunkInfo> have = Cdc.Scan(target, out oldSha, delegate (long p) { SetProgress(total > 0 ? (double)p / total : 0); });
            foreach (ChunkInfo c in have) if (!local.ContainsKey(c.Sha)) local[c.Sha] = c;
            if (oldSha == f.Sha) return; // already the right file (e.g. fresh zip install without launcher state)
        }
        // 2. download what is missing (into launcher/cache, kept gzipped, verified)
        string cache = Path.Combine(stateDir, "cache");
        Directory.CreateDirectory(cache);
        List<ChunkInfo> need = new List<ChunkInfo>();
        HashSet<string> seen = new HashSet<string>();
        long needBytes = 0;
        foreach (ChunkInfo c in f.Chunks)
        {
            if (local.ContainsKey(c.Sha) || seen.Contains(c.Sha)) continue;
            seen.Add(c.Sha);
            if (File.Exists(Path.Combine(cache, c.Sha + ".gz"))) continue;
            need.Add(c);
            needBytes += c.Size;
        }
        if (need.Count > 0) Download(f.Path, need, needBytes, cache);
        // 3. build the new file next to the old one, check it, then swap
        SetStatus("Installing " + f.Path + "...");
        string tmp = target + ".new";
        SHA256 whole = new SHA256CryptoServiceProvider();
        long written = 0;
        FileStream old = File.Exists(target) ? new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        try
        {
            using (FileStream o = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                foreach (ChunkInfo c in f.Chunks)
                {
                    byte[] data = new byte[c.Size];
                    ChunkInfo lc;
                    if (local.TryGetValue(c.Sha, out lc))
                    {
                        old.Position = lc.Offset;
                        ReleaseTool.ReadFull(old, data);
                    }
                    else
                    {
                        using (FileStream gs = File.OpenRead(Path.Combine(cache, c.Sha + ".gz")))
                        using (GZipStream z = new GZipStream(gs, CompressionMode.Decompress))
                            ReleaseTool.ReadFull(z, data);
                    }
                    whole.TransformBlock(data, 0, data.Length, null, 0);
                    o.Write(data, 0, data.Length);
                    written += data.Length;
                    SetProgress(f.Size > 0 ? (double)written / f.Size : 1);
                }
            }
        }
        finally { if (old != null) old.Dispose(); }
        whole.TransformFinalBlock(new byte[0], 0, 0);
        if (Cdc.Hex(whole.Hash) != f.Sha) { File.Delete(tmp); throw new Exception(f.Path + " did not match the release after patching"); }
        if (string.Equals(f.Path, Config.LauncherExe, StringComparison.OrdinalIgnoreCase))
        {
            string me = Path.Combine(dir, Config.LauncherExe);
            string bak = Path.Combine(dir, "DuskreachLauncher.old.exe");
            if (File.Exists(bak)) File.Delete(bak);
            if (File.Exists(me)) File.Move(me, bak); // a running exe can be renamed, not overwritten
            File.Move(tmp, me);
        }
        else
        {
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
        }
        foreach (ChunkInfo c in f.Chunks)
        {
            string g = Path.Combine(cache, c.Sha + ".gz");
            if (File.Exists(g)) File.Delete(g);
        }
    }

    // Groups chunks that sit next to each other in the same pack into one range request (up to 48 MB).
    static List<List<ChunkInfo>> MakeRanges(List<ChunkInfo> need)
    {
        List<ChunkInfo> s = new List<ChunkInfo>(need);
        s.Sort(delegate (ChunkInfo a, ChunkInfo b)
        {
            int c = string.CompareOrdinal(a.Url, b.Url);
            return c != 0 ? c : a.PackOffset.CompareTo(b.PackOffset);
        });
        List<List<ChunkInfo>> ranges = new List<List<ChunkInfo>>();
        List<ChunkInfo> cur = null;
        long curBytes = 0;
        foreach (ChunkInfo c in s)
        {
            ChunkInfo last = cur == null ? null : cur[cur.Count - 1];
            if (last != null && last.Url == c.Url && last.PackOffset + last.GzSize == c.PackOffset && curBytes + c.GzSize <= (48L << 20))
            {
                cur.Add(c);
                curBytes += c.GzSize;
            }
            else
            {
                cur = new List<ChunkInfo>();
                cur.Add(c);
                curBytes = c.GzSize;
                ranges.Add(cur);
            }
        }
        return ranges;
    }

    void Download(string name, List<ChunkInfo> needChunks, long needBytes, string cache)
    {
        List<List<ChunkInfo>> need = MakeRanges(needChunks);
        long done = 0;
        int next = 0;
        Exception err = null;
        object lk = new object();
        Stopwatch sw = Stopwatch.StartNew();
        ThreadStart worker = delegate
        {
            while (true)
            {
                List<ChunkInfo> c;
                lock (lk)
                {
                    if (err != null || next >= need.Count) return;
                    c = need[next++];
                }
                try
                {
                    FetchRange(c, cache);
                    long raw = 0;
                    foreach (ChunkInfo x in c) raw += x.Size;
                    lock (lk)
                    {
                        done += raw;
                        double secs = Math.Max(0.5, sw.Elapsed.TotalSeconds);
                        SetStatus("Downloading update: " + Mb(done) + " of " + Mb(needBytes) + "  (" + Mb((long)(done / secs)) + "/s)");
                        SetProgress((double)done / Math.Max(1, needBytes));
                    }
                }
                catch (Exception e) { lock (lk) { if (err == null) err = e; } }
            }
        };
        List<Thread> ts = new List<Thread>();
        for (int i = 0; i < 4; i++) { Thread t = new Thread(worker); t.IsBackground = true; t.Start(); ts.Add(t); }
        foreach (Thread t in ts) t.Join();
        if (err != null) throw err;
    }

    static void FetchRange(List<ChunkInfo> cs, string cache)
    {
        ChunkInfo first = cs[0];
        long total = 0;
        foreach (ChunkInfo c in cs) total += c.GzSize;
        Exception last = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                byte[] buf = new byte[total];
                HttpWebRequest r = Req(first.Url);
                r.AddRange(first.PackOffset, first.PackOffset + total - 1);
                using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.PartialContent) throw new Exception("server ignored the range request");
                    using (Stream s = resp.GetResponseStream()) ReleaseTool.ReadFull(s, buf);
                }
                long off = 0;
                foreach (ChunkInfo c in cs)
                {
                    // verify each chunk before keeping it
                    using (MemoryStream ms = new MemoryStream(buf, (int)off, (int)c.GzSize))
                    using (GZipStream z = new GZipStream(ms, CompressionMode.Decompress))
                    using (SHA256 h = new SHA256CryptoServiceProvider())
                        if (Cdc.Hex(h.ComputeHash(z)) != c.Sha) throw new Exception("damaged download");
                    string dest = Path.Combine(cache, c.Sha + ".gz");
                    using (FileStream o = new FileStream(dest + ".part", FileMode.Create)) o.Write(buf, (int)off, (int)c.GzSize);
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(dest + ".part", dest);
                    off += c.GzSize;
                }
                return;
            }
            catch (Exception e) { last = e; Thread.Sleep(2000 * (attempt + 1)); }
        }
        throw new Exception("could not download part of the update: " + (last == null ? "" : last.Message));
    }

    void RemoveDropped(Manifest m, Dictionary<string, string[]> st)
    {
        HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FileEntry f in m.Files) keep.Add(f.Path);
        foreach (string p in st.Keys)
        {
            if (keep.Contains(p) || Config.Protected(p)) continue;
            string full = Path.Combine(dir, p.Replace('/', '\\'));
            try { if (File.Exists(full)) File.Delete(full); } catch { }
        }
    }

    void CleanupOldLauncher()
    {
        string bak = Path.Combine(dir, "DuskreachLauncher.old.exe");
        for (int i = 0; i < 10 && File.Exists(bak); i++)
        {
            try { File.Delete(bak); } catch { Thread.Sleep(300); }
        }
    }

    bool RestartIntoNewLauncher()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(dir, Config.LauncherExe)) { WorkingDirectory = dir, UseShellExecute = false });
            Ui(delegate { Close(); });
            return true;
        }
        catch { return false; }
    }

    void LaunchGame()
    {
        string exe = Path.Combine(dir, Config.GameExe);
        if (Program.NoLaunch) { File.WriteAllText(Path.Combine(stateDir, "last-run.txt"), "OK " + DateTime.Now.ToString("s") + "\n"); Ui(delegate { Close(); }); return; }
        if (!File.Exists(exe)) { Fail("Duskreach.exe is missing. Start the launcher again to repair the install."); return; }
        Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = false });
        Ui(delegate { Close(); });
    }
}

static class Program
{
    public static bool NoLaunch; // --no-launch: update only, then exit (used for testing)
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--make-manifest") return ReleaseTool.Run(args);
        NoLaunch = Array.IndexOf(args, "--no-launch") >= 0;
        Application.EnableVisualStyles();
        Application.Run(new LauncherForm());
        return 0;
    }
}
