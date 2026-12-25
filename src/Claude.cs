using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AIUsageTracker
{
    // Claude Code 공식 statusLine 기능으로 전달되는 JSON을 받아 rate_limits만 로컬 파일에 저장한다.
    static class ClaudeStatusLine
    {
        public static int Run()
        {
            L.Load(new Settings());
            string input = "";
            try
            {
                using (var stdin = Console.OpenStandardInput())
                using (var reader = new StreamReader(stdin, new UTF8Encoding(false)))
                    input = reader.ReadToEnd();
            }
            catch { }

            string line = "";
            try
            {
                var root = Json.Parse(input);
                string model = Json.Str(root, "model", "display_name") ?? "Claude";
                var parts = new List<string>();
                parts.Add(model);

                var limits = Json.Obj(root, "rate_limits");
                if (limits != null)
                {
                    SaveSnapshot(model, limits);
                    var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    AddPartIfPresent(parts, seenKeys, "five_hour", "5h", limits);
                    AddPartIfPresent(parts, seenKeys, "seven_day", "7d", limits);
                    foreach (var kv in limits)
                    {
                        if (seenKeys.Contains(kv.Key)) continue;
                        var w = kv.Value as IDictionary<string, object>;
                        if (w == null || !Json.Num(w, "used_percentage").HasValue) continue;
                        string shortLabel = Json.Str(w, "label") ?? kv.Key.Replace("_", "");
                        if (shortLabel.Length > 12) shortLabel = shortLabel.Substring(0, 12);
                        AddPart(parts, shortLabel, w);
                    }
                }
                double? ctx = Json.Num(root, "context_window", "used_percentage");
                if (ctx.HasValue) parts.Add("ctx " + Math.Round(ctx.Value) + "%");
                line = string.Join(" · ", parts);
            }
            catch { }

            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(line);
                using (var stdout = Console.OpenStandardOutput())
                    stdout.Write(bytes, 0, bytes.Length);
            }
            catch { }
            return 0;
        }

        static void AddPartIfPresent(List<string> parts, HashSet<string> seen, string key, string label, IDictionary<string, object> limits)
        {
            var w = Json.Obj(limits, key);
            if (w == null) return;
            seen.Add(key);
            AddPart(parts, label, w);
        }

        static void AddPart(List<string> parts, string label, IDictionary<string, object> window)
        {
            double? pct = Json.Num(window, "used_percentage");
            if (!pct.HasValue) return;
            string text = label + " " + Math.Round(pct.Value) + "%";
            double? resets = Json.Num(window, "resets_at");
            if (resets.HasValue) text += " (" + Fmt.Until(Fmt.FromUnix(resets.Value)) + ")";
            parts.Add(text);
        }

        static void SaveSnapshot(string model, IDictionary<string, object> limits)
        {
            try
            {
                var snap = new Dictionary<string, object>();
                snap["captured_at"] = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                snap["model"] = model;
                snap["rate_limits"] = limits;
                Paths.WriteAtomic(Paths.ClaudeSnapshot, Json.Stringify(snap, true));
            }
            catch { }
        }
    }

    enum StatusLineState { NotInstalled, Installed, OtherPath, Foreign }

    // ~/.claude/settings.json 의 statusLine 항목 등록/해제
    static class ClaudeIntegration
    {
        static string SettingsPath
        {
            get { return Path.Combine(Paths.ClaudeConfigDir, "settings.json"); }
        }

        static string PreviousPath
        {
            get { return Path.Combine(Paths.DataDir, "previous_statusline.json"); }
        }

        // 다른 폴더의 exe로 연결했으면 원래 값은 그 exe 옆 data 폴더에 있다
        static string FindPrevious(IDictionary<string, object> root)
        {
            string own = File.Exists(PreviousPath) ? PreviousPath : null;
            if (own != null && Check(root) == StatusLineState.Installed) return own;   // 이 exe로 연결할 때 저장한 값
            var parts = (Json.Str(root, "statusLine", "command") ?? "").Split('"');
            if (parts.Length < 3) return own;
            try
            {
                string data = Path.Combine(Path.GetDirectoryName(parts[1]), "data");
                string path = Path.Combine(data, "previous_statusline.json");
                if (File.Exists(path)) return path;   // 이 exe에 남은 값은 더 오래된 것일 수 있다

                // 쓰기 불가 폴더에 있는 exe는 여기에 저장한다 (Paths.DataDir)
                string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIUsageTracker", "previous_statusline.json");
                // 이전 버전은 다른 exe의 값을 옮겨 오지 않아, 저쪽에 값이 없으면 own이 하나뿐인 원래 값일 수 있다
                if (!File.Exists(local) || (Directory.Exists(data) && Paths.CanWrite(data))) return own;
                // exe를 혼자 옮겼으면 local에, data 폴더째 옮겼으면 이 exe 옆에 있다. 둘 다 있으면 나중에 저장한 것을 쓴다
                return own == null || File.GetLastWriteTimeUtc(local) > File.GetLastWriteTimeUtc(own) ? local : own;
            }
            catch (ArgumentException) { return own; }
        }

        public static string OurCommand
        {
            get { return "\"" + Paths.ExePath.Replace('\\', '/') + "\" --statusline"; }
        }

        static string ReadSettings()
        {
            return File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath, Encoding.UTF8) : null;
        }

        static IDictionary<string, object> Load()
        {
            string text;
            return Load(out text);
        }

        static IDictionary<string, object> Load(out string text)
        {
            text = ReadSettings();
            if (text == null) return new Dictionary<string, object>();
            var root = Json.Parse(text) as IDictionary<string, object>;
            if (root == null) throw new InvalidDataException(L.T("settings.json 형식을 읽을 수 없습니다."));
            return root;
        }

        // loaded는 Load가 읽은 글이다. 그 뒤에 다른 프로그램이 파일을 고쳤으면 덮어쓰지 않는다
        static void Save(IDictionary<string, object> root, string loaded)
        {
            Directory.CreateDirectory(Paths.ClaudeConfigDir);
            string backup = SettingsPath + ".aiusagetracker.bak";
            if (File.Exists(backup)) File.SetAttributes(backup, FileAttributes.Normal);   // 읽기 전용까지 복사된 백업은 덮어쓸 수 없다
            if (File.Exists(SettingsPath)) File.Copy(SettingsPath, backup, true);
            Paths.WriteAtomic(SettingsPath, Json.Stringify(root, true) + "\n", () =>
            {
                if (ReadSettings() != loaded) throw new InvalidOperationException(L.T("다른 프로그램이 settings.json을 바꿨습니다. 다시 시도하세요."));
            });
        }

        public static StatusLineState Check()
        {
            try { return Check(Load()); }
            catch
            {
                return StatusLineState.NotInstalled;
            }
        }

        // 이 앱의 statusLine이 연결돼 있는지. Check()와 달리 settings.json을 못 읽으면 예외를 넘긴다
        public static bool IsConnected()
        {
            var state = Check(Load());
            return state == StatusLineState.Installed || state == StatusLineState.OtherPath;
        }

        static StatusLineState Check(IDictionary<string, object> root)
        {
            string cmd = Json.Str(root, "statusLine", "command");
            if (string.IsNullOrEmpty(cmd)) return StatusLineState.NotInstalled;
            if (cmd.IndexOf("--statusline", StringComparison.OrdinalIgnoreCase) < 0) return StatusLineState.Foreign;
            if (string.Equals(cmd.Trim(), OurCommand, StringComparison.OrdinalIgnoreCase)) return StatusLineState.Installed;
            // 이전 이름(UsageWidget)으로 등록된 것도 이 앱의 것으로 본다
            if (cmd.IndexOf("AIUsageTracker", StringComparison.OrdinalIgnoreCase) >= 0
                || cmd.IndexOf("UsageWidget", StringComparison.OrdinalIgnoreCase) >= 0) return StatusLineState.OtherPath;
            return StatusLineState.Foreign;
        }

        // 다른 statusLine이 있으면 force 없이는 덮어쓰지 않는다. 기존 값은 해제 시 복원용으로 보관.
        public static string Install(bool force)
        {
            string loaded;
            var root = Load(out loaded);
            var state = Check(root);
            if (state == StatusLineState.Foreign)
            {
                if (!force) return "foreign";
                File.WriteAllText(PreviousPath, Json.Stringify(root["statusLine"], true), new UTF8Encoding(false));
            }
            else if (state == StatusLineState.NotInstalled) File.Delete(PreviousPath);   // 예전 연결 때 남은 값은 복원하지 않는다
            else if (state == StatusLineState.OtherPath)
            {
                string found = FindPrevious(root);
                if (found != null) File.WriteAllText(PreviousPath, File.ReadAllText(found, Encoding.UTF8), new UTF8Encoding(false));
            }
            var entry = new Dictionary<string, object>();
            entry["type"] = "command";
            entry["command"] = OurCommand;
            root["statusLine"] = entry;
            Save(root, loaded);
            return "ok";
        }

        public static void Uninstall()
        {
            string loaded;
            var root = Load(out loaded);
            var state = Check(root);
            if (state != StatusLineState.Installed && state != StatusLineState.OtherPath) return;
            object previous = null;
            string found = FindPrevious(root);
            if (found != null) previous = Json.Parse(File.ReadAllText(found, Encoding.UTF8));
            if (previous != null) root["statusLine"] = previous;
            else root.Remove("statusLine");
            Save(root, loaded);
            if (File.Exists(PreviousPath)) File.Delete(PreviousPath);
        }
    }

    // ~/.claude/projects/**/*.jsonl 대화 기록에서 토큰 사용량을 증분 집계
    class ClaudeTokenScanner
    {
        public class DayTotals
        {
            public long Input, Output, CacheCreate, CacheRead;
            public int Requests;
            public long Total { get { return Input + Output + CacheCreate + CacheRead; } }
        }

        class Record
        {
            public DateTime Day;
            public long Input, Output, CacheCreate, CacheRead;
        }

        readonly Dictionary<string, long> offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Record> records = new Dictionary<string, Record>();
        readonly Dictionary<DateTime, DayTotals> days = new Dictionary<DateTime, DayTotals>();

        public DayTotals Day(DateTime day)
        {
            DayTotals t;
            return days.TryGetValue(day.Date, out t) ? t : new DayTotals();
        }

        public void Scan()
        {
            string root = Path.Combine(Paths.ClaudeConfigDir, "projects");
            if (!Directory.Exists(root)) return;
            root = Path.GetFullPath(root);
            if (!root.StartsWith(@"\\")) root = @"\\?\" + root;   // 260자가 넘는 대화 기록 경로도 읽는다
            DateTime cutoff = DateTime.Now.Date.AddDays(-1);
            foreach (var file in Transcripts(root))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTime < cutoff) continue;
                    long offset;
                    offsets.TryGetValue(file, out offset);
                    if (info.Length < offset) offset = 0;
                    if (info.Length == offset) continue;
                    offsets[file] = ReadFrom(file, offset);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Prune();
        }

        // 읽을 수 없는 폴더는 건너뛰고 나머지를 센다
        static IEnumerable<string> Transcripts(string root)
        {
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                string folder = folders.Pop();
                string[] files;
                try
                {
                    files = Directory.GetFiles(folder, "*.jsonl");
                    foreach (var sub in Directory.GetDirectories(folder)) folders.Push(sub);
                }
                catch (IOException) { if (folder == root) throw; continue; }   // 전체를 못 읽으면 0으로 보이지 않게 알린다
                catch (UnauthorizedAccessException) { if (folder == root) throw; continue; }
                foreach (var file in files) yield return file;
            }
        }

        long ReadFrom(string file, long offset)
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                var line = new MemoryStream();
                var buffer = new byte[1 << 20];
                long pos = offset, consumed = offset;
                int n;
                while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    int start = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (buffer[i] != (byte)'\n') continue;
                        line.Write(buffer, start, i - start);
                        ProcessLine(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                        line.SetLength(0);
                        start = i + 1;
                        consumed = pos + i + 1;
                    }
                    line.Write(buffer, start, n - start);
                    pos += n;
                }
                return consumed;   // 아직 끝나지 않은 마지막 줄은 다음 스캔에서 다시 읽는다
            }
        }

        void ProcessLine(string line)
        {
            if (line.IndexOf("\"assistant\"", StringComparison.Ordinal) < 0) return;
            if (line.IndexOf("\"usage\"", StringComparison.Ordinal) < 0) return;
            object o;
            try { o = Json.Parse(line); }
            catch { return; }
            if (Json.Str(o, "type") != "assistant") return;
            var usage = Json.Obj(o, "message", "usage");
            if (usage == null) return;
            if (Json.Str(o, "message", "model") == "<synthetic>") return;

            DateTime ts;
            if (!DateTime.TryParse(Json.Str(o, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out ts)) return;

            var rec = new Record();
            rec.Day = ts.ToLocalTime().Date;
            rec.Input = (long)(Json.Num(usage, "input_tokens") ?? 0);
            rec.Output = (long)(Json.Num(usage, "output_tokens") ?? 0);
            rec.CacheCreate = (long)(Json.Num(usage, "cache_creation_input_tokens") ?? 0);
            rec.CacheRead = (long)(Json.Num(usage, "cache_read_input_tokens") ?? 0);

            // 같은 응답이 콘텐츠 블록마다 여러 줄로 기록되므로 message id + requestId로 중복 제거
            string id = (Json.Str(o, "message", "id") ?? "") + ":" + (Json.Str(o, "requestId") ?? "");
            Record old;
            if (id != ":" && records.TryGetValue(id, out old))
            {
                if (rec.Output <= old.Output && rec.Input + rec.CacheCreate + rec.CacheRead <= old.Input + old.CacheCreate + old.CacheRead) return;
                rec.Day = old.Day;   // 자정을 넘긴 응답도 처음 기록된 날에 둔다. 요청 수와 토큰이 갈라지지 않게
                Add(old, -1);
                Add(rec, 0);
                records[id] = rec;
                return;
            }
            if (id != ":") records[id] = rec;
            Add(rec, 1);
        }

        void Add(Record r, int requestDelta)
        {
            DayTotals t;
            if (!days.TryGetValue(r.Day, out t)) days[r.Day] = t = new DayTotals();
            long sign = requestDelta < 0 ? -1 : 1;
            t.Input += sign * r.Input;
            t.Output += sign * r.Output;
            t.CacheCreate += sign * r.CacheCreate;
            t.CacheRead += sign * r.CacheRead;
            if (requestDelta > 0) t.Requests++;
        }

        void Prune()
        {
            DateTime keep = DateTime.Now.Date.AddDays(-7);
            var oldDays = new List<DateTime>();
            foreach (var d in days.Keys) if (d < keep) oldDays.Add(d);
            foreach (var d in oldDays) days.Remove(d);
            var oldIds = new List<string>();
            foreach (var kv in records) if (kv.Value.Day < keep) oldIds.Add(kv.Key);
            foreach (var id in oldIds) records.Remove(id);
        }
    }

    // 한도 %는 두 경로 중 더 최근 값을 쓴다:
    //  1) claude -p "/usage" : 공식 CLI의 로컬 명령. 모델 호출 없이 주기적으로 조회 (모델 전용 한도 포함)
    //  2) statusLine 스냅샷  : 터미널 세션이 돌 때 실시간으로 갱신
    class ClaudeProvider : Provider
    {
        // "{제목}: N% used · resets {날짜}" 형태의 줄을 모두 읽는다. 플랜에 따라 나오는 줄이 다르다:
        //   Current session / Current week (all models)        : 모든 구독
        //   Current week (Sonnet only)                         : Max, Team
        //   Current week (<모델 이름>)                          : 모델 전용 주간 한도가 있는 플랜
        // 아직 모르는 제목이 나와도 그대로 표시한다.
        static readonly Regex UsageLine = new Regex(
            @"^\s*([^:\n]{2,80}?)\s*:\s*(\d+(?:\.\d+)?)%\s*used(?:.*?\bresets\s+(.+?))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        static readonly Regex WeekScope = new Regex(@"^Current week\s*\(([^)]*)\)$", RegexOptions.IgnoreCase);

        readonly ClaudeTokenScanner scanner = new ClaudeTokenScanner();
        DateTime usageLastRun = DateTime.MinValue;
        bool usageDisabled;
        List<CachedWindow> usageWindows;
        DateTime? usageAt;
        Func<string> usageError;
        bool needsLogin;
        bool noPlanLogin;   // 로그인은 됐지만 플랜 정보와 한도를 주지 않는 로그인
        string plan;

        // ~/.claude.json cachedUsageUtilization 캐시 (Fable 등 모델별 한도)
        DateTime utilFileTime = DateTime.MinValue;
        List<CachedWindow> utilCache;
        DateTime? utilCapturedAt;

        // statusLine 스냅샷 캐시: 파일이 바뀌었을 때만 다시 읽는다
        DateTime snapFileTime = DateTime.MinValue;
        List<CachedWindow> snapCache;
        DateTime? snapCapturedAt;
        string snapModel;
        string cliExe;
        bool cliIsScript;
        bool subscriber;
        const string UsagePageUrl = "https://claude.ai/settings/usage";

        // 지금 로그인한 계정·플랜을 처음 본 시각. 그 전에 저장된 한도는 다른 계정 것일 수 있어 표시하지 않는다
        string accountKey;
        DateTime accountSince = DateTime.MinValue;

        public ClaudeProvider()
        {
            Name = "Claude Code";
            Accent = Color.FromArgb(217, 119, 87);
            IntervalSec = 20;
            LoadAccount();
        }

        public override ServiceStatus Fetch()
        {
            bool force = ForceRefresh || LoginWatchUntil > DateTime.UtcNow;   // 로그인을 기다리는 동안은 조회 간격과 관계없이 확인한다
            ForceRefresh = false;
            if (force) snapFileTime = DateTime.MinValue;   // 연동을 해제했으면 스냅샷 값을 버린다

            var s = NewStatus();
            if (!usageDisabled && (force || LimitIntervalSec > 0 && (DateTime.UtcNow - usageLastRun).TotalSeconds >= LimitIntervalSec))
            {
                usageLastRun = DateTime.UtcNow;
                RunUsageCommand();
            }

            if (needsLogin)
            {
                s.NeedLogin("claude auth login", cliExe, cliIsScript, "auth login");
            }
            else
            {
                RefreshUtilIfChanged();
                RefreshSnapshotIfChanged();
                s.Badge = plan ?? (IsCurrentAccount(snapCapturedAt) ? snapModel : null);

                // 같은 한도가 여러 출처에 있으면 더 최근 값을 쓴다:
                //  cachedUsageUtilization (Fable 등 모델별 한도 포함), /usage 결과, statusLine 스냅샷
                var sources = new List<KeyValuePair<DateTime, List<CachedWindow>>>();
                AddSource(sources, utilCache, utilCapturedAt);
                AddSource(sources, usageWindows, usageAt);
                AddSource(sources, snapCache, snapCapturedAt);
                sources.Sort((x, y) => x.Key.ToUniversalTime().CompareTo(y.Key.ToUniversalTime()));   // 서머타임이 끝날 때 시계가 뒤로 가도 순서가 바뀌지 않는다

                var rows = new List<CachedWindow>();
                DateTime? latestAt = null;
                foreach (var source in sources)
                {
                    foreach (var w in source.Value)
                    {
                        int i = rows.FindIndex(r => r.Key == w.Key);
                        if (i >= 0) rows[i] = w;
                        else rows.Add(w);
                    }
                    latestAt = source.Key;
                }
                s.UpdatedAt = latestAt;
                foreach (var w in rows) s.Windows.Add(w.ToWindow());
                if (noPlanLogin && rows.Count == 0)
                {
                    s.NeedLogin("claude auth login", cliExe, cliIsScript, "auth login");
                    s.LoginNote = L.T("이 로그인으로는 한도를 볼 수 없음");
                }
                else if (usageError != null && !usageDisabled) s.Lines.Add(L.F("한도 %: {0}", usageError()));
                if (subscriber)
                {
                    s.WebLinkText = L.T("사용 크레딧 확인 (claude.ai)");
                    s.WebLinkUrl = UsagePageUrl;
                }
            }

            try
            {
                scanner.Scan();
                var today = scanner.Day(DateTime.Now);
                s.Lines.Add(L.F("오늘 토큰 {0} · 출력 {1} · 요청 {2}회", Fmt.Tokens(today.Total), Fmt.Tokens(today.Output), today.Requests));
                if (today.Requests > 0) s.Active = true;
            }
            catch (Exception ex)
            {
                s.Error = L.F("기록 읽기 실패: {0}", ex.Message);
                s.ErrorIsLocal = true;
            }
            return s;
        }

        bool IsCurrentAccount(DateTime? capturedAt)
        {
            return capturedAt.HasValue && capturedAt.Value.ToUniversalTime() >= accountSince.ToUniversalTime();
        }

        void AddSource(List<KeyValuePair<DateTime, List<CachedWindow>>> sources, List<CachedWindow> windows, DateTime? capturedAt)
        {
            if (windows != null && IsCurrentAccount(capturedAt))
                sources.Add(new KeyValuePair<DateTime, List<CachedWindow>>(capturedAt.Value, windows));
        }

        static string AccountPath
        {
            get { return Path.Combine(Paths.DataDir, "claude_account.json"); }
        }

        void LoadAccount()
        {
            try
            {
                if (!File.Exists(AccountPath)) return;
                var saved = Json.Parse(File.ReadAllText(AccountPath, Encoding.UTF8));
                double? since = Json.Num(saved, "since");
                if (!since.HasValue) return;
                accountKey = Json.Str(saved, "key");
                accountSince = Fmt.FromUnix(since.Value);
            }
            catch (Exception)
            {
                accountKey = null;   // 읽을 수 없으면 다음 조회에서 새 계정으로 보고 다시 기록한다
            }
        }

        // 계정이나 플랜이 바뀌면 그 시각을 기록한다. 이메일·조직 ID는 해시로만 저장한다
        void TrackAccount(object auth)
        {
            if (auth == null) return;
            var parts = new List<string>();
            foreach (var field in new[] { "authMethod", "orgId", "email", "subscriptionType", "planTier" })
                parts.Add(Json.Str(auth, field) ?? "");
            string key;
            using (var sha = SHA256.Create())
                key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", parts)))).Replace("-", "");
            if (key == accountKey) return;

            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            accountKey = key;
            accountSince = Fmt.FromUnix(now);
            var saved = new Dictionary<string, object>();
            saved["key"] = key;
            saved["since"] = now;
            Paths.WriteAtomic(AccountPath, Json.Stringify(saved, true));
        }

        void RunUsageCommand()
        {
            bool isScript;
            string exe = Cli.Find("claude", new[]
            {
                Path.Combine(Paths.Home, @".local\bin\claude.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"npm\claude.cmd"),
            }, out isScript);
            cliExe = exe;
            cliIsScript = isScript;
            if (exe == null)
            {
                needsLogin = false;
                noPlanLogin = false;
                usageWindows = null;
                subscriber = false;
                usageError = () => L.F("{0} CLI를 찾을 수 없음", "claude");
                plan = null;
                return;
            }

            try
            {
                string stderr;
                var auth = Cli.ParseJson(Cli.Run(exe, isScript, "auth status --json", 15, out stderr));
                object loggedIn = Json.Get(auth, "loggedIn");
                if (loggedIn is bool && !(bool)loggedIn)
                {
                    needsLogin = true;
                    noPlanLogin = false;
                    usageWindows = null;
                    usageError = null;
                    plan = null;
                    return;
                }
                if (auth != null) needsLogin = false;   // 응답을 못 읽었으면 로그인 여부를 바꾸지 않는다
                TrackAccount(auth);
                string subscription = Json.Str(auth, "subscriptionType");
                string planTier = Json.Str(auth, "planTier");
                string method = Json.Str(auth, "authMethod") ?? "";
                if (auth != null)   // 응답을 못 읽었으면 알고 있던 플랜을 그대로 둔다
                {
                    plan = Fmt.PlanName(subscription, planTier);
                    subscriber = !string.IsNullOrEmpty(subscription) && method.IndexOf("api", StringComparison.OrdinalIgnoreCase) < 0;
                }
                if (!string.IsNullOrEmpty(subscription)) noPlanLogin = false;
                if (method.IndexOf("api", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    noPlanLogin = false;
                    usageWindows = null;
                    usageError = () => L.T("API 키 사용 중: 구독 한도 없음");
                    return;
                }

                // --safe-mode: 훅·플러그인·MCP를 불러오지 않아 빠르다 (기본 실행은 제한 시간을 넘기기도 한다)
                var root = Cli.ParseJson(Cli.Run(exe, isScript, "-p \"/usage\" --safe-mode --output-format json --no-session-persistence", 30, out stderr));
                var messages = root as object[];   // verbose 설정이면 메시지 목록으로 온다
                if (messages != null) root = Array.FindLast(messages, m => Json.Str(m, "type") == "result");
                bool answered = messages != null && root == null && Array.Exists(messages, m => Json.Str(m, "type") == "assistant");
                if (root == null && !answered)
                {
                    usageError = () => L.T("/usage 결과를 읽을 수 없음");
                    return;
                }
                double? turns = Json.Num(root, "num_turns");
                if (answered || Json.Str(root, "local_command") != "usage" || (turns.HasValue && turns.Value > 0))
                {
                    usageDisabled = true;
                    needsLogin = false;   // 더는 확인하지 않으므로 예전 로그인 안내를 남기지 않는다
                    noPlanLogin = false;
                    usageError = () => L.T("이 버전은 /usage 비대화형 조회를 지원하지 않음");
                    return;
                }

                var windows = new List<CachedWindow>();
                string text = (Json.Str(root, "result") ?? "").Replace("\r", "");
                foreach (Match m in UsageLine.Matches(text))
                {
                    double pct = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    windows.Add(Row(m.Groups[1].Value.Trim(), pct, ParseReset(m.Groups[3].Value, m.Groups[1].Value.Trim().Equals("Current session", StringComparison.OrdinalIgnoreCase))));
                }
                if (windows.Count == 0 && (subscriber || auth == null))
                {
                    usageError = () => L.T("/usage 결과를 읽을 수 없음");
                    return;
                }
                if (windows.Count == 0)
                {
                    usageWindows = null;
                    noPlanLogin = string.IsNullOrEmpty(subscription);
                    usageError = () => L.T("구독 한도 정보 없음");
                    return;
                }
                needsLogin = false;
                noPlanLogin = false;
                usageWindows = windows;
                usageAt = DateTime.Now;
                usageError = null;
            }
            catch (TimeoutException)
            {
                usageError = () => L.T("/usage 응답 시간 초과");
            }
            catch (Exception ex)
            {
                usageError = () => L.F("/usage 실패: {0}", ex.Message);
            }
        }

        static CachedWindow Row(string title, double pct, DateTime? resets)
        {
            if (title.Equals("Current session", StringComparison.OrdinalIgnoreCase))
                return new CachedWindow("five_hour", null, () => L.T("5시간"), pct, resets);
            if (title.Equals("Current week", StringComparison.OrdinalIgnoreCase))
                return new CachedWindow("seven_day", null, () => L.T("주간"), pct, resets);
            var scope = WeekScope.Match(title);
            if (scope.Success)
            {
                string name = scope.Groups[1].Value.Trim();
                if (name.Equals("all models", StringComparison.OrdinalIgnoreCase))
                    return new CachedWindow("seven_day", null, () => L.T("주간"), pct, resets);
                name = Regex.Replace(name, @"\s+only$", "", RegexOptions.IgnoreCase);
                return new CachedWindow("week:" + name.ToLowerInvariant(), null, () => L.F("주간 {0}", name), pct, resets);
            }
            return new CachedWindow("other:" + title, null, () => title, pct, resets);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SystemTime { public short Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

        [DllImport("kernel32.dll")] static extern void GetLocalTime(out SystemTime time);

        static DateTime? ParseReset(string text, bool session)
        {
            if (string.IsNullOrEmpty(text)) return null;
            text = Regex.Replace(text, @"\s*\([^)]*\)\s*$", "").Trim();
            text = Regex.Replace(text, @"(am|pm)\b", m => m.Value.ToUpperInvariant(), RegexOptions.IgnoreCase);
            var formats = new[]
            {
                "MMM d, h:mmtt", "MMM d, htt", "MMM d h:mmtt", "MMM d htt", "MMM d",
                "MMMM d, h:mmtt", "MMMM d, htt", "MMMM d",
                "MMM d, yyyy, h:mmtt", "MMM d, yyyy h:mmtt", "MMM d, yyyy, htt", "MMM d, yyyy htt", "MMM d, yyyy",
                "h:mmtt", "htt",
            };
            DateTime dt;
            if (!DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out dt)) return null;
            // .NET은 시작할 때의 시간대를 계속 쓰지만 CLI는 지금 시간대로 출력한다. 실제 시계로 비교한 뒤 차이를 뺀다
            SystemTime st;
            GetLocalTime(out st);
            var now = new DateTime(st.Year, st.Month, st.Day, st.Hour, st.Minute, st.Second, DateTimeKind.Local);
            var shift = TimeSpan.FromMinutes(Math.Round((now - DateTime.Now).TotalMinutes));
            bool hasDate = Regex.IsMatch(text, @"^[A-Za-z]{3}");
            bool hasYear = Regex.IsMatch(text, @"\d{4}");
            // 분 단위로 오는 시각이라 막 지난 5시간 리셋은 내일로 넘기지 않는다. 주간 한도는 정말 내일일 수 있다
            int margin = session ? 2 : 0;
            if (!hasDate)
            {
                dt = now.Date + dt.TimeOfDay;
                if (dt < now.AddMinutes(-margin)) dt = dt.AddDays(1);
                else if (dt > now.AddDays(1).AddMinutes(-margin)) dt = dt.AddDays(-1);
            }
            else if (!hasYear && dt < now.AddDays(-1))
            {
                dt = dt.AddYears(1);
            }
            dt = dt - shift;
            // 서머타임이 끝날 때 두 번 오는 시각을 .NET은 뒤의 것(표준시)으로 본다. 앞의 것이 아직 지나지 않았으면 앞의 것을 쓴다
            if (TimeZoneInfo.Local.IsAmbiguousTime(dt))
            {
                var offsets = TimeZoneInfo.Local.GetAmbiguousTimeOffsets(dt);
                var first = DateTime.SpecifyKind(dt - (offsets[0] > offsets[1] ? offsets[0] : offsets[1]), DateTimeKind.Utc);
                if (first >= DateTime.UtcNow.AddMinutes(-margin)) return first.ToLocalTime();
            }
            return dt;
        }

        void RefreshUtilIfChanged()
        {
            DateTime written;
            try
            {
                string path = Paths.ClaudeJson;
                var fi = new FileInfo(path);
                if (!fi.Exists) return;
                if (fi.LastWriteTimeUtc == utilFileTime) return;
                written = fi.LastWriteTimeUtc;
            }
            catch { return; }
            DateTime? capturedAt;
            bool ok;
            var list = ReadCachedUtilization(out capturedAt, out ok);
            if (!ok) return;   // 다른 프로세스가 쓰는 중일 수 있다. 이전 값을 두고 다음 조회 때 다시 읽는다
            utilFileTime = written;
            utilCache = list;
            utilCapturedAt = capturedAt;
        }

        void RefreshSnapshotIfChanged()
        {
            DateTime written;
            try
            {
                var fi = new FileInfo(Paths.ClaudeSnapshot);
                if (!fi.Exists) return;
                if (fi.LastWriteTimeUtc == snapFileTime) return;
                written = fi.LastWriteTimeUtc;
            }
            catch { return; }
            DateTime? capturedAt;
            string model;
            bool ok;
            var list = ReadSnapshot(out capturedAt, out model, out ok);
            if (!ok) return;   // RefreshUtilIfChanged와 같이 이전 값을 두고 다음 조회 때 다시 읽는다
            snapFileTime = written;
            snapCache = list;
            snapCapturedAt = capturedAt;
            snapModel = model;
        }

        static List<CachedWindow> ReadCachedUtilization(out DateTime? fetchedAt, out bool ok)
        {
            fetchedAt = null;
            ok = true;
            try
            {
                string path = Paths.ClaudeJson;
                if (!File.Exists(path)) return null;
                var root = Json.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (root == null) return null;
                var cache = Json.Obj(root, "cachedUsageUtilization");
                if (cache == null) return null;

                double? fetchedMs = Json.Num(cache, "fetchedAtMs");
                if (fetchedMs.HasValue)
                    fetchedAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                        .AddMilliseconds(fetchedMs.Value).ToLocalTime();

                var util = Json.Obj(cache, "utilization");
                if (util == null) return null;

                var list = new List<CachedWindow>();

                var fh = Json.Obj(util, "five_hour");
                if (fh != null)
                {
                    double? pct = Json.Num(fh, "utilization_precise");
                    if (pct.HasValue)
                        list.Add(new CachedWindow("five_hour", null, () => L.T("5시간"),
                            Math.Round(pct.Value), ParseIso(Json.Str(fh, "resets_at"))));
                }

                var sd = Json.Obj(util, "seven_day");
                if (sd != null)
                {
                    double? pct = Json.Num(sd, "utilization_precise");
                    if (pct.HasValue)
                        list.Add(new CachedWindow("seven_day", null, () => L.T("주간"),
                            Math.Round(pct.Value), ParseIso(Json.Str(sd, "resets_at"))));
                }

                var limitsArr = Json.Get(util, "limits") as object[];
                if (limitsArr != null)
                {
                    foreach (var item in limitsArr)
                    {
                        var obj = item as IDictionary<string, object>;
                        if (obj == null) continue;
                        if (Json.Str(obj, "kind") != "weekly_scoped") continue;
                        string displayName = Json.Str(obj, "scope", "model", "display_name");
                        if (string.IsNullOrEmpty(displayName)) continue;
                        double? pct = Json.Num(obj, "percent_precise");
                        if (!pct.HasValue) continue;
                        string name = displayName;
                        list.Add(new CachedWindow("week:" + name.ToLowerInvariant(), null,   // Row()와 같은 키
                            () => L.F("주간 {0}", name),
                            Math.Round(pct.Value), ParseIso(Json.Str(obj, "resets_at"))));
                    }
                }
                return list.Count > 0 ? list : null;
            }
            catch
            {
                ok = false;
                return null;
            }
        }

        static DateTime? ParseIso(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out dto))
                return dto.LocalDateTime;
            return null;
        }

        static readonly string[] KnownLimitKeys = { "five_hour", "seven_day", "spend_limit" };

        static readonly Dictionary<string, Func<string>> KnownLimitLabels = new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase)
        {
            { "five_hour", () => L.T("5시간") },
            { "seven_day", () => L.T("주간") },
            { "spend_limit", () => L.T("지출") },
        };

        static readonly string[][] TimeSuffixes =
        {
            new[] { "five_hour", "5시간" },
            new[] { "seven_day", "주간" },
            new[] { "daily", "일간" },
            new[] { "weekly", "주간" },
            new[] { "monthly", "월간" },
        };

        // settings.json이나 스냅샷을 못 읽었으면 ok가 false다. 연결되지 않은 것과 구분한다
        static List<CachedWindow> ReadSnapshot(out DateTime? capturedAt, out string model, out bool ok)
        {
            capturedAt = null;
            model = null;
            ok = true;
            object snap = null;
            try
            {
                if (!ClaudeIntegration.IsConnected()) return null;
                if (File.Exists(Paths.ClaudeSnapshot))
                    snap = Json.Parse(File.ReadAllText(Paths.ClaudeSnapshot, Encoding.UTF8));
            }
            catch
            {
                ok = false;
                return null;
            }
            if (snap == null) return null;

            double? captured = Json.Num(snap, "captured_at");
            if (captured.HasValue) capturedAt = Fmt.FromUnix(captured.Value);
            model = Json.Str(snap, "model");
            var limits = Json.Obj(snap, "rate_limits");
            if (limits == null) return new List<CachedWindow>();

            var list = new List<CachedWindow>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in KnownLimitKeys)
            {
                var w = Json.Obj(limits, key);
                if (w == null) continue;
                seen.Add(key);
                Func<string> label;
                KnownLimitLabels.TryGetValue(key, out label);
                AddWindow(list, key, null, label, w);
            }

            foreach (var kv in limits)
            {
                if (seen.Contains(kv.Key)) continue;
                var w = kv.Value as IDictionary<string, object>;
                if (w == null || !Json.Num(w, "used_percentage").HasValue) continue;
                Func<string> group, label;
                ParseLimitKey(kv.Key, w, out group, out label);
                AddWindow(list, kv.Key, group, label, w);
            }

            return list;
        }

        static void ParseLimitKey(string key, IDictionary<string, object> w, out Func<string> group, out Func<string> label)
        {
            group = null;
            label = null;
            string explicit_ = Json.Str(w, "label") ?? Json.Str(w, "display_name");
            if (!string.IsNullOrEmpty(explicit_))
            {
                label = () => explicit_;
                return;
            }
            foreach (var ts in TimeSuffixes)
            {
                string suffix = ts[0], translated = ts[1];
                if (key.EndsWith("_" + suffix, StringComparison.OrdinalIgnoreCase) && key.Length > suffix.Length + 1)
                {
                    string prefix = key.Substring(0, key.Length - suffix.Length - 1);
                    string groupName = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(prefix.Replace('_', ' '));
                    group = () => groupName;
                    label = () => L.T(translated);
                    return;
                }
                if (string.Equals(key, suffix, StringComparison.OrdinalIgnoreCase))
                {
                    label = () => L.T(translated);
                    return;
                }
            }
            string humanized = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(key.Replace('_', ' '));
            label = () => humanized;
        }

        static void AddWindow(List<CachedWindow> list, string key, Func<string> group, Func<string> label, IDictionary<string, object> w)
        {
            if (w == null) return;
            double? resets = Json.Num(w, "resets_at");
            list.Add(new CachedWindow(key, group, label, Json.Num(w, "used_percentage"), resets.HasValue ? Fmt.FromUnix(resets.Value) : (DateTime?)null));
        }
    }
}
