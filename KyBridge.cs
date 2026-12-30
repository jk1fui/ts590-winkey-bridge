// KyBridge v2: N1MM+ などの「Kenwoodリグコン」と「WinKeyer」を 1 本の TS-590 COM にまとめる。
//   N1MM+ --仮想COM--> cat --\
//                             >-- KyBridge --> TS-590 の USB COM
//   N1MM+ --仮想COM--> wk  --/   (WinKeyer の文字を KY コマンドに変換)
// v2: 文字を手元に置き、打つ直前に 1 文字ずつ渡す。未送信の文字は送信中でも訂正できる。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

interface ILink { void Write(byte[] b); event Action<byte[]> Received; }

static class L1 { public static readonly Encoding E = Encoding.GetEncoding(28591); }

sealed class SerialLink : ILink, IDisposable {
    readonly SerialPort p; readonly Thread t; volatile bool stop;
    public event Action<byte[]> Received;
    public event Action<string> Failed;
    public SerialLink(string name, int baud, StopBits sb, bool rts) {
        p = new SerialPort(name, baud, Parity.None, 8, sb);
        p.DtrEnable = false; p.RtsEnable = rts; p.WriteTimeout = 500;
        p.Open();
        t = new Thread(Loop); t.IsBackground = true; t.Priority = ThreadPriority.AboveNormal;
    }
    public void Start() { t.Start(); }
    void Loop() {
        try {
            while (!stop) {
                int n = p.BytesToRead;
                if (n == 0) { Thread.Sleep(1); continue; }
                byte[] b = new byte[n]; n = p.Read(b, 0, n); Array.Resize(ref b, n);
                var h = Received; if (h != null) h(b);
            }
        } catch (Exception e) { if (!stop && Failed != null) Failed(p.PortName + ": " + e.Message); }
    }
    public void Write(byte[] b) {
        // 相手側のソフトが閉じている仮想COMでは詰まることがあるので捨てる
        try { p.Write(b, 0, b.Length); } catch (TimeoutException) { }
    }
    public void Dispose() { stop = true; if (t.IsAlive) t.Join(200); try { p.Close(); } catch { } }
}

sealed class MemLink : ILink {   // テスト用。Inject = 相手から届いた、Out = 相手へ送った
    public event Action<byte[]> Received;
    public Action<byte[]> Out;
    public void Write(byte[] b) { var o = Out; if (o != null) o(b); }
    public void Inject(params byte[] b) { var h = Received; if (h != null) h(b); }
    public void Inject(string s) { Inject(L1.E.GetBytes(s)); }
}

static class Morse {
    static readonly Dictionary<char, string> M = new Dictionary<char, string>();
    static Morse() {
        string s = "A.- B-... C-.-. D-.. E. F..-. G--. H.... I.. J.--- K-.- L.-.. M-- N-. O--- P.--. Q--.- R.-. S... T- U..- V...- W.-- X-..- Y-.-- Z--.. " +
                   "0----- 1.---- 2..--- 3...-- 4....- 5..... 6-.... 7--... 8---.. 9----. ?..--.. /-..-. =-...-";
        foreach (string x in s.Split(' ')) M[x[0]] = x.Substring(1);
        M['.'] = ".-.-.-"; M[','] = "--..--"; M['-'] = "-....-";
    }
    public static bool Ok(char c) { return c == ' ' || M.ContainsKey(c); }
    // 短点を1とした長さ(文字間を含む)。長点は590S実測で約2.8
    public static double Units(char c) {
        if (c == ' ') return 3;                                  // 590S実測で約2.95
        double u = 2; foreach (char e in M[c]) u += e == '.' ? 2 : 3.8;
        return u;
    }
}

sealed class Bridge {
    // 590S実測: 文字の長さは理論値の約0.99倍。次の文字を渡す時期は、短めに見積もって決める(途切れない側)
    const double Scale = 0.98;
    public int LeadMs = 150;                                  // 前の文字が終わる何ms前に次の文字を渡すか
    public bool NoTx, Trace;

    readonly ILink rig, cat, wk; readonly Action<string> log; readonly object g = new object();
    readonly Stopwatch sw = Stopwatch.StartNew();
    readonly StringBuilder catBuf = new StringBuilder(), said = new StringBuilder();
    // WinKeyerの入力バッファ。位置はポインタリセットからの通し番号なので、読み終えた分も残しておく
    // N1MM+の数え方に合わせ、0x18以降のコマンドは引数ごと1つと数える(実際の通信記録で確認)
    sealed class Cell { public byte[] D; public bool Erased; public byte X { get { return D[0]; } } }
    readonly List<Cell> buf = new List<Cell>(); int rd, wr; double lastEdit = -1e9;
    public int HoldMs = 1200;                                 // 消した文字の所まで来たら、打ち直しをこれだけ待つ
    const int TailMs = 400;                                   // 打ち直しの直後は、さらに続きの文字が来ないか少し待つ
    static readonly byte[] Nul = { 0x1F };
    readonly List<byte> cmd = new List<byte>();
    int baseWpm = 20, wpm = 20; bool open = true, echoOn = true, paused;   // 途中で起動し直してもN1MM+側の再接続が要らないよう、接続済みとみなす
    byte lastStatus = 0xC0;
    double playEnd; volatile bool stop; Thread th;
    // 単独で届いた空白は時計で空ける(空白だけのKYは590Sが無視する)。その起点には、短めのplayEndではなく実際に近い終わりを使う
    const double RealScale = 0.99; const int StartMs = 20; double realEnd;
    // リグのつまみなどで変わった速度に合わせる
    readonly StringBuilder rigBuf = new StringBuilder(); readonly Queue<int> ks = new Queue<int>(); int ksSet; double ksAt = -1e9;
    public Func<string> GetAi = () => null; public Action<string> SetAi = s => { }; bool silent = true;   // リグの電源が切れると自動通知(AI)の設定が消えるので、覚えておいて送り直す
    // 1文字ずつエコーを待って送ってくるソフト(zLogなど)向け。後が無い文字のエコーは、その文字が終わる少し前まで待たせる
    const int EchoMs = 220; readonly List<byte> late = new List<byte>(); double lateAt; bool restore;

