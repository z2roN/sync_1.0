// ============================================================================
// z2roN_Sync  Engine.cs - 폴더 비교 / 동기화 엔진
//  - 좌우 폴더를 훑어서(Scan) 파일별 상태(같음/왼쪽 최신/오른쪽 최신/왼쪽만/오른쪽만/다름)를 만들고(Compare)
//    선택된 동작(→ ← 삭제)을 실행(Execute) 합니다.
//  - 덮어쓰거나 삭제되는 파일은 바로 지우지 않고 대상 폴더의 "_z2sync_보관\날짜_시간\" 으로 옮겨 둡니다.
// ============================================================================
using System.Text.RegularExpressions;

public class Job
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Left { get; set; } = "";
    public string Right { get; set; } = "";
    public string Mode { get; set; } = "both";        // both 양방향(최신) / l2r 왼→오 / r2l 오→왼
    public bool Sub { get; set; } = true;             // 하위 폴더 포함
    public string Exclude { get; set; } = "Thumbs.db;desktop.ini;~$*;*.tmp";
    public bool Mirror { get; set; }                  // 단방향일 때 받는 쪽에만 있는 파일 삭제(보관함으로 이동)
    public bool Archive { get; set; } = true;         // 덮어쓰기/삭제 전 보관
    public bool Enabled { get; set; } = true;         // 예약 사용
    public string SType { get; set; } = "none";       // none / interval / times
    public int Every { get; set; } = 60;              // interval: 분
    public string Times { get; set; } = "09:00";      // times: "09:00,13:30,18:00"
    public List<int> Days { get; set; } = new() { 1, 2, 3, 4, 5 };   // 0=일 … 6=토
    public string NetUser { get; set; } = "";         // 네트워크 폴더 접속 계정(선택)
    public string NetPw { get; set; } = "";           // DPAPI 암호화
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime? LastRun { get; set; }
    public string LastMsg { get; set; } = "";
}

public class FI { public bool Dir; public long Size; public long T; }

public class Ent
{
    public string Rel { get; set; } = "";
    public bool Dir { get; set; }
    public bool HasL { get; set; }
    public bool HasR { get; set; }
    public long LS { get; set; }
    public long LT { get; set; }
    public long RS { get; set; }
    public long RT { get; set; }
    public string St { get; set; } = "same";   // same newL newR onlyL onlyR diff
    public string Act { get; set; } = "";      // lr rl dl dr (빈 값 = 건너뜀)
}

public record SItem(string? Rel, bool Dir, string? Act);

public class RunSt
{
    public bool Busy { get; set; }
    public string Name { get; set; } = "";
    public string Src { get; set; } = "";
    public int Total { get; set; }
    public int Done { get; set; }
    public int Copied { get; set; }
    public int Deleted { get; set; }
    public int Errors { get; set; }
    public long Bytes { get; set; }
    public string Cur { get; set; } = "";
    public string Msg { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public List<string> Log { get; set; } = new();
}

public class Hst
{
    public string T { get; set; } = "";
    public string Job { get; set; } = "";
    public string Src { get; set; } = "";
    public int Copied { get; set; }
    public int Deleted { get; set; }
    public int Errors { get; set; }
    public string Msg { get; set; } = "";
}

static class Eng
{
    public const string Arch = "_z2sync_보관";
    const long Tol = 2000;   // 시간 오차 허용(ms) - NAS/FAT 는 시간이 2초 단위로 저장됨

    public static void Log(RunSt st, string m)
    {
        lock (st) { st.Log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + m); if (st.Log.Count > 600) st.Log.RemoveAt(0); }
    }

