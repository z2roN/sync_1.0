// ============================================================================
// z2roN_Sync  Program.cs - 폴더 동기화 (좌우 비교 · 최신 파일로 동기화 · 예약 실행)
//  - localhost:5907 웹 화면(투 패널) + 로그인, 작업 표시줄 트레이 아이콘으로 계속 실행(예약 동기화용)
//  - 미리 지정한 폴더 쌍(작업)을 여러 개 저장 / 시각 지정 또는 N분마다 자동 동기화
//  - 자료: 내 문서\z2roN_Sync\data.json
// ============================================================================
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

public class Cfg
{
    public string Theme { get; set; } = "";
    public int Port { get; set; } = 5907;
    public bool AutoStart { get; set; }
    public int KeepDays { get; set; } = 30;      // 보관함 보관 일수 (0 = 계속 보관)
}
public class UserRec { public string Id { get; set; } = ""; public string Salt { get; set; } = ""; public string Hash { get; set; } = ""; }
public class Db
{
    public Cfg S { get; set; } = new();
    public List<Job> Jobs { get; set; } = new();
    public List<Hst> Hist { get; set; } = new();
    public List<UserRec> Users { get; set; } = new();
}
public record LoginIn(string? Id, string? Pw);
public record PwIn(string? Old, string? New);
public record DirIn(string? Dir, string? NetUser, string? NetPw);
public record JobIn(string? Id, string? Name, string? Left, string? Right, string? Mode, bool? Sub, string? Exclude, bool? Mirror, bool? Archive, bool? Enabled,
                    string? SType, int? Every, string? Times, List<int>? Days, string? NetUser, string? NetPw, bool? ClearPw);
public record CmpIn(string? JobId, string? Left, string? Right, string? Mode, bool? Sub, string? Exclude, bool? Mirror, string? NetUser, string? NetPw);
public record SyncIn(string? JobId, string? Name, string? Left, string? Right, string? Mode, bool? Sub, string? Exclude, bool? Mirror, bool? Archive,
                     string? NetUser, string? NetPw, List<SItem>? Items);