    public Bridge(ILink rig, ILink cat, ILink wk, Action<string> log) {
        this.rig = rig; this.cat = cat; this.wk = wk; this.log = log;
        rig.Received += OnRig; cat.Received += OnCat; wk.Received += OnWk;
    }
    double Now { get { return sw.Elapsed.TotalMilliseconds; } }
    public void Start() { th = new Thread(Loop); th.IsBackground = true; th.Priority = ThreadPriority.Highest; th.Start(); }
    public void Stop() { stop = true; if (th != null) th.Join(500); lock (g) Clear(); }
    void ToRig(string s) { rig.Write(L1.E.GetBytes(s)); }

    // ---- リグコン(コマンド単位で素通し) ----
    void OnRig(byte[] b) {
        var o = new StringBuilder();
        lock (g) foreach (char c in L1.E.GetString(b)) {
            rigBuf.Append(c); if (c != ';') continue;
            string s = rigBuf.ToString(); rigBuf.Clear(); int v;
            if (s.Length == 6 && s.StartsWith("KS") && ks.Count > 0) {
                if (silent) { silent = false; string ai = GetAi(); if (ai != null) { ToRig(ai); log("リグが応答。自動通知を設定し直す: " + ai); } }
                int q = ks.Dequeue();
                if (q >= 0) { if (q == ksSet && int.TryParse(s.Substring(2, 3), out v)) Adopt(v); continue; }   // 自分の問い合わせの応答はロガーに渡さない
            }
            o.Append(s);
        }
        if (o.Length > 0) cat.Write(L1.E.GetBytes(o.ToString()));
    }
    void Adopt(int v) {
        if (v == wpm || v < 4 || v > 60) return;
        log("リグの速度に合わせる: " + wpm + " → " + v + "wpm"); Rescale(v); wpm = baseWpm = v;
    }
    void Rescale(int n) { double now = Now; if (playEnd > now) playEnd = now + (playEnd - now) * wpm / n; if (realEnd > now) realEnd = now + (realEnd - now) * wpm / n; }
    void PollSpeed() {
        if (Now - ksAt < 250) return;
        if (ks.Count > 0 && Now - ksAt > 1000) { ks.Clear(); if (!silent) { silent = true; log("リグの応答がない(電源や接続を確認)"); } }
        if (ks.Any(q => q >= 0)) return;
        ksAt = Now; ks.Enqueue(ksSet); ToRig("KS;");
    }
    void OnCat(byte[] b) {
        lock (g) {
            foreach (char c in L1.E.GetString(b)) {
                catBuf.Append(c); if (c != ';') continue;
                string s = catBuf.ToString(); catBuf.Clear();
                bool tx = s.StartsWith("TX") || (s.StartsWith("VX") && s.Length > 3);
                if (tx) log("リグコンから " + s + (NoTx ? " → 遮断" : ""));
                if (s.Length == 4 && s.StartsWith("AI")) SetAi(s);
                if (s == "KS;") ks.Enqueue(-1); else if (s.StartsWith("KS")) ksSet++;
                if (!(tx && NoTx)) ToRig(s);
            }
        }
    }

    // ---- WinKeyer ----
    static int Need(IList<byte> c, int i) {   // i から始まるコマンド全体の長さ
        int have = c.Count - i;
        switch (c[i]) {
            case 0x00:
                if (have < 2) return 2;
                switch (c[i + 1]) {
                    case 0x00: case 0x04: case 0x0E: case 0x0F: case 0x16: case 0x19: return 3;
                    case 0x13: return 4;
                    case 0x0D: return 258;
                    default: return 2;
                }
            case 0x04: case 0x1B: return 3;
            case 0x05: return 4;
            case 0x07: case 0x08: case 0x0A: case 0x13: case 0x15: case 0x1E: case 0x1F: return 1;
            case 0x0F: return 16;
            case 0x16: return have < 2 ? 2 : (c[i + 1] == 0 ? 2 : 3);
            default: return 2;
        }
    }
    void OnWk(byte[] b) {
        lock (g) {
            var tr = new StringBuilder();
            foreach (byte x in b) {
                if (cmd.Count == 0 && x >= 0x20) { Put(new[] { x }); if (Trace) tr.Append((char)x); continue; }
                cmd.Add(x);
                if (cmd.Count >= Need(cmd, 0)) {
                    if (tr.Length > 0) { log("WK 文字 [" + tr + "]"); tr.Clear(); }
                    byte[] c = cmd.ToArray(); cmd.Clear(); if (Trace) log("WK " + BitConverter.ToString(c));
                    if (c[0] >= 0x18) Put(c); else Command(c);   // 0x18以降は文字と同じ列に並ぶ
                }
            }
            if (tr.Length > 0) log("WK 文字 [" + tr + "]");
            Status(false);
        }
    }
    void Put(byte[] d) {
        if (wr < buf.Count) {
            Cell o = buf[wr]; lastEdit = Now;
            if (wr >= rd) buf[wr] = new Cell { D = d, Erased = d[0] == 0x1F && (o.Erased || o.X >= 0x20) };
            else if (o.X != d[0]) log("訂正が間に合わず: " + Show(o.X) + " → " + Show(d[0]));
        } else buf.Add(new Cell { D = d });
        wr++;
    }
    bool Held(Cell c) { return c.X == 0x1F && Now - lastEdit < (c.Erased ? HoldMs : TailMs); }
    static string Show(byte x) { return x >= 0x20 ? ((char)x).ToString() : "(空)"; }
    void Command(byte[] c) {
        switch (c[0]) {
            case 0x00:
                if (c[1] == 0x02) { open = true; Clear(); wk.Write(new byte[] { 23 }); log("WinKeyer: ホスト接続"); }
                else if (c[1] == 0x03 || c[1] == 0x01) { Clear(); open = false; echoOn = false; log("WinKeyer: ホスト切断"); }
                else if (c[1] == 0x04) wk.Write(new byte[] { c[2] });
                else if (c[1] == 0x05 || c[1] == 0x06 || c[1] == 0x07 || c[1] == 0x15 || c[1] == 0x17 || c[1] == 0x18) wk.Write(new byte[] { 0 });
                else if (c[1] == 0x09) wk.Write(new byte[] { 23 });
                else if (c[1] == 0x0C) wk.Write(new byte[256]);
                break;
            case 0x02: SetBase(c[1]); break;
            case 0x06: paused = c[1] != 0; break;
            case 0x07: break;                                 // つまみは無い。0を返すとN1MM+の速度が最低値に変わる
            case 0x08: if (wr > rd && wr == buf.Count) { buf.RemoveAt(--wr); } break;
            case 0x0A:
                paused = false;
                if (playEnd <= Now || buf.Skip(rd).Any(b => b.X > 0x20 || b.X == 0x1A || b.X == 0x1B || b.X == 0x1F)) { Clear(); break; }   // 速度の指定や末尾の空白だけなら残りとみなさない(DXLog)
                // 残りはリグに渡し終えた文字だけ。zLogやDXLogは送り終わりにも消去を送ってくるので、最後の文字は打ち切る
                Echo(null, true); buf.Clear(); rd = wr = 0; restore = wpm != baseWpm; break;
            case 0x0E: echoOn = (c[1] & 4) != 0; break;
            case 0x0F: echoOn = (c[1] & 4) != 0; SetBase(c[2]); break;
            case 0x15: Status(true); break;
            case 0x16:
                if (c[1] == 0) { if (rd >= buf.Count) { buf.Clear(); rd = wr = 0; } }
                else if (c[1] == 3) { for (int i = 0; i < c[2]; i++) Put(Nul); }
                else {
                    while (buf.Count < c[2]) buf.Add(new Cell { D = Nul });
                    wr = c[2];                                // 書く位置を動かすだけ。後ろの文字は決して捨てない
                    if (c[1] == 2 && wr != buf.Count) log("WK 文末の位置が不一致: N1MM+=" + wr + " 手元=" + buf.Count + " 送出済=" + rd);
                }
                break;
            case 0x0B: if (c[1] != 0) log("連続送信(TUNE)は未対応なので無視します"); break;
            default: break;                                   // 音色・重み・PTT等はリグ側の設定に任せる
        }
    }
    void SetBase(int n) { if (n == 0) return; baseWpm = Math.Max(4, Math.Min(60, n)); SetSpeed(baseWpm); }
    void SetSpeed(int n) {
        n = Math.Max(4, Math.Min(60, n)); Rescale(n); wpm = n; ksSet++; ToRig("KS" + n.ToString("000") + ";");
    }
    void Clear() {
        Flush(); late.Clear(); restore = false; buf.Clear(); rd = wr = 0; playEnd = realEnd = Now; ToRig("KY0;");
        if (wpm != baseWpm) SetSpeed(baseWpm);
    }
    void Status(bool force) {
        byte s = 0xC0; if (rd < buf.Count || playEnd > Now) s |= 4; if (buf.Count - rd > 85) s |= 1;
        if (open && (force || s != lastStatus)) wk.Write(new byte[] { s });
        lastStatus = s;
    }
    void Flush() { if (said.Length > 0) { log("送出 [" + said + "]" + (rd < buf.Count ? "  ← 途中で中止された" : "")); said.Clear(); } }