    // ---------- 제외 패턴 ----------
    public static List<(Regex re, bool rel)> Pats(string? s)
    {
        var l = new List<(Regex, bool)>();
        foreach (var raw in (s ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var x = raw.Trim().Replace('/', '\\'); if (x.Length == 0) continue;
            var rx = "^" + Regex.Escape(x).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            try { l.Add((new Regex(rx, RegexOptions.IgnoreCase), x.Contains('\\'))); } catch { }
        }
        return l;
    }
    static bool Excluded(List<(Regex re, bool rel)> pats, string name, string rel)
    {
        if (name.EndsWith(".z2tmp", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in pats) if (p.re.IsMatch(p.rel ? rel : name)) return true;
        return false;
    }

    // ---------- 폴더 훑기 ----------
    static Dictionary<string, FI> Scan(string root, Job j, List<(Regex re, bool rel)> pats, List<string> warn, CancellationToken ct)
    {
        var res = new Dictionary<string, FI>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>(); stack.Push("");
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var rel = stack.Pop(); var dir = rel == "" ? root : Path.Combine(root, rel);
            List<FileSystemInfo> en;
            try { en = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) { warn.Add(dir + " : " + e.Message); continue; }
            foreach (var f in en)
            {
                var name = f.Name; var r = rel == "" ? name : rel + "\\" + name;
                if (name == Arch) continue;
                if (Excluded(pats, name, r)) continue;
                try
                {
                    if (f is DirectoryInfo)
                    {
                        if (!j.Sub) continue;
                        if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;   // 바로가기/링크 폴더는 건너뜀(무한 반복 방지)
                        res[r] = new FI { Dir = true };
                        stack.Push(r);
                    }
                    else if (f is FileInfo fi)
                    {
                        res[r] = new FI { Size = fi.Length, T = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds() };
                    }
                }
                catch (Exception e) { warn.Add(r + " : " + e.Message); }
            }
        }
        return res;
    }

    // ---------- 비교 ----------
    public static List<Ent> Compare(Job j, List<string> warn, CancellationToken ct)
    {
        if (!Directory.Exists(j.Left)) throw new Exception("왼쪽 폴더를 찾을 수 없습니다: " + j.Left);
        if (!Directory.Exists(j.Right)) throw new Exception("오른쪽 폴더를 찾을 수 없습니다: " + j.Right);
        var pats = Pats(j.Exclude);
        var L = Scan(j.Left, j, pats, warn, ct);
        var R = Scan(j.Right, j, pats, warn, ct);
        var keys = new SortedSet<string>(L.Keys.Concat(R.Keys), StringComparer.OrdinalIgnoreCase);
        var res = new List<Ent>();
        foreach (var k in keys)
        {
            L.TryGetValue(k, out var a); R.TryGetValue(k, out var b);
            var e = new Ent { Rel = k, HasL = a != null, HasR = b != null, Dir = (a ?? b)!.Dir };
            if (a != null) { e.LS = a.Size; e.LT = a.T; }
            if (b != null) { e.RS = b.Size; e.RT = b.T; }
            if (a != null && b != null)
            {
                if (a.Dir && b.Dir) continue;                 // 양쪽에 있는 폴더는 목록에서 제외
                if (a.Dir != b.Dir) e.St = "diff";           // 한쪽은 폴더, 한쪽은 파일
                else
                {
                    long d = a.T - b.T;
                    bool tm = Math.Abs(d) <= Tol || (a.Size == b.Size && Math.Abs(Math.Abs(d) - 3600000) <= Tol);   // 서머타임 1시간 차이도 같은 것으로
                    if (tm && a.Size == b.Size) e.St = "same";
                    else if (tm) e.St = "diff";               // 시간은 같은데 크기가 다름
                    else e.St = d > 0 ? "newL" : "newR";
                }
            }
            else e.St = a != null ? "onlyL" : "onlyR";
            e.Act = Def(j, e);
            res.Add(e);
        }
        return res;
    }

    // 모드별 기본 동작
    static string Def(Job j, Ent e)
    {
        bool mix = e.St == "diff" && (e.Dir || !e.HasL || !e.HasR);
        switch (j.Mode)
        {
            case "l2r":
                return e.St switch
                {
                    "onlyL" or "newL" => "lr",
                    "newR" => j.Mirror ? "lr" : "",
                    "diff" => mix ? "" : "lr",
                    "onlyR" => j.Mirror ? "dr" : "",
                    _ => ""
                };
            case "r2l":
                return e.St switch
                {
                    "onlyR" or "newR" => "rl",
                    "newL" => j.Mirror ? "rl" : "",
                    "diff" => mix ? "" : "rl",
                    "onlyL" => j.Mirror ? "dl" : "",
                    _ => ""
                };
            default:
                return e.St switch { "onlyL" or "newL" => "lr", "onlyR" or "newR" => "rl", _ => "" };
        }
    }

    // ---------- 실행 ----------
    static string P(string root, string rel)
    {
        if (string.IsNullOrEmpty(rel)) throw new Exception("경로가 비어 있습니다.");
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var rr = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        if (!full.StartsWith(rr, StringComparison.OrdinalIgnoreCase)) throw new Exception("잘못된 경로: " + rel);
        return full;
    }
    static int Depth(string? r) => (r ?? "").Count(c => c == '\\');

    static void CopyFile(string src, string dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var tmp = dst + ".z2tmp";
        File.Copy(src, tmp, true);
        try { File.SetAttributes(tmp, FileAttributes.Normal); } catch { }
        File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(src));
        if (File.Exists(dst)) { try { File.SetAttributes(dst, FileAttributes.Normal); } catch { } }
        File.Move(tmp, dst, true);
    }