static class Program
{
    public const string Ver = "0.1.0";
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "z2roN_Sync");
    static string DbFile => Path.Combine(Data, "data.json");
    static readonly object Lk = new();
    static Db D = new();
    static readonly Dictionary<string, string> Sess = new();
    static int fails; static DateTime lockUntil = DateTime.MinValue;
    static readonly JsonSerializerOptions JO = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static NotifyIcon? ni;

    // 실행 상태 (한 번에 한 작업)
    static RunSt Cur = new();
    static readonly object RunLk = new();
    static CancellationTokenSource Cts = new();

    [STAThread]
    static void Main(string[] args)
    {
        Directory.CreateDirectory(Data);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var mtx = new Mutex(true, "z2roN_Sync_single_instance", out var first);
        if (!first)
        {
            try { var pf = Path.Combine(Data, "port.txt"); if (File.Exists(pf) && !args.Contains("--tray")) OpenUrl("http://localhost:" + File.ReadAllText(pf).Trim()); } catch { }
            return;
        }
        Load();
        int port = D.S.Port is < 1024 or > 65000 ? 5907 : D.S.Port;
        for (int i = 0; i < 30 && !Free(port); i++) port++;
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot") });
        b.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
        b.Logging.ClearProviders();
        var app = b.Build();
        app.Use(async (c, next) =>
        {
            var host = c.Request.Host.Host;
            if (host != "localhost" && host != "127.0.0.1" && host != "[::1]") { c.Response.StatusCode = 403; return; }
            var path = c.Request.Path.Value ?? "";
            if (path.StartsWith("/api/") && path != "/api/login" && path != "/api/state")
            {
                if (Who(c) == null) { c.Response.StatusCode = 401; await c.Response.WriteAsync("{\"error\":\"로그인이 필요합니다.\"}"); return; }
                if (c.Request.Method != "GET" && c.Request.Headers["X-ZS"] != "1") { c.Response.StatusCode = 403; return; }
            }
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = x => x.Context.Response.Headers["Cache-Control"] = "no-cache" });
        Map(app);
        app.Start();
        try { File.WriteAllText(Path.Combine(Data, "port.txt"), port.ToString()); } catch { }
        var url = "http://localhost:" + port;
        if (!args.Contains("--tray")) new Thread(() => { Thread.Sleep(900); OpenUrl(url); }) { IsBackground = true }.Start();
        new Thread(Scheduler) { IsBackground = true }.Start();

        Application.EnableVisualStyles();
        ni = new NotifyIcon { Text = "z2roN 폴더 동기화", Visible = true };
        try { ni.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") ?? System.Drawing.SystemIcons.Application; } catch { ni.Icon = System.Drawing.SystemIcons.Application; }
        var menu = new ContextMenuStrip();
        menu.Items.Add("화면 열기", null, (s, e) => OpenUrl(url));
        menu.Items.Add("종료", null, (s, e) =>
        {
            if (Cur.Busy && MessageBox.Show("동기화가 진행 중입니다. 그래도 종료할까요?", "z2roN_Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ni!.Visible = false; Environment.Exit(0);
        });
        ni.ContextMenuStrip = menu;
        ni.DoubleClick += (s, e) => OpenUrl(url);
        Application.Run();
        ni.Visible = false;
    }

    static bool Free(int p) { try { var l = new TcpListener(IPAddress.Loopback, p); l.Start(); l.Stop(); return true; } catch { return false; } }
    static void OpenUrl(string u) { try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { } }
    static void ExitSoon() { new Thread(() => { Thread.Sleep(600); try { if (ni != null) ni.Visible = false; } catch { } Environment.Exit(0); }) { IsBackground = true }.Start(); }
    static void Balloon(string title, string text) { try { ni?.ShowBalloonTip(5000, title, text, ToolTipIcon.Info); } catch { } }

    static void SetAutoStart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k == null) return;
            if (on) k.SetValue("z2roN_Sync", "\"" + Environment.ProcessPath + "\" --tray"); else k.DeleteValue("z2roN_Sync", false);
        }
        catch { }
    }

    // ---------------- 저장 / 로그인 ----------------
    static void Load()
    {
        try { if (File.Exists(DbFile)) D = JsonSerializer.Deserialize<Db>(File.ReadAllText(DbFile), JO) ?? new Db(); } catch { D = new Db(); }
        if (D.Users.Count == 0) D.Users.Add(NewUser("admin", "admin1234"));
        Save();
    }
    static void Save() { lock (Lk) { try { File.WriteAllText(DbFile + ".tmp", JsonSerializer.Serialize(D, JO), new UTF8Encoding(false)); File.Move(DbFile + ".tmp", DbFile, true); } catch { } } }
    static string H(string pw, string salt) => Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pw), Convert.FromHexString(salt), 100000, HashAlgorithmName.SHA256, 32));
    static UserRec NewUser(string id, string pw) { var s = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)); return new UserRec { Id = id, Salt = s, Hash = H(pw, s) }; }
    static string? Who(HttpContext c) { var t = c.Request.Cookies["zs"]; lock (Lk) { return t != null && Sess.TryGetValue(t, out var u) ? u : null; } }
    static IResult Err(string m, int code = 400) => Results.Json(new { error = m }, statusCode: code);
    static string Enc(string s) => string.IsNullOrEmpty(s) ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    static string Dec(string s) { try { return string.IsNullOrEmpty(s) ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); } catch { return ""; } }

    static (int code, string text) RunCmd(string exe, string args, int timeoutMs = 25000)
    {
        var enc = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = enc, StandardErrorEncoding = enc };
        using var pr = Process.Start(psi)!; var so = pr.StandardOutput.ReadToEndAsync(); var se = pr.StandardError.ReadToEndAsync();
        if (!pr.WaitForExit(timeoutMs)) { try { pr.Kill(); } catch { } return (-1, "시간 초과"); }
        return (pr.ExitCode, ((so.Result ?? "") + " " + (se.Result ?? "")).Trim());
    }

    // 네트워크 폴더(\\서버\공유) 계정 접속
    static void NetConnect(string path, string user, string pwEnc)
    {
        if (string.IsNullOrWhiteSpace(user)) return;
        var m = Regex.Match(path ?? "", @"^\\\\[^\\]+\\[^\\]+"); if (!m.Success) return;
        var pw = Dec(pwEnc); if (user.Contains('"') || pw.Contains('"')) return;
        try { RunCmd("net", "use \"" + m.Value + "\" \"" + pw + "\" /user:\"" + user.Trim() + "\" /persistent:no", 20000); } catch { }
    }
    static void Connect(Job j) { NetConnect(j.Left, j.NetUser, j.NetPw); NetConnect(j.Right, j.NetUser, j.NetPw); }

    static string? Chk(Job j)
    {
        if (string.IsNullOrWhiteSpace(j.Left) || string.IsNullOrWhiteSpace(j.Right)) return "왼쪽/오른쪽 폴더를 모두 지정하세요.";
        try
        {
            var a = Path.GetFullPath(j.Left).TrimEnd('\\') + "\\"; var b = Path.GetFullPath(j.Right).TrimEnd('\\') + "\\";
            if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return "왼쪽과 오른쪽이 같은 폴더입니다.";
            if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)) return "한쪽 폴더가 다른 쪽 폴더 안에 들어 있습니다. 서로 다른 폴더를 지정하세요.";
        }
        catch { return "폴더 경로 형식이 올바르지 않습니다."; }
        return null;
    }

    static Job Build(string? jobId, string? left, string? right, string? mode, bool? sub, string? excl, bool? mir, string? nu, string? np, bool? arch)
    {
        Job? b; lock (Lk) b = string.IsNullOrEmpty(jobId) ? null : D.Jobs.FirstOrDefault(x => x.Id == jobId);
        var m = mode ?? b?.Mode ?? "both"; if (m != "l2r" && m != "r2l") m = "both";
        return new Job
        {
            Id = b?.Id ?? "", Name = b?.Name ?? "",
            Left = (left ?? b?.Left ?? "").Trim(), Right = (right ?? b?.Right ?? "").Trim(), Mode = m,
            Sub = sub ?? b?.Sub ?? true, Exclude = excl ?? b?.Exclude ?? "", Mirror = mir ?? b?.Mirror ?? false, Archive = arch ?? b?.Archive ?? true,
            NetUser = (nu ?? b?.NetUser ?? "").Trim(), NetPw = !string.IsNullOrEmpty(np) ? Enc(np) : (b?.NetPw ?? "")
        };
    }

    // ---------------- 예약 ----------------
    static List<TimeSpan> Tms(string? s)
    {
        var l = new List<TimeSpan>();
        foreach (var x in (s ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (TimeSpan.TryParse(x, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromHours(24)) l.Add(t);
        l.Sort(); return l;
    }
    static bool IsDue(Job j, DateTime now)
    {
        var last = j.LastRun ?? j.Created;
        if (j.SType == "interval") return (now - last).TotalMinutes >= Math.Max(1, j.Every);
        if (j.SType == "times")
        {
            var ts = Tms(j.Times);
            for (int d = -1; d <= 0; d++)
            {
                var date = now.Date.AddDays(d);
                if (!j.Days.Contains((int)date.DayOfWeek)) continue;
                foreach (var t in ts)
                {
                    var dt = date + t;
                    // 예정 시각이 지났고, 마지막 실행 이후이며, 6시간 이내(프로그램이 꺼져 있다가 켜진 경우 따라잡기)
                    if (dt <= now && dt > last && (now - dt).TotalHours <= 6) return true;
                }
            }
        }
        return false;
    }
    static DateTime? NextRun(Job j, DateTime now)
    {
        if (j.SType == "interval") return (j.LastRun ?? j.Created).AddMinutes(Math.Max(1, j.Every));
        if (j.SType == "times")
        {
            var ts = Tms(j.Times);
            for (int d = 0; d <= 7; d++)
            {
                var date = now.Date.AddDays(d);
                if (!j.Days.Contains((int)date.DayOfWeek)) continue;
                foreach (var t in ts) { var dt = date + t; if (dt > now) return dt; }
            }
        }
        return null;
    }

    static void Scheduler()
    {
        Thread.Sleep(8000);
        while (true)
        {
            try
            {
                var now = DateTime.Now; List<Job> due;
                lock (Lk) due = D.Jobs.Where(j => j.Enabled && j.SType != "none" && IsDue(j, now)).ToList();
                foreach (var j in due)
                {
                    if (!Begin(j.Name, "예약")) break;
                    lock (Lk) { var o = D.Jobs.FirstOrDefault(x => x.Id == j.Id); if (o != null) o.LastRun = DateTime.Now; }   // 실패해도 곧바로 다시 돌지 않게
                    Save();
                    RunJob(j, "예약", null);
                }
            }
            catch { }
            Thread.Sleep(20000);
        }
    }

    // ---------------- 실행 ----------------
    static bool Begin(string name, string src)
    {
        lock (RunLk)
        {
            if (Cur.Busy) return false;
            Cur = new RunSt { Busy = true, Name = name, Src = src, Start = DateTime.Now };
            Cts = new CancellationTokenSource();
            return true;
        }
    }

    // items 가 null 이면 직접 비교해서 기본 동작대로 실행
    static void RunJob(Job j, string src, List<SItem>? items)
    {
        var st = Cur; var ct = Cts.Token;
        try
        {
            Connect(j);
            var chk = Chk(j); if (chk != null) throw new Exception(chk);
            if (items == null)
            {
                Eng.Log(st, "비교 중…");
                var warn = new List<string>();
                var ents = Eng.Compare(j, warn, ct);
                foreach (var w in warn.Take(20)) Eng.Log(st, "주의 " + w);
                items = ents.Where(e => e.Act != "").Select(e => new SItem(e.Rel, e.Dir, e.Act)).ToList();
                if (src == "예약")
                {
                    int dels = items.Count(i => i.Act == "dl" || i.Act == "dr");
                    if (dels > 20 && dels > ents.Count * 0.3) throw new Exception("삭제 대상이 " + dels + "건으로 너무 많아 안전을 위해 중단했습니다. 화면에서 확인한 뒤 직접 실행하세요.");
                }
            }
            Eng.Log(st, "실행 " + items.Count + "건");
            Eng.Execute(j, items, j.Archive, st, ct);
            int keep; lock (Lk) keep = D.S.KeepDays;
            if (j.Archive) { Eng.CleanArch(j.Left, keep); Eng.CleanArch(j.Right, keep); }
            st.Msg = "복사 " + st.Copied + " · 삭제 " + st.Deleted + (st.Errors > 0 ? " · 오류 " + st.Errors : "") + " (" + (st.Bytes / 1048576.0).ToString("0.#") + " MB)";
        }
        catch (OperationCanceledException) { st.Msg = "취소했습니다. (" + st.Copied + "건 복사됨)"; Eng.Log(st, st.Msg); }
        catch (Exception e) { st.Errors++; st.Msg = "실패: " + e.Message; Eng.Log(st, st.Msg); }
        finally
        {
            st.End = DateTime.Now; st.Cur = "";
            lock (Lk)
            {
                D.Hist.Insert(0, new Hst { T = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Job = string.IsNullOrEmpty(st.Name) ? "(직접 지정)" : st.Name, Src = src, Copied = st.Copied, Deleted = st.Deleted, Errors = st.Errors, Msg = st.Msg });
                if (D.Hist.Count > 300) D.Hist.RemoveRange(300, D.Hist.Count - 300);
                var o = string.IsNullOrEmpty(j.Id) ? null : D.Jobs.FirstOrDefault(x => x.Id == j.Id);
                if (o != null) { o.LastRun = DateTime.Now; o.LastMsg = st.Msg; }
            }
            Save();
            lock (RunLk) st.Busy = false;
            if (src == "예약" && (st.Copied + st.Deleted + st.Errors > 0)) Balloon("z2roN 폴더 동기화 - " + st.Name, st.Msg);
        }
    }

    static object JobView(Job j) => new
    {
        j.Id, j.Name, j.Left, j.Right, j.Mode, j.Sub, j.Exclude, j.Mirror, j.Archive, j.Enabled, j.SType, j.Every, j.Times, j.Days, j.NetUser,
        hasPw = !string.IsNullOrEmpty(j.NetPw), j.LastRun, j.LastMsg, next = j.Enabled ? NextRun(j, DateTime.Now) : null
    };

    // ---------------- API ----------------
    static void Map(WebApplication app)
    {
        app.MapGet("/api/state", (HttpContext c) => Results.Json(new { ver = Ver, me = Who(c), s = D.S, data = Data, host = Environment.MachineName }));
        app.MapPost("/api/login", (LoginIn r, HttpContext c) =>
        {
            if (DateTime.Now < lockUntil) return Err("로그인 시도가 너무 많습니다. 잠시 후 다시 시도하세요.", 429);
            UserRec? u; lock (Lk) u = D.Users.FirstOrDefault(x => x.Id == (r.Id ?? "").Trim());
            if (u == null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(H(r.Pw ?? "", u.Salt)), Encoding.ASCII.GetBytes(u.Hash)))
            { if (++fails >= 5) { fails = 0; lockUntil = DateTime.Now.AddSeconds(30); } return Err("아이디 또는 암호가 맞지 않습니다.", 401); }
            fails = 0; var t = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)); lock (Lk) Sess[t] = u.Id;
            c.Response.Cookies.Append("zs", t, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Json(new { ok = true, me = u.Id, def = u.Id == "admin" && H("admin1234", u.Salt) == u.Hash });
        });
        // 로그아웃은 화면만 잠그고 프로그램(예약)은 계속 실행. 완전 종료는 /api/quit 또는 트레이 메뉴
        app.MapPost("/api/logout", (HttpContext c) => { var t = c.Request.Cookies["zs"]; lock (Lk) { if (t != null) Sess.Remove(t); } return Results.Json(new { ok = true }); });
        app.MapPost("/api/quit", () => { ExitSoon(); return Results.Json(new { ok = true, bye = true }); });
        app.MapPost("/api/pw", (PwIn r, HttpContext c) =>
        {
            var me = Who(c); UserRec? u; lock (Lk) u = D.Users.FirstOrDefault(x => x.Id == me);
            if (u == null || H(r.Old ?? "", u.Salt) != u.Hash) return Err("현재 암호가 맞지 않습니다.");
            if ((r.New ?? "").Length < 4) return Err("새 암호는 4자 이상으로 입력하세요.");
            lock (Lk) { var nu = NewUser(u.Id, r.New!); u.Salt = nu.Salt; u.Hash = nu.Hash; }
            Save(); return Results.Json(new { ok = true });
        });
        app.MapPut("/api/settings", (Cfg r) =>
        {
            lock (Lk) { D.S.Theme = r.Theme ?? ""; if (r.Port is >= 1024 and <= 65000) D.S.Port = r.Port; D.S.KeepDays = Math.Clamp(r.KeepDays, 0, 3650); D.S.AutoStart = r.AutoStart; }
            SetAutoStart(r.AutoStart);
            Save(); return Results.Json(new { ok = true, s = D.S });
        });

        // ---- 폴더 찾아보기 (드라이브 / 하위 폴더 목록)
        app.MapPost("/api/ls", (DirIn r) =>
        {
            var p = (r.Dir ?? "").Trim();
            try
            {
                if (p == "")
                {
                    var drives = new List<object>();
                    foreach (var d in DriveInfo.GetDrives())
                    {
                        try { drives.Add(new { name = d.Name, label = d.IsReady ? d.VolumeLabel : "", type = d.DriveType.ToString() }); } catch { drives.Add(new { name = d.Name, label = "", type = "" }); }
                    }
                    return Results.Json(new { dir = "", parent = "", drives, dirs = new List<string>() });
                }
                NetConnect(p, r.NetUser ?? "", Enc(r.NetPw ?? ""));
                var di = new DirectoryInfo(p);
                if (!di.Exists) return Err("폴더를 찾을 수 없습니다: " + p);
                var dirs = new List<string>();
                try { dirs = di.GetDirectories().Where(x => !x.Attributes.HasFlag(FileAttributes.Hidden) && !x.Attributes.HasFlag(FileAttributes.System) && x.Name != Eng.Arch).Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(); }
                catch (Exception e) { return Err("폴더를 열 수 없습니다: " + e.Message); }
                return Results.Json(new { dir = di.FullName, parent = di.Parent?.FullName ?? "", drives = new List<object>(), dirs });
            }
            catch (Exception e) { return Err("경로 오류: " + e.Message); }
        });

        // ---- 작업(미리 지정한 폴더 쌍)
        app.MapGet("/api/jobs", () => { lock (Lk) return Results.Json(D.Jobs.Select(JobView).ToList()); });
        app.MapPost("/api/jobs", (JobIn r) =>
        {
            var name = (r.Name ?? "").Trim(); if (name.Length == 0) return Err("작업 이름을 입력하세요.");
            var left = (r.Left ?? "").Trim(); var right = (r.Right ?? "").Trim();
            var chk = Chk(new Job { Left = left, Right = right }); if (chk != null) return Err(chk);
            var st = r.SType == "interval" || r.SType == "times" ? r.SType : "none";
            if (st == "times" && Tms(r.Times).Count == 0) return Err("실행 시각을 입력하세요. 예) 09:00, 18:30");
            lock (Lk)
            {
                if (D.Jobs.Any(x => x.Name == name && x.Id != r.Id)) return Err("같은 이름의 작업이 이미 있습니다.");
                Job? j = string.IsNullOrEmpty(r.Id) ? null : D.Jobs.FirstOrDefault(x => x.Id == r.Id);
                if (j == null) { j = new Job { Id = Guid.NewGuid().ToString("N")[..10], Created = DateTime.Now }; D.Jobs.Add(j); }
                j.Name = name; j.Left = left; j.Right = right;
                j.Mode = r.Mode == "l2r" || r.Mode == "r2l" ? r.Mode : "both";
                j.Sub = r.Sub ?? true; j.Exclude = r.Exclude ?? ""; j.Mirror = r.Mirror ?? false; j.Archive = r.Archive ?? true; j.Enabled = r.Enabled ?? true;
                j.SType = st; j.Every = Math.Clamp(r.Every ?? 60, 1, 10080); j.Times = r.Times ?? "";
                j.Days = (r.Days ?? new List<int>()).Where(d => d >= 0 && d <= 6).Distinct().OrderBy(d => d).ToList();
                j.NetUser = (r.NetUser ?? "").Trim();
                if (r.ClearPw == true || string.IsNullOrEmpty(j.NetUser)) j.NetPw = ""; else if (!string.IsNullOrEmpty(r.NetPw)) j.NetPw = Enc(r.NetPw);
                if (string.IsNullOrEmpty(r.Id)) j.LastRun = null;
            }
            Save(); return Results.Json(new { ok = true });
        });
        app.MapDelete("/api/jobs/{id}", (string id) => { lock (Lk) D.Jobs.RemoveAll(x => x.Id == id); Save(); return Results.Json(new { ok = true }); });
        app.MapPost("/api/jobs/{id}/enable", (string id, bool on) => { lock (Lk) { var j = D.Jobs.FirstOrDefault(x => x.Id == id); if (j != null) j.Enabled = on; } Save(); return Results.Json(new { ok = true }); });
        app.MapPost("/api/jobs/{id}/run", (string id) =>
        {
            Job? j; lock (Lk) j = D.Jobs.FirstOrDefault(x => x.Id == id);
            if (j == null) return Err("작업을 찾을 수 없습니다.");
            var copy = Build(id, null, null, null, null, null, null, null, null, null);
            if (!Begin(j.Name, "수동")) return Err("다른 동기화가 진행 중입니다.");
            Task.Run(() => RunJob(copy, "수동", null));
            return Results.Json(new { ok = true });
        });

        // ---- 비교 (좌우 목록)
        app.MapPost("/api/compare", (CmpIn r) =>
        {
            var j = Build(r.JobId, r.Left, r.Right, r.Mode, r.Sub, r.Exclude, r.Mirror, r.NetUser, r.NetPw, null);
            var chk = Chk(j); if (chk != null) return Err(chk);
            lock (RunLk) if (Cur.Busy) return Err("동기화가 진행 중입니다. 끝난 뒤 비교하세요.");
            try
            {
                Connect(j);
                var warn = new List<string>();
                var ents = Eng.Compare(j, warn, CancellationToken.None);
                return Results.Json(new { ok = true, items = ents, warn = warn.Take(30).ToList(), nwarn = warn.Count });
            }
            catch (Exception e) { return Err(e.Message); }
        });

        // ---- 선택한 동작 실행
        app.MapPost("/api/sync", (SyncIn r) =>
        {
            var j = Build(r.JobId, r.Left, r.Right, r.Mode, r.Sub, r.Exclude, r.Mirror, r.NetUser, r.NetPw, r.Archive);
            var chk = Chk(j); if (chk != null) return Err(chk);
            var items = (r.Items ?? new()).Where(i => i.Act is "lr" or "rl" or "dl" or "dr").ToList();
            if (items.Count == 0) return Err("실행할 항목이 없습니다.");
            if (!Begin((r.Name ?? j.Name) ?? "", "수동")) return Err("다른 동기화가 진행 중입니다.");
            Task.Run(() => RunJob(j, "수동", items));
            return Results.Json(new { ok = true });
        });
        app.MapGet("/api/run", () =>
        {
            var st = Cur;
            lock (st) return Results.Json(new { st.Busy, st.Name, st.Src, st.Total, st.Done, st.Copied, st.Deleted, st.Errors, st.Bytes, st.Cur, st.Msg, st.Start, st.End, log = st.Log.TakeLast(200).ToList() });
        });
        app.MapPost("/api/run/cancel", () => { try { Cts.Cancel(); } catch { } return Results.Json(new { ok = true }); });

        // ---- 기록
        app.MapGet("/api/hist", () => { lock (Lk) return Results.Json(D.Hist); });
        app.MapDelete("/api/hist", () => { lock (Lk) D.Hist.Clear(); Save(); return Results.Json(new { ok = true }); });

        // ---- 백업 / 복원 (작업 목록, 접속 암호는 제외)
        app.MapGet("/api/backup", (HttpContext c) =>
        {
            List<object> jobs; lock (Lk) jobs = D.Jobs.Select(j => (object)new { j.Id, j.Name, j.Left, j.Right, j.Mode, j.Sub, j.Exclude, j.Mirror, j.Archive, j.Enabled, j.SType, j.Every, j.Times, j.Days, j.NetUser }).ToList();
            var json = JsonSerializer.Serialize(new { app = "z2roN_Sync", ver = Ver, saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), settings = D.S, jobs }, JO);
            c.Response.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''z2roN_Sync_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".json";
            return Results.Text(json, "application/json; charset=utf-8");
        });
        app.MapPost("/api/restore", (JsonElement body, string? mode) =>
        {
            try
            {
                if (body.TryGetProperty("app", out var a) && a.GetString() != "z2roN_Sync") return Err("z2roN_Sync 백업 파일이 아닙니다.");
                var jobs = body.TryGetProperty("jobs", out var it) ? JsonSerializer.Deserialize<List<Job>>(it.GetRawText(), JO) ?? new() : new();
                int add = 0, upd = 0;
                lock (Lk)
                {
                    if (mode == "replace") D.Jobs.Clear();
                    foreach (var x in jobs)
                    {
                        x.NetPw = ""; if (string.IsNullOrEmpty(x.Id)) x.Id = Guid.NewGuid().ToString("N")[..10];
                        var o = D.Jobs.FirstOrDefault(y => y.Id == x.Id);
                        if (o != null) { x.NetPw = o.NetPw; x.LastRun = o.LastRun; x.LastMsg = o.LastMsg; D.Jobs[D.Jobs.IndexOf(o)] = x; upd++; } else { D.Jobs.Add(x); add++; }
                    }
                }
                Save(); return Results.Json(new { ok = true, added = add, updated = upd, total = jobs.Count });
            }
            catch (Exception e) { return Err("복원하지 못했습니다: " + e.Message); }
        });
    }
}