    // ---- 送出 ----
    void Send(string s, byte[] echo) {
        double len = 0; foreach (char c in s) len += Morse.Units(c) * 1200.0 / wpm;
        realEnd = (playEnd <= Now ? Now + StartMs : Math.Max(Now, realEnd)) + len * RealScale; playEnd = Math.Max(Now, playEnd) + len * Scale; ToRig("KY " + s.PadLeft(24) + ";"); said.Append(s);   // 前を空白で埋めると余分な語間が入らない
        Echo(echo, rd < buf.Count);                           // 渡した文字はもう直せないので「送信済み」として知らせる
    }
    void Echo(byte[] e, bool now) {   // 順番は必ず守る
        if (e != null && late.Count > 0) { if (open && echoOn) wk.Write(late.ToArray()); late.Clear(); }
        if (e != null) { late.AddRange(e); lateAt = realEnd - EchoMs; }
        if (late.Count > 0 && (now || Now >= lateAt)) { if (open && echoOn) wk.Write(late.ToArray()); late.Clear(); }
    }
    static string Expand(char c) {
        if (c == '<' || c == '+') return "AR"; if (c == '>') return "SK"; if (c == '(' || c == ':') return "KN";
        return c.ToString();
    }
    bool Step() {   // 1つ進めたら true
        if (rd >= buf.Count || paused) return false;
        byte x = buf[rd].X; double left = playEnd - Now;
        if (x >= 0x20) {
            char c = char.ToUpperInvariant((char)x);
            if (c == ' ') {                                   // 文字と一緒に渡せなかった空白は時間で空ける
                if (realEnd > Now) return false;
                playEnd = realEnd = Now + 4 * 1200.0 / wpm; said.Append(' '); rd++; Echo(new[] { x }, true); return true;
            }
            string s = Expand(c);
            if (!s.All(Morse.Ok)) { if (c != '|') log("送れない文字を無視: 0x" + x.ToString("X2")); rd++; return true; }
            if (left >= LeadMs || (restore && left > 0)) return false;
            if (restore) { restore = false; SetSpeed(baseWpm); }
            if (said.Length > 0 && said[said.Length - 1] == ' ' && spaceByTime && left > 0) return false;
            spaceByTime = false; rd++;
            int k = rd; while (k < buf.Count && buf[k].X == 0x1F && !Held(buf[k])) k++;   // 空き位置は飛ばす
            if (k < buf.Count && buf[k].X == 0x20) { rd = k + 1; Send(s + " ", new byte[] { x, 0x20 }); } else Send(s, new[] { x });
            return true;
        }
        byte[] d = buf[rd].D;
        if (Held(buf[rd])) return false;                      // 打ち直し待ち
        if (x == 0x1C || x == 0x1E) {
            restore = false; int v = x == 0x1E ? baseWpm : Math.Max(4, Math.Min(60, (int)d[1]));
            if (v != wpm) { if (left > 0) return false; SetSpeed(v); }        // 前の文字を打ち終えてから変える
        } else if (x == 0x1A) { if (left > 0) return false; playEnd = Now + d[1] * 1000.0; }
        else if (x == 0x1B) {                                                 // 連結文字は普通の2文字として送る
            string m = (((char)d[1]).ToString() + (char)d[2]).ToUpperInvariant();
            if (m.All(Morse.Ok) && !m.Contains(" ")) { if (left >= LeadMs) return false; rd++; Send(m, new[] { d[1], d[2] }); return true; }
        }
        rd++; return true;
    }
    bool spaceByTime { get { return _sbt; } set { _sbt = value; } } bool _sbt;
    void Loop() {
        while (!stop) {
            try {
                lock (g) {
                    int before; do { before = rd; bool sp = rd < buf.Count && buf[rd].X == 0x20; if (!Step()) break; if (sp) _sbt = true; } while (rd != before || rd < buf.Count);
                    PollSpeed(); Echo(null, rd < buf.Count);
                    if (rd >= buf.Count && playEnd <= Now) { Flush(); if (restore) { restore = false; SetSpeed(baseWpm); } }
                    Status(false);
                }
            } catch (Exception e) { log("エラー: " + e.Message); stop = true; }
            Thread.Sleep(1);
        }
    }
}