    static void ToArch(string root, string rel, string stamp)
    {
        var src = P(root, rel);
        var dst = Path.Combine(root, Arch, stamp, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        try { File.SetAttributes(src, FileAttributes.Normal); } catch { }
        File.Move(src, dst, true);
    }

    public static void Execute(Job j, List<SItem> items, bool archive, RunSt st, CancellationToken ct)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var order = items.Where(i => !string.IsNullOrEmpty(i.Act) && !string.IsNullOrEmpty(i.Rel)).ToList();
        st.Total = order.Count; st.Done = 0;
        void Do(SItem it, Action a)
        {
            ct.ThrowIfCancellationRequested();
            st.Cur = it.Rel ?? "";
            try { a(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { st.Errors++; Log(st, "오류 " + it.Rel + " : " + e.Message); }
            st.Done++;
        }
        bool Cp(SItem i) => i.Act == "lr" || i.Act == "rl";
        bool Dl(SItem i) => i.Act == "dl" || i.Act == "dr";

        // 1) 폴더 만들기
        foreach (var it in order.Where(i => i.Dir && Cp(i)).OrderBy(i => Depth(i.Rel)))
            Do(it, () => { Directory.CreateDirectory(P(it.Act == "lr" ? j.Right : j.Left, it.Rel!)); st.Copied++; Log(st, "폴더 " + (it.Act == "lr" ? "→ " : "← ") + it.Rel); });

        // 2) 파일 복사
        foreach (var it in order.Where(i => !i.Dir && Cp(i)))
            Do(it, () =>
            {
                bool lr = it.Act == "lr";
                string sr = lr ? j.Left : j.Right, dr = lr ? j.Right : j.Left;
                var src = P(sr, it.Rel!); var dst = P(dr, it.Rel!);
                if (!File.Exists(src)) throw new Exception("원본이 없습니다.");
                if (archive && File.Exists(dst)) ToArch(dr, it.Rel!, stamp);
                long len = new FileInfo(src).Length;
                CopyFile(src, dst);
                st.Bytes += len; st.Copied++;
                Log(st, "복사 " + (lr ? "→ " : "← ") + it.Rel);
            });

        // 3) 파일 삭제(보관함으로 이동)
        foreach (var it in order.Where(i => !i.Dir && Dl(i)))
            Do(it, () =>
            {
                var root = it.Act == "dl" ? j.Left : j.Right; var path = P(root, it.Rel!);
                if (File.Exists(path))
                {
                    if (archive) ToArch(root, it.Rel!, stamp);
                    else { try { File.SetAttributes(path, FileAttributes.Normal); } catch { } File.Delete(path); }
                    st.Deleted++; Log(st, "삭제 " + (it.Act == "dl" ? "(왼쪽) " : "(오른쪽) ") + it.Rel);
                }
            });

        // 4) 폴더 삭제(비어 있을 때만, 깊은 곳부터)
        foreach (var it in order.Where(i => i.Dir && Dl(i)).OrderByDescending(i => Depth(i.Rel)))
            Do(it, () =>
            {
                var root = it.Act == "dl" ? j.Left : j.Right; var path = P(root, it.Rel!);
                if (Directory.Exists(path))
                {
                    if (Directory.EnumerateFileSystemEntries(path).Any()) Log(st, "건너뜀(안이 비어 있지 않음) " + it.Rel);
                    else { Directory.Delete(path); st.Deleted++; Log(st, "폴더 삭제 " + it.Rel); }
                }
            });
    }

    // 오래된 보관함 정리
    public static void CleanArch(string root, int days)
    {
        if (days <= 0) return;
        try
        {
            var a = Path.Combine(root, Arch); if (!Directory.Exists(a)) return;
            foreach (var d in Directory.GetDirectories(a))
            {
                if (DateTime.TryParseExact(Path.GetFileName(d), "yyyyMMdd_HHmmss", null, System.Globalization.DateTimeStyles.None, out var t) && (DateTime.Now - t).TotalDays > days)
                { try { Directory.Delete(d, true); } catch { } }
            }
            if (!Directory.EnumerateFileSystemEntries(a).Any()) { try { Directory.Delete(a); } catch { } }
        }
        catch { }
    }
}