// ---- 模擬リグ(実測した590Sの癖に合わせる) ----
sealed class FakeRig {
    public readonly MemLink Link = new MemLink(); public readonly StringBuilder Played = new StringBuilder();
    public int Wpm = 20, Underruns, MaxAhead; public string Bad = ""; public readonly List<string> Speeds = new List<string>();
    readonly StringBuilder inb = new StringBuilder(); readonly Queue<char> buf = new Queue<char>(); readonly object g = new object();
    readonly Stopwatch sw = Stopwatch.StartNew(); double charEnd = -1e9; public volatile bool ExpectMore, Sim, Off; public int Ai; public double Factor = 0.99, Delay; double startAt = -1;
    public FakeRig() { Link.Out = In; var t = new Thread(Play); t.IsBackground = true; t.Priority = ThreadPriority.Highest; t.Start(); }
    void In(byte[] b) {
        var r = new StringBuilder();
        lock (g) foreach (char c in L1.E.GetString(b)) {
            inb.Append(c); if (c != ';') continue; string s = inb.ToString(); inb.Clear(); if (Off) continue;
            if (s == "KY;") r.Append(buf.Count + 24 <= 63 ? "KY0;" : "KY1;");
            else if (s == "KY0;") buf.Clear();
            else if (s.StartsWith("KY ")) {
                if (s.Length != 28) { Bad += s; continue; }
                string x = s.Substring(3, 24).TrimStart(), y = x.TrimEnd(); if (y.Length < x.Length) y += " ";
                foreach (char k in y) buf.Enqueue(k); MaxAhead = Math.Max(MaxAhead, buf.Count);
            } else if (s.StartsWith("KS") && s.Length == 6) { Wpm = int.Parse(s.Substring(2, 3)); Speeds.Add(Played.Length + ":" + Wpm); }
            else if (s == "AI2;") Ai = 2;
            else if (s == "FA;" || s == "FB;") r.Append(s.Substring(0, 2) + "00007028070;");
            else if (Sim && s == "IF;") r.Append("IF00007028070     +00000000003000000;".Insert(35, "0"));
            else if (Sim && s == "ID;") r.Append("ID021;"); else if (Sim && s == "MD;") r.Append("MD3;"); else if (Sim && s == "AI;") r.Append("AI0;"); else if (s == "KS;") r.Append("KS" + Wpm.ToString("000") + ";");
            else if (Sim && (s == "FR;" || s == "FT;" || s == "RT;" || s == "XT;" || s == "PS;" || s == "DA;" || s == "AN;" || s == "VX;" || s == "SP;" || s == "LK;")) r.Append(s == "PS;" ? "PS1;" : s.Substring(0, 2) + "0;"); else if (!Sim) Bad += s;
        }
        if (r.Length > 0) { byte[] o = L1.E.GetBytes(r.ToString()); ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(10); Link.Inject(o); }); }
    }
    void Play() {
        while (true) {
            lock (g) {
                double now = sw.Elapsed.TotalMilliseconds;
                if (buf.Count == 0) startAt = -1; else if (startAt < 0) startAt = now - charEnd < 12 ? now : now + Delay;
                if (now >= charEnd && buf.Count > 0 && now >= startAt) {
                    if (ExpectMore && Played.Length > 0 && now - charEnd > 12) Underruns++;
                    double gap = (now - charEnd) / (1200.0 / Wpm);            // 無音も記録: 語間程度は空白、それ以上は ~
                    if (Played.Length > 0 && Played[Played.Length - 1] != ' ' && gap >= 3) Played.Append(gap <= 6 ? ' ' : '~');
                    char c = buf.Dequeue(); Played.Append(c);
                    charEnd = (now - charEnd < 12 ? charEnd : now) + Morse.Units(c) * 1200.0 / Wpm * Factor;
                }
            }
            Thread.Sleep(1);
        }
    }
    public bool Busy { get { lock (g) return buf.Count > 0 || sw.Elapsed.TotalMilliseconds < charEnd; } }
    public string Text() { lock (g) return Played.ToString(); }
    public void Reset() { lock (g) { Played.Clear(); buf.Clear(); Speeds.Clear(); Underruns = MaxAhead = 0; ExpectMore = false; Factor = 0.99; Delay = 0; } }
}

static class Program {
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    static int fails;
    static void Check(string name, bool ok, string detail) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (detail == "" ? "" : "  " + detail)); if (!ok) fails++; }
    static bool Wait(int ms, Func<bool> f) { var s = Stopwatch.StartNew(); while (s.ElapsedMilliseconds < ms) { if (f()) return true; Thread.Sleep(2); } return f(); }
    static byte[] Cat(params object[] o) { var l = new List<byte>(); foreach (object x in o) { if (x is string) l.AddRange(L1.E.GetBytes((string)x)); else l.Add(Convert.ToByte(x)); } return l.ToArray(); }

    static int SelfTest(string part) {
        var r = new FakeRig(); var cat = new MemLink(); var wk = new MemLink(); var co = new StringBuilder(); var wo = new List<byte>(); var logs = new List<string>();
        cat.Out = b => { lock (co) co.Append(L1.E.GetString(b)); }; wk.Out = b => { lock (wo) wo.AddRange(b); };
        Func<string> C = () => { lock (co) return co.ToString(); }; Func<byte[]> W = () => { lock (wo) return wo.ToArray(); };
        Func<string> Echo = () => L1.E.GetString(W().Where(b => b >= 0x20 && b < 0x80).ToArray());
        string ai = null; var br = new Bridge(r.Link, cat, wk, s => { lock (logs) logs.Add(s); }) { GetAi = () => ai, SetAi = x => ai = x }; br.Start();
        Action idle = () => { Wait(3000, () => W().Length > 0 && W().Last() == 0xC0); Thread.Sleep(250); r.Reset(); lock (wo) wo.Clear(); lock (logs) logs.Clear(); };
        Func<string, int, bool> Got = (t, ms) => { Wait(ms, () => r.Text().TrimEnd().Length >= t.Length); Thread.Sleep(350); return r.Text().TrimEnd() == t; };

        wk.Inject(0); wk.Inject(2); Check("ホスト接続に版数を返す", Wait(500, () => W().Contains((byte)23)), "");
        wk.Inject(0, 4, 0x55); Check("エコーテスト", Wait(500, () => W().Contains((byte)0x55)), "");
        wk.Inject(0x0E, 5, 0x02, 40); Check("速度40", Wait(500, () => r.Wpm == 40), "");
        lock (wo) wo.Clear(); r.Reset(); r.ExpectMore = true;

        if (part == "" || part == "feed") {
        // zLogの方式: 1文字ごとにエコーを待って次を送り、最後のエコーを受けるとすぐ消去(0x0A)を送る
        Func<string, int, double> feed = (m, late) => {
            foreach (char c in m) { int n = Echo().Length; wk.Inject(new[] { (byte)c }); Wait(5000, () => Echo().Length > n); Thread.Sleep(late); }
            wk.Inject(0x0A); var t = Stopwatch.StartNew(); Wait(3000, () => !r.Busy); return t.Elapsed.TotalMilliseconds;
        };
        foreach (int v in new[] { 20, 28, 40 }) {
            idle(); wk.Inject(0x02, (byte)v); r.ExpectMore = true; double rest = feed("JA1ABC5NNEE25", 16); Thread.Sleep(300);
            Check("1文字ずつの送出が欠けない " + v + "wpm", r.Text() == "JA1ABC5NNEE25", "[" + r.Text() + "]"); Check("1文字ずつでも途切れない " + v + "wpm", r.Underruns == 0, "途切れ" + r.Underruns);
            Check("終わりの通知が早すぎない " + v + "wpm", rest < 300, rest.ToString("0") + "ms前");
        }
        idle(); feed("TU JA1ABC 5NN 25", 16); Thread.Sleep(300); Check("1文字ずつの語間", r.Text().TrimEnd() == "TU JA1ABC 5NN 25", "[" + r.Text() + "]");
        foreach (int v in new[] { 26, 40 }) foreach (double fa in new[] { 0.98, 0.99 }) foreach (int dl in new[] { 0, 40 }) {
            idle(); wk.Inject(0x02, (byte)v); r.Factor = fa; r.Delay = dl; feed("TEST JK1FUI TEST", 64); Thread.Sleep(300);
            Check("長い語の後も語間が残る " + v + "wpm 長さ" + fa + " 遅れ" + dl, r.Text().TrimEnd() == "TEST JK1FUI TEST", "[" + r.Text() + "]");
        }
        idle(); feed("CQ TEST", 16); feed("CQ TEST", 16); Thread.Sleep(300); Check("続けて2回送っても欠けない", r.Text().Replace(" ", "") == "CQTESTCQTEST", "[" + r.Text() + "]");
        // DXLogの方式: 終わりに「速度の指定(0x1C)と消去(0x0A)」をひとまとめに送り、すぐ速度(0x02)も送る
        foreach (int v in new[] { 20, 32, 45 }) {
            idle(); wk.Inject(0x1C, (byte)v); wk.Inject(0x02, (byte)v); foreach (char c in "JA1FFD 5NN OP TOKAI") { int n = Echo().Length; wk.Inject(new[] { (byte)c }); Wait(5000, () => Echo().Length > n); }
            wk.Inject(0x1C, (byte)v, 0x0A); Thread.Sleep(2); wk.Inject(0x02, (byte)v); Thread.Sleep(700);
            Check("DXLogの終わり方でも最後の文字が切れない " + v + "wpm", r.Text().TrimEnd() == "JA1FFD 5NN OP TOKAI", "[" + r.Text() + "]");
        }
        idle(); wk.Inject("PARIS PARIS"); Thread.Sleep(900); wk.Inject(0x0A); Thread.Sleep(30); int cut = r.Text().Length; Thread.Sleep(900); Check("まとめ送りのESCはすぐ止まる", cut < 8 && r.Text().Length == cut, cut + "文字");
        }
        if (part == "" || part == "knob") {
        foreach (int v in new[] { 20, 32, 45 }) {
            wk.Inject(0x02, 26); idle(); r.Wpm = v; Thread.Sleep(600); r.ExpectMore = true; wk.Inject("JA1ABCJK1XYZ5NN25"); Wait(20000, () => r.Text().Length >= 17); Thread.Sleep(200);
            Check("つまみで速度を変えても途切れない 26→" + v, r.Text() == "JA1ABCJK1XYZ5NN25" && r.Underruns == 0, "[" + r.Text() + "] 途切れ" + r.Underruns); Check("つまみの速度を勝手に戻さない " + v, r.Wpm == v, r.Wpm + "wpm");
        }
        lock (co) co.Clear(); r.Reset(); Thread.Sleep(700); Check("速度の問い合わせの応答がロガーに漏れない", C() == "", C());
        for (int i = 0; i < 20; i++) { cat.Inject("KS;"); Thread.Sleep(37); } Wait(500, () => C().Length >= 120); Check("ロガー自身のKS;には全部応答", C() == string.Concat(Enumerable.Repeat("KS045;", 20)), C());
        cat.Inject("AI2;"); Thread.Sleep(50); r.Off = true; r.Ai = 0; Thread.Sleep(2500); r.Off = false; Check("リグの電源が戻ると自動通知を設定し直す", Wait(3000, () => r.Ai == 2), "AI" + r.Ai);
        wk.Inject(0x02, 30); Thread.Sleep(700); Check("ロガーの速度指定が優先", r.Wpm == 30, r.Wpm + "wpm");
        }
        if (part == "" || part == "basic") {
        string msg = "CQ TEST JA1ABC JA1ABC TEST UR 5NN 13H EE EE TT IT"; int asked = 0; wk.Inject(msg);
        Wait(20000, () => { if (asked % 10 == 0) cat.Inject("FA;"); asked++; return r.Text().TrimEnd().Length >= msg.Length; });
        Check("長文が欠けずに届く", r.Text().TrimEnd() == msg, "[" + r.Text() + "]");
        Check("40wpmで途切れない", r.Underruns == 0, "途切れ" + r.Underruns + "回, リグ内の先渡し最大" + r.MaxAhead + "文字");
        Wait(1500, () => W().Length > 0 && W().Last() == 0xC0); Thread.Sleep(100);
        int want = (asked + 9) / 10, got = C().Split(';').Length - 1;
        Check("送出中もリグコン応答", got == want, got + "/" + want); Check("リグコンに余計な応答が混ざらない", !C().Contains("KY") && !C().Contains("?"), "");
        Check("WinKeyerエコー一致", Echo() == msg, ""); Check("送信中→終了の状態通知", W().Contains((byte)0xC4) && W().Last() == 0xC0, "");

        }
        if (part == "" || part == "edit") {
        // 訂正: 実際のN1MM+の並び。位置 0=速度 1J 2A 3'1' 4A 5B 6C 7-14=予備 15-21=" 5NN 25" 22=終わり
        Action start = () => { idle(); wk.Inject(Cat(0x0A, 0x16, 0, 0x16, 2, 0, 0x1C, 40, "JA1ABC", 0x16, 3, 8, " 5NN 25")); Wait(3000, () => Echo().Length >= 2); };
        Action<int> del = p => wk.Inject(Cat(0x16, 1, p, 0x16, 3, 1, 0x16, 2, 22)); Action<int, string> put = (p, t) => wk.Inject(Cat(0x16, 1, p, t, 0x16, 2, 22));
        start(); del(6); Thread.Sleep(140); del(5); Thread.Sleep(140); del(4); Thread.Sleep(980); put(4, "X"); Thread.Sleep(170); put(5, "Y"); Thread.Sleep(410); put(6, "Z");
        Check("3文字消して1秒後に打ち直す", Got("JA1~XYZ 5NN 25", 9000), "[" + r.Text() + "]");
        start(); del(6); Thread.Sleep(100); put(6, "D"); Check("末尾1文字の訂正", Got("JA1ABD 5NN 25", 9000), "[" + r.Text() + "]");
        start(); del(6); Check("1文字短くする", Got("JA1AB 5NN 25", 9000) || r.Text().TrimEnd() == "JA1AB~5NN 25", "[" + r.Text() + "]");
        start(); put(7, "D"); Check("1文字長くする", Got("JA1ABCD 5NN 25", 9000), "[" + r.Text() + "]");
        start(); del(6); del(5); del(4); Thread.Sleep(600); put(4, "X"); Thread.Sleep(300); put(5, "Y"); Thread.Sleep(300); put(6, "Z"); Thread.Sleep(300); put(7, "W");
        Check("消して1文字長く打ち直す", Got("JA1XYZW 5NN 25", 9000) || r.Text().TrimEnd() == "JA1~XYZW 5NN 25", "[" + r.Text() + "]");
        start(); del(6); del(5); del(4); Got("JA1 5NN 25", 9000);
        Check("打ち直さなければ待った後に続ける", r.Text().TrimEnd() == "JA1~5NN 25", "[" + r.Text() + "]");
        start(); wk.Inject(Cat(0x16, 1, 6, 0x16, 3, 1, 0x16, 2, 18)); Check("文末の位置がずれても後ろが欠けない", Got("JA1AA 5NN 25".Replace("AA ", "AB "), 9000), "[" + r.Text() + "]");
        start(); Wait(4000, () => Echo().Length >= 5); put(1, "K"); Check("送信済みの文字は変わらず記録に残る", Got("JA1ABC 5NN 25", 9000) && logs.Any(s => s.Contains("間に合わず: J → K")), "[" + r.Text() + "]");
        }
        if (part == "" || part == "basic") {
        idle(); wk.Inject("JA1AB"); Wait(2000, () => Echo().Length >= 2); wk.Inject(Cat(8, 8, "XY")); Check("1文字消去で訂正", Got("JA1XY", 4000), "[" + r.Text() + "]");
        idle(); r.ExpectMore = true; wk.Inject("J"); Thread.Sleep(120); wk.Inject("A1"); Thread.Sleep(200); wk.Inject("ABC"); Check("打ちながら送っても続く", Got("JA1ABC", 4000) && r.Underruns == 0, "途切れ" + r.Underruns);

        idle(); wk.Inject("PARIS PARIS PARIS PARIS"); Thread.Sleep(1500); wk.Inject(0x0A); Thread.Sleep(30);
        int at = r.Text().Length; Thread.Sleep(1200); Check("ESCで残りを消す", at > 0 && r.Text().Length == at, at + "文字で停止");
        wk.Inject("TU"); Check("ESC後に再送できる", Wait(2000, () => r.Text().TrimEnd().EndsWith("TU")), "");
        idle(); wk.Inject(Cat("TU ", 0x1C, 50, "5NN ", 0x1E, "K"));
        Check("文中の速度変更", Got("TU 5NN K", 6000) && string.Join(",", r.Speeds) == "3:50,7:40", "[" + r.Text() + "] " + string.Join(",", r.Speeds));
        idle(); wk.Inject("A;FA1;B"); Check("; を混ぜても命令にならない", Got("AFA1B", 3000) && r.Bad == "", r.Bad);
        lock (co) co.Clear(); cat.Inject("K"); cat.Inject("Y;"); Check("N1MM自身のKY;には応答", Wait(500, () => C() == "KY0;"), C());
        lock (wo) wo.Clear(); wk.Inject(0x07); Thread.Sleep(100); Check("つまみ問い合わせで速度を変えさせない", !W().Any(b => (b & 0xC0) == 0x80), "");
        br.NoTx = true; r.Bad = ""; cat.Inject("TX;TX1;VX1;"); Thread.Sleep(50); Check("--no-txで送信コマンドを遮断", r.Bad == "", r.Bad);
        br.NoTx = false; cat.Inject("TX;"); Check("通常時は送信コマンドを素通し", Wait(300, () => r.Bad == "TX;"), r.Bad);
        }
        br.Stop(); Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED"); return fails == 0 ? 0 : 1;
    }

    // 通知領域に常駐したまま常駐部分を確かめる(模擬リグを使い、本物のポートには触れない)
    static int TrayTest(string png) {
        FakeRig r = null; MemLink wk = null; Action<string> fail = null;
        var tray = new Tray((log, failed) => {
            r = new FakeRig(); wk = new MemLink(); fail = failed; var br = new Bridge(r.Link, new MemLink(), wk, log) { Trace = true }; br.Start(); return new Closer(br.Stop);
        }, false, false, null);
        var th = new Thread(() => {
            try {
                Check("起動して動作中になる", Wait(3000, () => tray.State == "動作中"), tray.State);
                Thread.Sleep(1500); var t = Stopwatch.StartNew(); for (int i = 0; i < 300; i++) Thread.Sleep(1);
                double ms = t.Elapsed.TotalMilliseconds / 300; Check("画面を隠したままでも1ms刻みで動く", ms < 3, ms.ToString("0.00") + "ms");
                string m = "CQ TEST JA1ABC JA1ABC TEST"; r.ExpectMore = true; wk.Inject(Cat(0x02, 40, m));
                Check("隠したまま40wpmで欠けず途切れない", Wait(12000, () => r.Text().TrimEnd() == m) && r.Underruns == 0, "[" + r.Text() + "] 途切れ" + r.Underruns);
                Check("送出が記録に出る", Wait(2000, () => tray.Lines().Contains("送出 [" + m + "]")), ""); Check("細かいやり取りは画面に出ない", !tray.Lines().Contains("WK "), "");
                fail("COM6: テスト用の切断"); Check("切断を表示する", Wait(2000, () => tray.State == "停止中"), tray.State);
                Check("自動でつなぎ直す", Wait(5000, () => tray.State == "動作中"), tray.State);
                tray.Ui(() => { tray.ShowLog(); if (png != "") tray.Snapshot(png); }); Check("記録の画面が開く", tray.LogVisible, "");
                tray.Ui(tray.CloseLog); Check("記録を閉じても動き続ける", !tray.LogVisible && tray.State == "動作中", "");
            } catch (Exception e) { Check("例外なし", false, e.ToString()); }
            tray.Ui(tray.Exit);
        }); th.IsBackground = true; th.Start();
        Application.Run(tray); Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED"); return fails == 0 ? 0 : 1;
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [StructLayout(LayoutKind.Sequential)] struct Throttle { public uint Version, Control, State; }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr h, int cls, ref Throttle t, int size);
    static void UseConsole() {
        if (GetStdHandle(-11) == IntPtr.Zero) AttachConsole(-1);
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
    }

    [STAThread] static int Main(string[] a) {
        timeBeginPeriod(1);
        // Windows 11 は画面を隠したソフトの時計を粗くするので、それを断る(符号の途切れ防止)
        try { var t = new Throttle { Version = 1, Control = 1 | 4, State = 0 }; SetProcessInformation(GetCurrentProcess(), 4, ref t, 12); } catch { }
        Application.EnableVisualStyles();
        var o = new Dictionary<string, string>(); for (int i = 0; i < a.Length; i++) if (a[i].StartsWith("--")) o[a[i]] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[i + 1] : "";
        if (o.ContainsKey("--selftest")) { UseConsole(); return SelfTest(o["--selftest"]); }
        if (o.ContainsKey("--traytest")) { UseConsole(); return TrayTest(o["--traytest"]); }
        if (!o.ContainsKey("--rig") || !o.ContainsKey("--cat") || !o.ContainsKey("--wk")) {
            MessageBox.Show("start-bridge.bat から起動してください。\n\nKyBridge.exe --rig COM6 --cat COM11 --wk COM5\n    [--baud 115200] [--lead 150] [--hold 1200] [--no-tx] [--trace]\n\n--cat / --wk  仮想COMペアのうち、N1MM+に指定しない側\n--lead  次の文字を何ms前にリグへ渡すか(小さいほど遅くまで訂正できるが、途切れやすい)\n--hold  コールを消した所まで来たとき、打ち直しを最大何ms待つか\n--no-tx  リグコンからの送信コマンドを遮断", "KyBridge"); return 2;
        }
        int baud, lead, hold;
        try {
            baud = o.ContainsKey("--baud") ? int.Parse(o["--baud"]) : 115200;
            lead = o.ContainsKey("--lead") ? Math.Max(30, Math.Min(2000, int.Parse(o["--lead"]))) : 150;
            hold = o.ContainsKey("--hold") ? Math.Max(0, Math.Min(10000, int.Parse(o["--hold"]))) : 1200;
        } catch (FormatException) { MessageBox.Show("--baud / --lead / --hold には数字を指定してください。", "KyBridge"); return 2; }
        bool first; using (var one = new Mutex(true, "KyBridge-tray-" + o["--rig"], out first)) {
            if (!first) { MessageBox.Show("すでに動いています。画面右下の通知領域(∧の中)のアイコンを見てください。", "KyBridge"); return 1; }
            bool noTx = o.ContainsKey("--no-tx");
            string ai = null;
            Func<Action<string>, Action<string>, IDisposable> open = (log, failed) => {
                var ls = new List<SerialLink>(); Action shut = () => { foreach (var l in ls) l.Dispose(); };
                try {
                    bool sim = o["--rig"].ToUpperInvariant() == "SIM"; FakeRig fr = sim ? new FakeRig { Sim = true } : null;
                    if (!sim) ls.Add(new SerialLink(o["--rig"], baud, StopBits.One, true)); ls.Add(new SerialLink(o["--cat"], baud, StopBits.One, true)); ls.Add(new SerialLink(o["--wk"], 1200, StopBits.Two, true));
                    foreach (var l in ls) l.Failed += failed;
                    var br = new Bridge(sim ? (ILink)fr.Link : ls[0], ls[ls.Count - 2], ls[ls.Count - 1], s => { log(s); if (s.StartsWith("エラー: ")) failed(s); }) { NoTx = noTx, Trace = true, LeadMs = lead, HoldMs = hold, GetAi = () => ai, SetAi = x => ai = x };
                    foreach (var l in ls) l.Start(); br.Start();
                    return new Closer(() => { try { br.Stop(); } catch { } shut(); });
                } catch { shut(); throw; }
            };
            // 記録の画面には要点だけ、kybridge.log にはN1MM+とのやり取りも残す(起動のたびに作り直す)
            Application.Run(new Tray(open, noTx, o.ContainsKey("--trace"), System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "kybridge.log")));
        }
        return 0;
    }
}

sealed class Closer : IDisposable { Action a; public Closer(Action a) { this.a = a; } public void Dispose() { var x = a; a = null; if (x != null) x(); } }

// ---- 通知領域のアイコン ----
sealed class Tray : ApplicationContext {
    const string Ver = "KyBridge v2.4";
    readonly Func<Action<string>, Action<string>, IDisposable> open; readonly bool noTx, trace; readonly SynchronizationContext ui;
    readonly System.IO.StreamWriter file; readonly object fl = new object(); readonly List<string> lines = new List<string>();
    readonly NotifyIcon ni; readonly MenuItem status; readonly Icon green, orange, red; Form win; TextBox box; IDisposable ses; int gen; readonly System.Windows.Forms.Timer retry = new System.Windows.Forms.Timer { Interval = 3000 }; string lastWhy = "";
    public volatile string State = "";

    public Tray(Func<Action<string>, Action<string>, IDisposable> open, bool noTx, bool trace, string logPath) {
        this.open = open; this.noTx = noTx; this.trace = trace; ui = new WindowsFormsSynchronizationContext();
        if (logPath != null) try { file = new System.IO.StreamWriter(logPath, false, new UTF8Encoding(true)); file.AutoFlush = true; } catch { }
        green = Draw(Color.FromArgb(30, 150, 70)); orange = Draw(Color.FromArgb(215, 120, 0)); red = Draw(Color.FromArgb(200, 40, 40));
        status = new MenuItem("") { Enabled = false };
        ni = new NotifyIcon { Icon = red, Visible = true, ContextMenu = new ContextMenu(new[] { status, new MenuItem("-"),
            new MenuItem("記録を表示", (s, e) => ShowLog()) { DefaultItem = true }, new MenuItem("再接続", (s, e) => Connect()), new MenuItem("-"), new MenuItem("終了", (s, e) => Exit()) }) };
        ni.DoubleClick += (s, e) => ShowLog(); ni.BalloonTipClicked += (s, e) => ShowLog();
        retry.Tick += (s, e) => Connect(); ui.Post(_ => Connect(), null);
    }
    static Icon Draw(Color c) {
        using (var b = new Bitmap(32, 32)) using (var g = Graphics.FromImage(b)) using (var br = new SolidBrush(c)) using (var f = new Font("Segoe UI", 21, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            g.FillEllipse(br, 0, 0, 31, 31); g.DrawString("K", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf); return Icon.FromHandle(b.GetHicon());
        }
    }
    void Set(string st, Icon i) { State = st; ni.Icon = i; status.Text = Ver + "  " + st; ni.Text = Ver + " - " + st; if (win != null) win.Text = ni.Text; }
    public void Ui(Action a) { ui.Send(_ => a(), null); }
    public void Connect() {
        retry.Stop(); Shut(); int my = gen;
        try {
            ses = open(Log, e => ui.Post(_ => { if (my == gen) Fail("切断: " + e); }, null));
            Set(noTx ? "動作中(送信コマンド遮断)" : "動作中", noTx ? orange : green); lastWhy = ""; Log(State + " (" + Ver + ")");
        } catch (Exception e) { Fail("開始できません: " + e.Message); }
    }
    void Shut() { gen++; var s = ses; ses = null; if (s != null) s.Dispose(); }
    void Fail(string why) {
        Shut(); Set("停止中", red); retry.Start(); if (lastWhy != "") return; lastWhy = why; Log(why + " (3秒ごとにつなぎ直します)");   // 同じ知らせを繰り返さない
        ni.ShowBalloonTip(10000, "KyBridge が止まっています", why + "\n直ると自動でつなぎ直します。", ToolTipIcon.Error);
    }
    void Log(string s) {   // どのスレッドからも呼ばれる。画面の処理を待たない
        string t = DateTime.Now.ToString("HH:mm:ss.fff ") + s; lock (fl) if (file != null) try { file.WriteLine(t); } catch { }
        if (trace || !s.StartsWith("WK ")) ui.Post(_ => { lines.Add(t); if (lines.Count > 1000) lines.RemoveRange(0, 200); if (box != null) box.AppendText(t + "\r\n"); }, null);
    }
    public string Lines() { string r = ""; Ui(() => r = string.Join("\n", lines)); return r; }
    public bool LogVisible { get { bool v = false; Ui(() => v = win != null && win.Visible); return v; } }
    public void ShowLog() {
        if (win == null) {
            win = new Form { Text = ni.Text, Icon = green, ClientSize = new Size(640, 320), StartPosition = FormStartPosition.CenterScreen };
            box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("MS Gothic", 11), BackColor = Color.White };
            win.Controls.Add(box); box.AppendText(string.Join("", lines.Select(l => l + "\r\n")));
            win.FormClosing += (s, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; win.Hide(); } };   // ×では終了しない
        }
        win.Show(); if (win.WindowState == FormWindowState.Minimized) win.WindowState = FormWindowState.Normal; win.Activate(); box.SelectionStart = box.TextLength; box.ScrollToCaret();
    }
    public void CloseLog() { win.Close(); }
    public void Snapshot(string png) { win.Refresh(); using (var b = new Bitmap(win.Width, win.Height)) { win.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height)); using (var g = Graphics.FromImage(b)) { g.DrawIcon(green, b.Width - 120, b.Height - 45); g.DrawIcon(orange, b.Width - 85, b.Height - 45); g.DrawIcon(red, b.Width - 50, b.Height - 45); } b.Save(png); } }
    public void Exit() { retry.Dispose(); Shut(); Log("終了"); ni.Visible = false; ni.Dispose(); ExitThread(); }
}