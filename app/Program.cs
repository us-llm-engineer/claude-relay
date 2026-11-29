// Claude Relay: a medium-sized Windows app that types into live Claude Code sessions (in WSL) and shows what the TUI may not have painted yet,
// plus usage statistics. C# 5, built with the compiler that ships with Windows. The WSL side is relay.py (embedded, installed on start).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

static class T
{
    public static Color Bg = ColorTranslator.FromHtml("#1c1c1a"), Surface = ColorTranslator.FromHtml("#2a2a28"), Surface2 = ColorTranslator.FromHtml("#232321"),
        Surface3 = ColorTranslator.FromHtml("#343431"), Inset = ColorTranslator.FromHtml("#181816"), Border = Color.FromArgb(40, 255, 255, 255),
        Text = ColorTranslator.FromHtml("#ebe8e0"), Muted = ColorTranslator.FromHtml("#a4a197"), Good = ColorTranslator.FromHtml("#8fd3a6"),
        Info = ColorTranslator.FromHtml("#9cc4f5"), Warn = ColorTranslator.FromHtml("#e8c77f"), Bad = ColorTranslator.FromHtml("#f09d8f"),
        Tool = ColorTranslator.FromHtml("#f2b05e"), Peer = ColorTranslator.FromHtml("#c9b3f5");
    public static Font Body = new Font("Segoe UI", 14f), Small = new Font("Segoe UI", 13f), Bold = new Font("Segoe UI Semibold", 14f),
        Big = new Font("Segoe UI Semibold", 30f), Mono = new Font("Consolas", 13f), Head = new Font("Georgia", 16f, FontStyle.Bold), Lead = new Font("Segoe UI Semibold", 20f);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    /// <summary>Dark title bar for a window (Windows 10 build 18985+ and 11); harmless where unsupported.</summary>
    public static void DarkTitle(Form f)
    {
        Action set = () => { try { int on = 1; if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4); } catch { } };
        if (f.IsHandleCreated) set(); else f.HandleCreated += delegate { set(); };
    }
    public static Button Flat(Button b, Color c)
    {
        b.FlatStyle = FlatStyle.Flat; b.BackColor = Surface3; b.ForeColor = c; b.Font = Body; b.UseVisualStyleBackColor = false; b.FlatAppearance.BorderColor = Muted; b.FlatAppearance.MouseOverBackColor = Border; b.FlatAppearance.MouseDownBackColor = Surface; b.Cursor = Cursors.Hand; return b;
    }
    /// <summary>The kind of a grant request, in words the human recognises.</summary>
    public static string Kind(string k) { return k == "host" ? "Web domain" : k == "agent" ? "Sub-agent" : k == "tty" ? "Terminal typing" : k == "source_kind" ? "Source kind" : k == "code" ? "Code injection" : k == "message" ? "Session message" : k; }
    public static Color KindColor(string k) { return k == "host" ? Info : k == "agent" ? Peer : k == "tty" ? Tool : k == "source_kind" ? Info : k == "code" ? Bad : k == "message" ? Peer : Muted; }
    public static GraphicsPath Round(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }
    public static string Span(TimeSpan s)
    {
        if (s.TotalMinutes < 1) return "under a minute";
        if (s.TotalHours < 1) return (int)s.TotalMinutes + " min";
        if (s.TotalDays < 1) return (int)s.TotalHours + "h " + s.Minutes + "m";
        return (int)s.TotalDays + "d " + s.Hours + "h";
    }
    /// <summary>An explicit time mark: "anytime" when there is none (window not started or already reset), else "3:20 PM" today or "Sun 3:20 PM" with the day.</summary>
    public static string Mark(DateTime? d)
    {
        if (!d.HasValue || d.Value <= DateTime.Now) return "anytime";
        return d.Value.Date == DateTime.Now.Date ? d.Value.ToString("h:mm tt") : d.Value.ToString("ddd h:mm tt");
    }
    public static DateTime? When(string iso)
    {
        DateTime d; if (string.IsNullOrEmpty(iso)) return null;
        try { return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out d) ? (DateTime?)d.ToLocalTime() : null; }
        catch (ArgumentException) { return null; }
    }
}

static class J
{
    static JavaScriptSerializer S = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    public static object Parse(string s) { try { return S.DeserializeObject(s); } catch { return null; } }
    public static Dictionary<string, object> D(object o) { return o as Dictionary<string, object>; }
    public static object[] A(object o)
    {
        var a = o as object[]; if (a != null) return a;
        var l = o as System.Collections.ArrayList; return l != null ? l.ToArray() : new object[0];
    }
    public static object G(object o, string k) { var d = D(o); object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
    public static string Str(object o, string k) { var v = G(o, k); return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture); }
    public static double Num(object o, string k, double def)
    {
        double r; return double.TryParse(Str(o, k), NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : def;
    }
    public static bool Bool(object o, string k) { var v = G(o, k); return v is bool && (bool)v; }
}

// ---------------------------------------------------------------- the WSL side
static class Wsl
{
    static readonly string[] Files = { "relay.py", "relayd.py", "accounts.py", "usage.py", "watch.py" };
    const string Dir = "$HOME/.local/share/claude-relay";

    static string Exec(string shell, byte[] stdin, int timeoutMs)
    {
        var psi = new ProcessStartInfo("wsl.exe", "-e sh -c \"" + shell + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        using (var p = Process.Start(psi))
        {
            if (stdin != null) p.StandardInput.BaseStream.Write(stdin, 0, stdin.Length);
            p.StandardInput.Close();
            var err = p.StandardError.ReadToEndAsync();
            var outp = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return "{\"ok\":false,\"error\":\"helper timed out\"}"; }
            return outp.Result;
        }
    }

    /// <summary>Writes the helper files; when any changed, restarts the background service so it runs the new code. Returns true if something changed.</summary>
    public static bool Install()
    {
        if (DemoDir != null) return false;
        var asm = Assembly.GetExecutingAssembly(); bool changed = false;
        foreach (var f in Files)
            using (var s = asm.GetManifestResourceStream(f))
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                var o = Exec("mkdir -p " + Dir + " && cat > " + Dir + "/" + f + ".new && if cmp -s " + Dir + "/" + f + ".new " + Dir + "/" + f + "; then rm " + Dir + "/" + f + ".new; else mv " + Dir + "/" + f + ".new " + Dir + "/" + f + "; echo changed; fi", ms.ToArray(), 15000);
                if (o.Contains("changed")) changed = true;
            }
        if (changed) Exec("systemctl --user restart claude-relayd", null, 20000);
        return changed;
    }

    /// <summary>One helper command; args must be plain tokens (pids, key names, e-mail addresses). Text goes through stdin.</summary>
    public static string DemoDir;   // --demo-data=DIR: every answer comes from DIR/<command>.json (sample data), and nothing runs in WSL
    public static object Call(string args, string text, int timeoutMs)
    {
        if (DemoDir != null) { var f = Path.Combine(DemoDir, args.Split(' ')[0] + ".json"); return (File.Exists(f) ? J.Parse(File.ReadAllText(f)) : null) ?? new Dictionary<string, object>(); }
        var raw = Exec("exec python3 " + Dir + "/relay.py " + args, text == null ? null : new UTF8Encoding(false).GetBytes(text), timeoutMs);
        return J.Parse(raw) ?? new Dictionary<string, object> { { "ok", false }, { "error", "no answer from helper" } };
    }
}

// ---------------------------------------------------------------- what is on the screen right now (Windows UI Automation, read only)
static class Screen
{
    public static string Norm(string s) { return Regex.Replace(s ?? "", @"\s+", " ").Trim(); }

    /// <summary>Text of the selected tab of every Windows Terminal window. Background tabs have no control, so they cannot be read.</summary>
    public static List<string> ReadAll()
    {
        var res = new List<string>();
        try
        {
            var root = AutomationElement.RootElement;
            var wins = root.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement w in wins)
            {
                string cls; try { cls = w.Current.ClassName; } catch { continue; }
                if (cls != "CASCADIA_HOSTING_WINDOW_CLASS" && cls != "ConsoleWindowClass") continue;
                var terms = w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"));
                foreach (AutomationElement t in terms)
                {
                    object pat;
                    if (!t.TryGetCurrentPattern(TextPattern.Pattern, out pat)) continue;
                    res.Add(Norm(((TextPattern)pat).DocumentRange.GetText(-1)));
                }
            }
        }
        catch { }
        return res;
    }

    /// <summary>The words of a card that would show on screen: first 30 characters of its first line, markdown marks removed.</summary>
    public static string Fragment(string text)
    {
        foreach (var line in (text ?? "").Split('\n'))
        {
            var t = Norm(Regex.Replace(line, @"[*_`#>\-]", " "));
            if (t.Length >= 6) return t.Length > 30 ? t.Substring(0, 30) : t;
        }
        return "";
    }
    public static bool Seen(List<string> screens, string text)
    {
        var f = Fragment(text);
        return f.Length > 0 && screens.Any(s => s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}

class Sess
{
    public int Pid; public string Id = "", Name = "", Cwd = "", Status = "", Where = "", Model = "", Alert = "", Tty = "", Version = "", Last = ""; public int Queued; public bool Injectable;
    public string Key { get { return Where + ":" + Id + ":" + Pid; } }
}

class Card : Control
{
    public string Title = "", Time = "", Body = ""; public Color Accent = T.Info;
    public Card() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
    const TextFormatFlags Fl = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    public void Fit(int width)
    {
        Width = width;
        var sz = TextRenderer.MeasureText(Body, T.Body, new Size(width - 36, 0), Fl);
        Height = 40 + Math.Min(sz.Height, 260) + 14;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Bg);
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var p = T.Round(r, 8)) { using (var b = new SolidBrush(T.Surface)) g.FillPath(b, p); using (var pen = new Pen(T.Border)) g.DrawPath(pen, p); }
        using (var b = new SolidBrush(Accent)) g.FillRectangle(b, 0, 10, 3, Height - 20);
        TextRenderer.DrawText(g, Title, T.Bold, new Point(16, 9), Accent);
        var ts = TextRenderer.MeasureText(Time, T.Small);
        TextRenderer.DrawText(g, Time, T.Small, new Point(Width - ts.Width - 12, 11), T.Muted);
        TextRenderer.DrawText(g, Body, T.Body, new Rectangle(16, 36, Width - 36, Height - 46), T.Text, Fl | TextFormatFlags.EndEllipsis);
    }
}

class StatsView : Panel
{
    public Dictionary<string, object> Acct; public Sess Selected; public List<Sess> All = new List<Sess>(); public string Note = ""; public Dictionary<string, object> Packets, Insights; public string Mode = "Usage";
    ToolTip tip = new ToolTip();
    List<KeyValuePair<Rectangle, string>> hot = new List<KeyValuePair<Rectangle, string>>();
    string lastTip = ""; int lastH = 0;
    public StatsView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        AutoScroll = true; BackColor = T.Bg; DoubleBuffered = true; AutoScrollMinSize = new Size(700, 900);
        SetStyle(ControlStyles.Selectable, true); TabStop = true;
        VerticalScroll.SmallChange = 40; VerticalScroll.LargeChange = 240;
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (!Focused) Focus(); }       // otherwise a focused combo box eats the wheel
    protected override void OnScroll(ScrollEventArgs se) { tip.Hide(this); lastTip = ""; base.OnScroll(se); Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { tip.Hide(this); lastTip = ""; base.OnMouseWheel(e); Invalidate(); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
        foreach (var h in hot) if (h.Key.Contains(pt)) { if (h.Value != lastTip) { tip.Show(h.Value, this, e.X + 14, e.Y + 18, 6000); lastTip = h.Value; } return; }
        if (lastTip != "") { tip.Hide(this); lastTip = ""; }
    }

    static Color Sev(double pct) { return pct >= 95 ? T.Bad : pct >= 80 ? T.Warn : T.Info; }
    static string SevText(double pct) { return pct >= 95 ? "✕ Critical" : pct >= 80 ? "▲ High" : "✓ OK"; }
    static string K(double n) { return n >= 1e6 ? (n / 1e6).ToString("0.0") + "M" : n >= 1e3 ? (n / 1e3).ToString("0.#") + "k" : n.ToString("0"); }
    static double Nice(double m) { double p = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(m, 1)))); foreach (var f in new[] { 1.0, 2.0, 5.0, 10.0 }) if (f * p >= m) return f * p; return 10 * p; }
    static DateTime FromUnix(double t) { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t).ToLocalTime(); }

    void Card(Graphics g, Rectangle r)
    {
        using (var p = T.Round(r, 10)) { using (var b = new SolidBrush(T.Surface)) g.FillPath(b, p); using (var pen = new Pen(T.Border)) g.DrawPath(pen, p); }
    }
    // TextRenderer (GDI) ignores Graphics.TranslateTransform, shapes (GDI+) do not: text must be moved by the scroll offset by hand,
    // otherwise after scrolling the shapes move and the text stays behind or vanishes.
    static void Txt(Graphics g, string s, Font f, int x, int y, Color c)
    {
        var m = g.Transform; TextRenderer.DrawText(g, s, f, new Point(x + (int)m.OffsetX, y + (int)m.OffsetY), c, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    /// <summary>Point shapes, so identity never rests on colour alone: 0 circle, 1 diamond, 2 square, 3 triangle. A 2 px surface ring keeps overlapping marks apart.</summary>
    static void Marker(Graphics g, int shape, float x, float y, Color c)
    {
        float r = 5f;
        Action<float, Brush> draw = (rad, br) =>
        {
            if (shape == 0) g.FillEllipse(br, x - rad, y - rad, 2 * rad, 2 * rad);
            else if (shape == 1) g.FillPolygon(br, new[] { new PointF(x, y - rad - 1), new PointF(x + rad + 1, y), new PointF(x, y + rad + 1), new PointF(x - rad - 1, y) });
            else if (shape == 2) g.FillRectangle(br, x - rad, y - rad, 2 * rad, 2 * rad);
            else g.FillPolygon(br, new[] { new PointF(x, y - rad - 1), new PointF(x + rad + 1, y + rad), new PointF(x - rad - 1, y + rad) });
        };
        using (var ring = new SolidBrush(T.Surface)) draw(r + 2, ring);
        using (var b = new SolidBrush(c)) draw(r, b);
    }

    /// <summary>A smooth line through every point; markers only where they would not touch each other (always the last one), so dense data stays readable.</summary>
    void Series(Graphics g, List<PointF> pts, Color c, int shape, Rectangle clip, List<int> markAt = null)
    {
        var state = g.Save(); g.SetClip(new Rectangle(clip.X - 6, clip.Y - 8, clip.Width + 12, clip.Height + 16));
        if (pts.Count > 2) using (var pen = new Pen(c, 2f) { LineJoin = LineJoin.Round }) g.DrawCurve(pen, pts.ToArray(), 0.15f);
        else if (pts.Count == 2) using (var pen = new Pen(c, 2f)) g.DrawLines(pen, pts.ToArray());
        float lastX = float.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            bool last = i == pts.Count - 1; if (markAt != null && !markAt.Contains(i) && !last) continue;
            if (pts[i].X - lastX < 18 && !last) continue;
            if (last && lastX > float.MinValue && pts[i].X - lastX < 9) continue;
            Marker(g, shape, pts[i].X, pts[i].Y, c); lastX = pts[i].X;
        }
        g.Restore(state);
    }

    void Legend(Graphics g, int x, int y, string[] names, Color[] cols, int[] shapes)
    {
        for (int i = 0; i < names.Length; i++)
        {
            Marker(g, shapes[i], x + 6, y + 9, cols[i]); Txt(g, names[i], T.Small, x + 18, y + 2, T.Text);
            x += 28 + TextRenderer.MeasureText(names[i], T.Small).Width;
        }
    }

    void DrawGauge(Graphics g, Rectangle r, string title, object win, double burn)
    {
        Card(g, r);
        Txt(g, title, T.Bold, r.X + 16, r.Y + 12, T.Muted);
        if (win == null) { Txt(g, "no data yet", T.Body, r.X + 16, r.Y + 50, T.Muted); return; }
        double pct = J.Num(win, "pct", 0); var reset = T.When(J.Str(win, "resets_at"));
        if (reset.HasValue && reset.Value <= DateTime.Now) pct = 0;
        var col = Sev(pct);
        Txt(g, pct.ToString("0") + "%", T.Big, r.X + 16, r.Y + 32, T.Text);
        Txt(g, SevText(pct), T.Bold, r.X + 130, r.Y + 52, col);
        var bar = new Rectangle(r.X + 16, r.Y + 92, r.Width - 32, 10);
        using (var p = T.Round(bar, 4)) using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, p);
        int fw = (int)(bar.Width * Math.Min(100, pct) / 100.0);
        if (fw >= 8) { var f = new Rectangle(bar.X, bar.Y, fw, bar.Height); using (var p = T.Round(f, 4)) using (var b = new SolidBrush(col)) g.FillPath(b, p); }
        string line1 = (100 - pct).ToString("0") + "% left" + (reset.HasValue ? "  ·  resets in " + T.Span(reset.Value - DateTime.Now) + " (" + reset.Value.ToString("ddd h:mm tt") + ")" : "");
        Txt(g, line1, T.Small, r.X + 16, r.Y + 110, T.Text);
        string line2 = burn >= 0 ? "burn " + burn.ToString("0.0") + " pts / 10 min" + (burn > 0 ? "  ·  full in about " + T.Span(TimeSpan.FromMinutes((100 - pct) / burn * 10)) : "") : "burn: collecting samples";
        Txt(g, line2, T.Small, r.X + 16, r.Y + 128, T.Muted);
    }

    /// <summary>Frame of a line chart: card, title, y gridlines with labels, x tick labels. Returns the plot rectangle.</summary>
    Rectangle Frame(Graphics g, Rectangle cr, string title, double ymax, Func<double, string> ylab, DateTime t0, DateTime t1, int xticks)
    {
        Card(g, cr); Txt(g, title, T.Bold, cr.X + 16, cr.Y + 12, T.Muted);
        var plot = new Rectangle(cr.X + 56, cr.Y + 64, cr.Width - 84, cr.Height - 104);
        using (var pen = new Pen(Color.FromArgb(28, 255, 255, 255)))
            for (int i = 0; i <= 4; i++)
            {
                int yy = plot.Bottom - plot.Height * i / 4; g.DrawLine(pen, plot.X, yy, plot.Right, yy);
                var lab = ylab(ymax * i / 4); Txt(g, lab, T.Small, plot.X - 8 - TextRenderer.MeasureText(lab, T.Small).Width, yy - 8, T.Muted);
            }
        for (int i = 0; i <= xticks; i++)
        {
            var t = t0.AddSeconds((t1 - t0).TotalSeconds * i / xticks); int xx = plot.X + plot.Width * i / xticks;
            var lab = t.ToString("h:mm tt"); Txt(g, lab, T.Small, Math.Min(xx - 20, plot.Right - 44), plot.Bottom + 8, T.Muted);
        }
        return plot;
    }

    void UsageChart(Graphics g, Rectangle cr)
    {
        // the time axis fits the data: it starts at the first sample (at most 2 h back), so the line always runs from the left edge to now
        var smp = J.A(J.G(Acct, "samples")); var now = DateTime.Now; var floor = now.AddHours(-2); DateTime first = now;
        foreach (var s0 in smp) { var d0 = FromUnix(J.Num(s0, "t", 0)); if (d0 >= floor && d0 < first) first = d0; }
        var t0 = first > now.AddMinutes(-10) ? now.AddMinutes(-10) : first; double span = Math.Max(60, (now - t0).TotalSeconds);
        var plot = Frame(g, cr, "Usage over time (percent of limit, " + T.Span(now - t0) + ")", 100, v => v.ToString("0") + "%", t0, now, 4);
        Func<double, float> X = t => plot.X + (float)(plot.Width * (FromUnix(t) - t0).TotalSeconds / span);
        Func<double, float> Y = v => plot.Bottom - (float)(plot.Height * Math.Min(100, v) / 100.0);
        using (var pen = new Pen(T.Bad) { DashStyle = DashStyle.Dash }) { g.DrawLine(pen, plot.X, Y(97), plot.Right, Y(97)); }
        Txt(g, "swap at 97%", T.Small, plot.Right - 70, (int)Y(97) - 16, T.Bad);
        var five = new List<PointF>(); var week = new List<PointF>();
        foreach (var s in smp)
        {
            double t = J.Num(s, "t", 0); if (FromUnix(t) < t0) continue;
            if (J.G(s, "five") != null) five.Add(new PointF(X(t), Y(J.Num(s, "five", 0))));
            if (J.G(s, "week") != null) week.Add(new PointF(X(t), Y(J.Num(s, "week", 0))));
            hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)X(t) - 6, plot.Y, 12, plot.Height + 4), FromUnix(t).ToString("h:mm tt") + "   5-hour " + J.Str(s, "five") + "%   weekly " + J.Str(s, "week") + "%"));
        }
        Series(g, week, T.Peer, 1, plot); Series(g, five, T.Info, 0, plot);
        if (five.Count > 0 && week.Count > 0)   // direct labels at the line ends, pushed apart so they never overprint
        {
            var lf = five[five.Count - 1]; var lw = week[week.Count - 1]; float yf = lf.Y, yw = lw.Y; bool wkAbove = yw <= yf;
            if (Math.Abs(yf - yw) < 20) { if (wkAbove) { yw -= 10; yf += 10; } else { yf -= 10; yw += 10; } }
            int lx = (int)Math.Min(Math.Max(lf.X, lw.X) + 12, plot.Right - 44);
            Txt(g, "5-hour", T.Small, lx - 36, (int)yf - 8 + (yf < yw ? -22 : 14), T.Text); Txt(g, "Weekly", T.Small, lx - 36, (int)yw - 8 + (yw < yf ? -22 : 14), T.Text);
        }
        if (five.Count < 2) Txt(g, "Collecting samples (the background process takes one a minute).", T.Small, plot.X + 14, plot.Y + plot.Height / 2 - 8, T.Muted);
        Legend(g, cr.X + 16, cr.Y + 36, new[] { "5-hour", "Weekly" }, new[] { T.Info, T.Peer }, new[] { 0, 1 });
    }

    void TrajectoryChart(Graphics g, Rectangle cr)
    {
        // cumulative tokens over ACTIVE time: stretches with no request at all are folded into a short marked break, so the line is one trajectory from left to right
        var tr = J.A(J.G(Acct, "trajectory")); int first = -1;
        for (int i = 0; i < tr.Length; i++) if (J.Num(tr[i], "n", 0) > 0) { first = i; break; }
        double reqs = 0, cache = 0, cumF = 0, cumO = 0; var pos = new List<double>(); var cf = new List<double>(); var co = new List<double>(); var tt = new List<double>(); var nn = new List<int>(); var gaps = new List<double[]>();
        double xi = 0; int idle = 0;
        for (int i = Math.Max(first, 0); first >= 0 && i < tr.Length; i++)
        {
            int n = (int)J.Num(tr[i], "n", 0);
            if (n == 0) { idle++; continue; }
            if (idle >= 3) { gaps.Add(new[] { xi + 0.5, idle * 10.0 }); xi += 1.5; } else xi += idle; idle = 0;
            cumF += J.Num(tr[i], "fresh", 0); cumO += J.Num(tr[i], "out", 0); reqs += n; cache += J.Num(tr[i], "cr", 0);
            pos.Add(xi); cf.Add(cumF); co.Add(cumO); tt.Add(J.Num(tr[i], "t", 0)); nn.Add(n); xi += 1;
        }
        double mx = Nice(Math.Max(1000, cumF)); double xmax = Math.Max(1, xi - 1);
        string[] xl = new string[5]; for (int k = 0; k < 5; k++) { if (pos.Count == 0) { xl[k] = ""; continue; } double target = xmax * k / 4; int bi = 0; for (int q = 0; q < pos.Count; q++) if (Math.Abs(pos[q] - target) < Math.Abs(pos[bi] - target)) bi = q; xl[k] = FromUnix(tt[bi]).ToString("h:mm tt"); }
        var plot = FrameX(g, cr, "Token burn trajectory (cumulative, active time only, all sessions)", mx, v => K(v), xl, 66);
        var fresh = new List<PointF>(); var outp = new List<PointF>();
        for (int i = 0; i < pos.Count; i++)
        {
            float x = plot.X + (float)(plot.Width * pos[i] / xmax);
            fresh.Add(new PointF(x, plot.Bottom - (float)(plot.Height * cf[i] / mx))); outp.Add(new PointF(x, plot.Bottom - (float)(plot.Height * co[i] / mx)));
            var dt = FromUnix(tt[i]); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)x - 6, plot.Y, 12, plot.Height + 4), dt.ToString("ddd h:mm") + " to " + dt.AddMinutes(10).ToString("h:mm tt") + ":  " + nn[i] + " requests, total so far " + K(cf[i]) + " new tokens"));
        }
        foreach (var gp in gaps) { float x = plot.X + (float)(plot.Width * gp[0] / xmax); using (var pen = new Pen(Color.FromArgb(90, T.Muted)) { DashStyle = DashStyle.Dot }) g.DrawLine(pen, x, plot.Y, x, plot.Bottom); Txt(g, "idle " + T.Span(TimeSpan.FromMinutes(gp[1])), T.Small, (int)x + 4, plot.Y + 2, T.Muted); }
        Series(g, outp, T.Good, 2, plot); Series(g, fresh, T.Info, 0, plot);
        Legend(g, cr.X + 16, cr.Y + 36, new[] { "New tokens (input, cache write, output)", "Output tokens" }, new[] { T.Info, T.Good }, new[] { 0, 2 });
        string sm = K(cumF) + " new  ·  " + K(cache) + " cache reads  ·  " + reqs + " requests";
        Txt(g, sm, T.Small, cr.X + cr.Width - 16 - TextRenderer.MeasureText(sm, T.Small).Width, cr.Y + 14, T.Muted);
        if (pos.Count == 0) Txt(g, "No requests logged yet. The background process logs them as they finish.", T.Small, plot.X + 14, plot.Y + plot.Height / 2 - 8, T.Muted);
    }

    /// <summary>Frame with evenly spaced request numbers on x (labelled with the time of that request).</summary>
    Rectangle FrameX(Graphics g, Rectangle cr, string title, double ymax, Func<double, string> ylab, string[] xl, int top = 40)
    {
        Card(g, cr); Txt(g, title, T.Bold, cr.X + 16, cr.Y + 12, T.Muted);
        var plot = new Rectangle(cr.X + 56, cr.Y + top, cr.Width - 84, cr.Height - top - 36);
        using (var pen = new Pen(Color.FromArgb(28, 255, 255, 255)))
            for (int i = 0; i <= 3; i++) { int yy = plot.Bottom - plot.Height * i / 3; g.DrawLine(pen, plot.X, yy, plot.Right, yy); var lab = ylab(ymax * i / 3); Txt(g, lab, T.Small, plot.X - 8 - TextRenderer.MeasureText(lab, T.Small).Width, yy - 8, T.Muted); }
        for (int i = 0; i < xl.Length; i++) { int xx = plot.X + plot.Width * i / Math.Max(1, xl.Length - 1); Txt(g, xl[i], T.Small, Math.Min(xx - 20, plot.Right - 44), plot.Bottom + 6, T.Muted); }
        return plot;
    }

    void PacketCharts(Graphics g, int pad, int W, ref int y)
    {
        var pk = J.A(J.G(Packets, "packets")); int n = Math.Min(60, pk.Length); var pts = pk.Skip(pk.Length - n).ToArray();
        if (n == 0) { var r0 = new Rectangle(pad, y, W, 56); Card(g, r0); Txt(g, "No requests found in this session's transcript yet.", T.Small, r0.X + 16, r0.Y + 20, T.Muted); y += 72; return; }
        var xl = new string[5]; for (int i = 0; i < 5; i++) xl[i] = "#" + (pk.Length - n + 1 + (n - 1) * i / 4) + "  " + FromUnix(J.Num(pts[(n - 1) * i / 4], "t", 0)).ToString("h:mm tt");
        Func<object, double> fresh = p => J.Num(p, "in", 0) + J.Num(p, "cache_write", 0) + J.Num(p, "out", 0);
        var sortedF = pts.Select(fresh).OrderBy(v => v).ToArray(); double med = sortedF[sortedF.Length / 2], p90 = sortedF[(int)(sortedF.Length * 0.9)];
        Func<int, float> X = i => (float)i / Math.Max(1, n - 1);

        // 1. what each request cost you in new tokens: stems, outliers marked and labelled
        double mx = Nice(Math.Max(1000, sortedF[sortedF.Length - 1])); var cr = new Rectangle(pad, y, W, 200);
        var plot = FrameX(g, cr, "New tokens per request (input, cache write, output): spikes are what burns your limit", mx, v => K(v), xl);
        for (int i = 0; i < n; i++)
        {
            double f = fresh(pts[i]); bool big = f > p90 && f > 2 * med; float x = plot.X + plot.Width * X(i), yy = plot.Bottom - (float)(plot.Height * f / mx);
            using (var pen = new Pen(Color.FromArgb(big ? 200 : 110, big ? T.Bad : T.Info), 2f)) g.DrawLine(pen, x, plot.Bottom, x, yy);
            Marker(g, big ? 3 : 0, x, yy, big ? T.Bad : T.Info); if (big) Txt(g, K(f), T.Small, (int)x - 14, (int)yy - 24, T.Bad);
            hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)x - 6, plot.Y, 12, plot.Height + 6), FromUnix(J.Num(pts[i], "t", 0)).ToString("h:mm:ss tt") + ": " + K(f) + " new tokens\n" + J.Str(pts[i], "text")));
        }
        Legend(g, cr.Right - 330, cr.Y + 10, new[] { "Request", "Outlier (top 10%, 2x median)" }, new[] { T.Info, T.Bad }, new[] { 0, 3 });
        y += 216;

        // 2. how much of each prompt was served from cache (a collapse here means every request pays full price)
        cr = new Rectangle(pad, y, W, 190); plot = FrameX(g, cr, "Served from cache per request (percent of the prompt)", 100, v => v.ToString("0") + "%", xl);
        using (var pen = new Pen(T.Good) { DashStyle = DashStyle.Dash }) g.DrawLine(pen, plot.X, plot.Bottom - plot.Height * 0.8f, plot.Right, plot.Bottom - plot.Height * 0.8f);
        Txt(g, "healthy 80%", T.Small, plot.Right - 70, (int)(plot.Bottom - plot.Height * 0.8f) - 16, T.Good);
        var hp = new List<PointF>(); var low = new List<int>();
        for (int i = 0; i < n; i++) { if (J.G(pts[i], "hit") == null) continue; double h = J.Num(pts[i], "hit", 0) * 100; var p = new PointF(plot.X + plot.Width * X(i), plot.Bottom - (float)(plot.Height * h / 100)); hp.Add(p); if (h < 50) low.Add(hp.Count - 1); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)p.X - 6, plot.Y, 12, plot.Height + 6), FromUnix(J.Num(pts[i], "t", 0)).ToString("h:mm:ss tt") + ": " + h.ToString("0") + "% from cache")); }
        Series(g, hp, T.Info, 1, plot); foreach (var k in low) Marker(g, 3, hp[k].X, hp[k].Y, T.Bad);
        Legend(g, cr.Right - 300, cr.Y + 10, new[] { "Request", "Under 50%" }, new[] { T.Info, T.Bad }, new[] { 1, 3 });
        y += 206;

        // 3. how long each request took, and the speed it generated at
        double mt = 5; foreach (var p in pts) mt = Math.Max(mt, J.Num(p, "took", 0)); mt = Nice(mt);
        cr = new Rectangle(pad, y, W, 190); plot = FrameX(g, cr, "Response time per request (seconds the model took to answer)", mt, v => v.ToString("0") + " s", xl);
        var tp = new List<PointF>();
        for (int i = 0; i < n; i++)
        {
            if (J.G(pts[i], "took") == null) continue; double sec = J.Num(pts[i], "took", 0); var p = new PointF(plot.X + plot.Width * X(i), plot.Bottom - (float)(plot.Height * Math.Min(mt, sec) / mt)); tp.Add(p);
            double rate = sec > 0 ? J.Num(pts[i], "out", 0) / sec : 0; hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)p.X - 6, plot.Y, 12, plot.Height + 6), FromUnix(J.Num(pts[i], "t", 0)).ToString("h:mm:ss tt") + ": " + sec.ToString("0.0") + " s, " + J.Num(pts[i], "out", 0).ToString("N0") + " tokens out (" + rate.ToString("0") + " tokens/s)"));
        }
        Series(g, tp, T.Tool, 2, plot);
        y += 206;

        // the five most expensive requests, in words
        var top = pts.OrderByDescending(fresh).Take(5).ToArray(); var tr = new Rectangle(pad, y, W, 52 + top.Length * 26); Card(g, tr);
        Txt(g, "Most expensive requests in this window", T.Bold, tr.X + 16, tr.Y + 12, T.Muted); int ty = tr.Y + 40;
        foreach (var p in top) { Txt(g, FromUnix(J.Num(p, "t", 0)).ToString("h:mm tt"), T.Small, tr.X + 16, ty, T.Muted); Txt(g, "+" + K(fresh(p)), T.Bold, tr.X + 90, ty - 2, T.Bad); TxtR(g, J.Str(p, "text"), T.Small, new Rectangle(tr.X + 170, ty, tr.Width - 190, 20), T.Text, TextFormatFlags.EndEllipsis); ty += 26; }
        y += tr.Height + 16;
    }

    void LatestPacket(Graphics g, Rectangle r)
    {
        Card(g, r); Txt(g, "Latest packet", T.Bold, r.X + 16, r.Y + 12, T.Muted);
        var pk = J.A(J.G(Packets, "packets")); if (pk.Length == 0) { Txt(g, "waiting for a request", T.Small, r.X + 16, r.Y + 40, T.Muted); return; }
        var p = pk[pk.Length - 1]; double[] v = { J.Num(p, "cache_read", 0), J.Num(p, "cache_write", 0), J.Num(p, "in", 0), J.Num(p, "out", 0) };
        string[] names = { "Read from cache", "Written to cache", "New input", "Output" }; Color[] cols = { T.Info, T.Peer, T.Warn, T.Good };
        double tot = Math.Max(1, v.Sum()); int x = r.X + 16, w = r.Width - 32;
        for (int i = 0; i < 4; i++)
        {
            int sw = (int)(w * v[i] / tot); if (v[i] > 0 && sw < 4) sw = 4;
            if (sw > 2) using (var b = new SolidBrush(cols[i])) g.FillRectangle(b, x, r.Y + 40, sw - 2, 16);   // 2 px surface gap between segments
            hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle(x, r.Y + 40, Math.Max(sw, 2), 16), names[i] + ": " + v[i].ToString("N0") + " tokens")); x += sw;
        }
        int lx = r.X + 16; for (int i = 0; i < 4; i++) { using (var b = new SolidBrush(cols[i])) g.FillRectangle(b, lx, r.Y + 66, 10, 10); Txt(g, names[i] + " " + K(v[i]), T.Small, lx + 14, r.Y + 62, T.Text); lx += 30 + TextRenderer.MeasureText(names[i] + " " + K(v[i]), T.Small).Width; }
        var rect = new Rectangle(r.X + 16, r.Y + 88, r.Width - 32, r.Height - 96);
        var mt = g.Transform; rect.Offset((int)mt.OffsetX, (int)mt.OffsetY);
        TextRenderer.DrawText(g, J.Str(p, "text"), T.Small, rect, T.Muted, TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
    }

    // ---------------------------------------------------------------- one tab at a time: only the visible tab is painted
    static void TxtR(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags fl)
    {
        var m = g.Transform; r.Offset((int)m.OffsetX, (int)m.OffsetY); TextRenderer.DrawText(g, s, f, r, c, fl | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
    void Tile(Graphics g, Rectangle r, string label, string value, string sub, Color col)
    {
        Card(g, r); Txt(g, label, T.Small, r.X + 14, r.Y + 10, T.Muted); Txt(g, value, T.Big, r.X + 14, r.Y + 26, col);
        Txt(g, sub, T.Small, r.X + 14, r.Bottom - 22, T.Muted);
    }
    static string Ago(double t) { var s = DateTime.Now - FromUnix(t); return s.TotalMinutes < 1 ? "just now" : T.Span(s) + " ago"; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Bg);
        g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
        hot.Clear();
        int pad = 16, W = Math.Max(640, ClientSize.Width - 2 * pad), y = pad;
        switch (Mode)
        {
            case "Tokens": y = DrawTokens(g, pad, W, y); break;
            case "Session": y = DrawSession(g, pad, W, y); break;
            case "Network": y = DrawNetwork(g, pad, W, y); break;
            case "Incidents": y = DrawIncidents(g, pad, W, y); break;
            default: y = DrawUsage(g, pad, W, y); break;
        }
        if (y + pad != lastH) { lastH = y + pad; BeginInvoke((Action)(() => AutoScrollMinSize = new Size(700, lastH))); }
    }

    int DrawUsage(Graphics g, int pad, int W, int y)
    {
        var a = Acct; var act = J.G(a, "active"); var usage = J.G(a, "usage"); var dm = J.G(a, "daemon");
        Txt(g, "Account", T.Head, pad, y, T.Text);
        Txt(g, a == null ? "reading…" : act == null ? J.Str(a, "error") : J.Str(act, "email"), T.Body, pad + 90, y + 2, T.Muted);
        bool alive = dm != null && J.Bool(dm, "alive");
        string ds = alive ? "● background process running  ·  updated " + J.Num(dm, "age", 0).ToString("0") + " s ago" : "○ background process not running";
        Txt(g, ds, T.Small, pad + W - TextRenderer.MeasureText(ds, T.Small).Width, y + 4, alive ? T.Good : T.Bad);
        y += 34;
        string note = a == null ? "" : J.Str(a, "error"); double sa = J.Num(a, "stale_age", 0);
        if (sa > 150) note = "usage numbers are " + T.Span(TimeSpan.FromSeconds(sa)) + " old: the usage endpoint is rate limiting, so the background process backs off";
        else if (note.Contains("429")) note = "usage endpoint is rate limiting (HTTP 429); retrying with a back-off";
        if (note != "" && act != null) { Txt(g, "\u25B2 " + note, T.Small, pad, y - 4, T.Warn); y += 22; }
        int gw = (W - pad) / 2; var burn = J.G(a, "burn10");
        DrawGauge(g, new Rectangle(pad, y, gw, 152), "5-hour window", J.G(usage, "five_hour"), burn == null || J.G(burn, "five") == null ? -1 : J.Num(burn, "five", -1));
        DrawGauge(g, new Rectangle(pad + gw + pad, y, gw, 152), "Weekly window", J.G(usage, "weekly"), burn == null || J.G(burn, "week") == null ? -1 : J.Num(burn, "week", -1));
        y += 168;
        UsageChart(g, new Rectangle(pad, y, W, 250)); y += 266;

        var pool = J.A(J.G(a, "pool")); var miss = J.A(J.G(a, "missing")); var lg = J.G(a, "logins");
        var we = J.G(a, "wait_estimate"); int ph = 56 + (we != null ? 30 : 0) + Math.Max(1, pool.Length) * 24 + (miss.Length > 0 || J.Str(lg, "current") != "" ? 50 : 0);
        var pr = new Rectangle(pad, y, W, ph); Card(g, pr);
        Txt(g, "Accounts", T.Bold, pr.X + 16, pr.Y + 12, T.Muted);
        Txt(g, "Registered", T.Small, pr.X + 250, pr.Y + 14, T.Muted); Txt(g, "5-hour used  \u00B7  limit resets", T.Small, pr.X + 350, pr.Y + 14, T.Muted); Txt(g, "Weekly used  \u00B7  limit resets", T.Small, pr.X + 560, pr.Y + 14, T.Muted); Txt(g, "Billing date", T.Small, pr.X + 780, pr.Y + 14, T.Muted);
        int ry = pr.Y + 40; var dec = J.G(a, "decision");
        foreach (var o in pool)
        {
            string em = J.Str(o, "email"); bool isActive = act != null && em == J.Str(act, "email");
            Txt(g, em, T.Body, pr.X + 16, ry, T.Text);
            var cd = T.When(J.Str(o, "created_at")); Txt(g, cd.HasValue ? cd.Value.ToString("yyyy-MM-dd") : "-", T.Small, pr.X + 250, ry + 2, T.Muted);
            Func<string, string> pc = k => { var w = J.G(o, k); if (w == null || J.Str(w, "pct") == "") return "not read"; var r = T.When(J.Str(w, "resets_at")); return J.Num(w, "pct", 0).ToString("0") + "%  \u00B7  " + T.Mark(r); };
            Txt(g, pc("five_hour"), T.Small, pr.X + 350, ry + 2, T.Text); Txt(g, pc("weekly"), T.Small, pr.X + 560, ry + 2, T.Text);
            var bil = J.G(o, "billing"); string bn = bil == null ? "" : J.Str(bil, "next");
            Txt(g, bn != "" ? bn + " (est.)" : "-", T.Small, pr.X + 780, ry + 2, bn != "" ? T.Text : T.Muted);
            Txt(g, isActive ? "● active" : (dec != null && (J.Str(dec, "to") == em || J.Str(dec, "use") == em) ? "→ next" : ""), T.Small, pr.X + 940, ry + 2, isActive ? T.Good : T.Info);
            ry += 24;
        }
        if (we != null)
        {
            var hit = T.When(J.Str(we, "hit_at")); var at = T.When(J.Str(we, "soonest_at")); string who = J.Str(we, "soonest");
            string txt = J.Str(we, "wait_s") == "" ? "Estimated wait: unknown (no reset time is known yet for any account)."
                : "If the limit is hit " + (hit.HasValue ? T.Mark(hit) : "") + ", the soonest use is " + (J.Bool(we, "anytime") ? who + " (anytime)" : who + " at " + T.Mark(at)) + ". Wait: " + (J.Num(we, "wait_s", 0) <= 0 ? "none" : T.Span(TimeSpan.FromSeconds(J.Num(we, "wait_s", 0))));
            Txt(g, txt, T.Small, pr.X + 16, ry + 6, J.Num(we, "wait_s", 0) > 0 ? T.Warn : T.Good); ry += 30;
        }
        if (pool.Length == 0) { Txt(g, "Only the signed-in account is known so far.", T.Small, pr.X + 16, ry, T.Muted); ry += 24; }
        if (J.Str(lg, "current") != "") Txt(g, "▶ Waiting for your approval in the browser for " + J.Str(lg, "current") + (J.A(J.G(lg, "queue")).Length > 0 ? "  (" + J.A(J.G(lg, "queue")).Length + " more queued)" : ""), T.Small, pr.X + 16, ry + 4, T.Warn);
        else if (miss.Length > 0) TxtR(g, miss.Length + " account(s) not signed in yet: " + string.Join(", ", miss.Select(m => Convert.ToString(m)).ToArray()), T.Small, new Rectangle(pr.X + 16, ry + 4, pr.Width - 32, 40), T.Muted, TextFormatFlags.WordBreak);
        y += ph + 16;

        // restarts and stops are bookkeeping: folded into one line; real actions are shown large, with a coloured label
        var all = J.A(J.G(a, "events")); var real = all.Where(o => { var k = J.Str(o, "kind"); return k != "started" && k != "stopped"; }).Reverse().Take(6).ToArray();
        int restarts = all.Count(o => J.Str(o, "kind") == "started"); int eh = 52 + Math.Max(1, real.Length) * 30;
        var er = new Rectangle(pad, y, W, eh); Card(g, er); Txt(g, "What the background process did", T.Bold, er.X + 16, er.Y + 12, T.Muted);
        Txt(g, restarts + " start(s) recently  ·  runs from CentOS start-up", T.Small, er.Right - 16 - TextRenderer.MeasureText(restarts + " start(s) recently  ·  runs from CentOS start-up", T.Small).Width, er.Y + 14, T.Muted);
        int ey = er.Y + 44;
        foreach (var o in real)
        {
            string kind = J.Str(o, "kind"); var col = kind == "switched" || kind == "login_added" ? T.Good : kind.EndsWith("failed") || kind.EndsWith("error") ? T.Bad : kind == "wait" || kind == "wait_or_switch" || kind == "holding" ? T.Warn : T.Info;
            Txt(g, FromUnix(J.Num(o, "t", 0)).ToString("ddd h:mm tt"), T.Body, er.X + 16, ey, T.Text);
            var chip = new Rectangle(er.X + 150, ey - 2, 150, 24); using (var gp = T.Round(chip, 6)) using (var b = new SolidBrush(Color.FromArgb(46, col))) g.FillPath(b, gp);
            TxtR(g, kind.Replace('_', ' '), T.Bold, new Rectangle(chip.X + 10, chip.Y + 2, chip.Width - 16, 20), col, TextFormatFlags.EndEllipsis);
            TxtR(g, J.Str(o, "detail"), T.Body, new Rectangle(er.X + 316, ey, er.Width - 336, 22), T.Text, TextFormatFlags.EndEllipsis); ey += 30;
        }
        if (real.Length == 0) Txt(g, "No account actions yet: it is watching, and will swap at 97%.", T.Body, er.X + 16, ey, T.Muted);
        y += eh + 16;
        var wr = new Rectangle(pad, y, W, 70); Card(g, wr);
        Txt(g, "Estimated wait (all sessions share the signed-in account)", T.Bold, wr.X + 16, wr.Y + 12, T.Muted);
        string wl = "Waiting on data";
        if (usage != null)
        {
            var f5 = T.When(J.Str(J.G(usage, "five_hour"), "resets_at")); var wk = T.When(J.Str(J.G(usage, "weekly"), "resets_at"));
            wl = (f5.HasValue ? "5-hour window frees in " + T.Span(f5.Value - DateTime.Now) + " (" + f5.Value.ToString("h:mm tt") + ")" : "") + (wk.HasValue ? "     Weekly frees in " + T.Span(wk.Value - DateTime.Now) + " (" + wk.Value.ToString("ddd h:mm tt") + ")" : "");
        }
        Txt(g, wl, T.Body, wr.X + 16, wr.Y + 38, T.Text);
        return y + 86;
    }

    /// <summary>Activity heat map: columns are the last 24 hours, rows the six 10-minute slots of each hour; one hue, light to dark by request count.</summary>
    void HeatMap(Graphics g, Rectangle cr, object[] tr)
    {
        Card(g, cr); Txt(g, "Request activity, last 24 hours (each cell is 10 minutes)", T.Bold, cr.X + 16, cr.Y + 12, T.Muted);
        double mx = 1; foreach (var p in tr) mx = Math.Max(mx, J.Num(p, "n", 0));
        int cols = 24, rows = 6, gap = 2, cw = (cr.Width - 90) / cols - gap, ch = 14, x0 = cr.X + 70, y0 = cr.Y + 40;
        var endT = tr.Length > 0 ? J.Num(tr[tr.Length - 1], "t", 0) : 0; var endHour = FromUnix(endT); var firstHour = new DateTime(endHour.Year, endHour.Month, endHour.Day, endHour.Hour, 0, 0).AddHours(-(cols - 1));
        foreach (var p in tr)
        {
            var d = FromUnix(J.Num(p, "t", 0)); int col = (int)Math.Floor((d - firstHour).TotalHours); if (col < 0 || col >= cols) continue; int row = d.Minute / 10;
            double n = J.Num(p, "n", 0); var rc = new Rectangle(x0 + col * (cw + gap), y0 + row * (ch + gap), cw, ch);
            Color c = n <= 0 ? T.Surface3 : Color.FromArgb(70 + (int)(185 * Math.Min(1, n / mx)), T.Info);
            using (var gp = T.Round(rc, 3)) using (var b = new SolidBrush(c)) g.FillPath(b, gp);
            if (n > 0) hot.Add(new KeyValuePair<Rectangle, string>(rc, d.ToString("ddd h:mm tt") + ":  " + n + " requests, " + K(J.Num(p, "fresh", 0)) + " new tokens"));
        }
        for (int c2 = 0; c2 < cols; c2 += 4) Txt(g, firstHour.AddHours(c2).ToString("h tt"), T.Small, x0 + c2 * (cw + gap), y0 + rows * (ch + gap) + 4, T.Muted);
        for (int r2 = 0; r2 < rows; r2 += 2) Txt(g, ":" + (r2 * 10).ToString("00"), T.Small, cr.X + 36, y0 + r2 * (ch + gap), T.Muted);
    }

    int DrawTokens(Graphics g, int pad, int W, int y)
    {
        var tr = J.A(J.G(Acct, "trajectory")); double reqs = 0, fresh = 0, cache = 0;
        foreach (var p in tr) { reqs += J.Num(p, "n", 0); fresh += J.Num(p, "fresh", 0); cache += J.Num(p, "cr", 0); }
        double hit = cache + fresh > 0 ? 100 * cache / (cache + fresh) : 0; int tw = (W - 3 * pad) / 4;
        double cost = J.Num(Packets, "cost", -1);
        Tile(g, new Rectangle(pad, y, tw, 96), "Requests, 24 h", reqs.ToString("N0"), "all live sessions", T.Text);
        Tile(g, new Rectangle(pad + (tw + pad), y, tw, 96), "New tokens, 24 h", K(fresh), "input + cache write + output", T.Info);
        Tile(g, new Rectangle(pad + 2 * (tw + pad), y, tw, 96), "Served from cache", hit.ToString("0") + "%", K(cache) + " tokens read", hit >= 80 ? T.Good : hit >= 50 ? T.Warn : T.Bad);
        Tile(g, new Rectangle(pad + 3 * (tw + pad), y, tw, 96), "Selected session cost", cost >= 0 ? "$" + cost.ToString("0.00") : "-", "from its transcript", T.Text);
        y += 112;
        HeatMap(g, new Rectangle(pad, y, W, 140), tr); y += 156;
        TrajectoryChart(g, new Rectangle(pad, y, W, 230)); y += 246;
        if (Selected != null && Selected.Where == "local") { LatestPacket(g, new Rectangle(pad, y, W, 130)); y += 146; PacketCharts(g, pad, W, ref y); }
        else { var r = new Rectangle(pad, y, W, 56); Card(g, r); Txt(g, "Packets are read from local session transcripts. Pick a local session in the drop-down to see its requests.", T.Small, r.X + 16, r.Y + 20, T.Muted); y += 72; }
        return y;
    }

    int DrawSession(Graphics g, int pad, int W, int y)
    {
        var sr = new Rectangle(pad, y, W, 150); Card(g, sr);
        Txt(g, "Selected session", T.Bold, sr.X + 16, sr.Y + 12, T.Muted);
        var s = Selected;
        if (s == null) Txt(g, "none live", T.Body, sr.X + 16, sr.Y + 42, T.Muted);
        else
        {
            Txt(g, (s.Where == "cloud" ? "☁ " : "") + s.Name, T.Head, sr.X + 16, sr.Y + 36, T.Text);
            var L = new List<string>(); L.Add("State: " + s.Status + (s.Alert != "" ? "   ▲ alert: " + s.Alert : ""));
            if (s.Where == "cloud") { L.Add("Model: " + (s.Model == "" ? "?" : s.Model)); L.Add("Last activity: " + (T.When(s.Last).HasValue ? T.When(s.Last).Value.ToString("ddd h:mm tt") : "-")); L.Add(s.Model.IndexOf("haiku", StringComparison.OrdinalIgnoreCase) >= 0 ? "Draws on this Claude account" : "Has its own limit (not read here)"); }
            else { L.Add("Terminal " + s.Tty + "   pid " + s.Pid + "   Claude " + s.Version); L.Add("Queued in back end: " + s.Queued); L.Add(s.Cwd); }
            int ly = sr.Y + 66; foreach (var l in L) { Txt(g, l, T.Small, sr.X + 16, ly, T.Muted); ly += 18; }
        }
        int loc = All.Count(x => x.Where == "local"), cl = All.Count(x => x.Where == "cloud"), busy = All.Count(x => x.Status == "busy");
        Txt(g, "All sessions", T.Bold, sr.X + W / 2, sr.Y + 12, T.Muted); Txt(g, All.Count + " live", T.Big, sr.X + W / 2, sr.Y + 32, T.Text);
        Txt(g, loc + " local · " + cl + " cloud · " + busy + " busy", T.Small, sr.X + W / 2, sr.Y + 80, T.Muted); Txt(g, "Not tied to the drop-down", T.Small, sr.X + W / 2, sr.Y + 98, T.Muted);
        y += 166;
        if (s == null || s.Where != "local") { var r = new Rectangle(pad, y, W, 56); Card(g, r); Txt(g, "Tool, turn and error insights are read from local session transcripts.", T.Small, r.X + 16, r.Y + 20, T.Muted); return y + 72; }

        var tools = J.A(J.G(Insights, "tools")); var turns = J.A(J.G(Insights, "turns")); var errs = J.A(J.G(Insights, "errors"));
        int nTool = 0, nErr = 0; foreach (var t in tools) { nTool += (int)J.Num(t, "n", 0); nErr += (int)J.Num(t, "err", 0); }
        double lastTurn = turns.Length > 0 ? J.Num(turns[turns.Length - 1], "s", 0) : -1; int tw = (W - 3 * pad) / 4;
        Tile(g, new Rectangle(pad, y, tw, 96), "Tool calls", nTool.ToString(), "in the recent transcript", T.Text);
        Tile(g, new Rectangle(pad + (tw + pad), y, tw, 96), "Tool failures", nErr.ToString(), nTool > 0 ? (100.0 * nErr / nTool).ToString("0") + "% of calls" : "-", nErr == 0 ? T.Good : nErr * 10 > nTool ? T.Bad : T.Warn);
        Tile(g, new Rectangle(pad + 2 * (tw + pad), y, tw, 96), "Last turn took", lastTurn >= 0 ? T.Span(TimeSpan.FromSeconds(lastTurn)) : "-", turns.Length + " turns recorded", T.Info);
        Tile(g, new Rectangle(pad + 3 * (tw + pad), y, tw, 96), "Waiting in queue", s.Queued.ToString(), s.Status == "busy" ? "session is busy" : "session is " + s.Status, s.Queued > 0 ? T.Warn : T.Text);
        y += 112;

        // tool mix: dot plot (a line from zero to the count, a point at its end), failures flagged with a triangle
        int rows = Math.Max(1, tools.Length), th = 56 + rows * 26; var tr2 = new Rectangle(pad, y, W, th); Card(g, tr2);
        Txt(g, "Tool mix: calls, typical wait (median) and failures", T.Bold, tr2.X + 16, tr2.Y + 12, T.Muted);
        double mxn = 1; foreach (var t in tools) mxn = Math.Max(mxn, J.Num(t, "n", 0)); int ty = tr2.Y + 44, x0 = tr2.X + 130, full = tr2.Width - 460;
        foreach (var t in tools)
        {
            double n = J.Num(t, "n", 0); float x = x0 + (float)(full * n / mxn); int err = (int)J.Num(t, "err", 0);
            Txt(g, J.Str(t, "name"), T.Small, tr2.X + 16, ty, T.Text);
            using (var pen = new Pen(Color.FromArgb(90, T.Info), 2f)) g.DrawLine(pen, x0, ty + 9, x, ty + 9);
            Marker(g, 0, x, ty + 9, T.Info); if (err > 0) Marker(g, 3, x + 18, ty + 9, T.Bad);
            string lat = J.G(t, "p50") == null ? "" : "   median " + J.Num(t, "p50", 0).ToString("0.0") + " s, p95 " + J.Num(t, "p95", 0).ToString("0.0") + " s";
            Txt(g, n + (n == 1 ? " call" : " calls") + lat + (err > 0 ? "   " + err + " failed" : ""), T.Small, (int)x + (err > 0 ? 34 : 16), ty, err > 0 ? T.Bad : T.Muted);
            hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle(tr2.X, ty - 2, tr2.Width, 22), J.Str(t, "name") + ": " + n + " calls" + lat.Replace("   ", ", ") + ", " + err + " failed")); ty += 26;
        }
        if (tools.Length == 0) Txt(g, "no tool calls in the recent transcript", T.Small, tr2.X + 16, ty, T.Muted);
        y += th + 16;

        // tool-call timeline: one lane per tool, one point per call placed at its start; a stuck call is a ring that is still running
        var calls = J.A(J.G(Insights, "calls")); var lanes = tools.Select(t => J.Str(t, "name")).Take(8).ToList();
        if (calls.Length > 0)
        {
            int lh = 30, ch = 80 + lanes.Count * lh; var cr = new Rectangle(pad, y, W, ch); Card(g, cr); Txt(g, "What the session did and when (each point is a tool call; bigger = slower; red = failed; ring = still running)", T.Bold, cr.X + 16, cr.Y + 12, T.Muted);
            double t0c = double.MaxValue, t1c = 0; foreach (var c in calls) { t0c = Math.Min(t0c, J.Num(c, "t", 0)); t1c = Math.Max(t1c, J.Num(c, "t", 0)); } if (t1c - t0c < 60) t1c = t0c + 60;
            int sx0 = cr.X + 130, swv = cr.Width - 160; double pcap = 1; foreach (var c in calls) pcap = Math.Max(pcap, J.Num(c, "dur", 0)); pcap = Math.Min(pcap, 120);
            for (int li = 0; li < lanes.Count; li++) { int ly = cr.Y + 50 + li * lh; Txt(g, lanes[li], T.Small, cr.X + 16, ly + 2, T.Text); using (var pen = new Pen(Color.FromArgb(28, 255, 255, 255))) g.DrawLine(pen, sx0, ly + 10, sx0 + swv, ly + 10); }
            foreach (var c in calls)
            {
                int li = lanes.IndexOf(J.Str(c, "name")); if (li < 0) continue; float x = sx0 + (float)(swv * (J.Num(c, "t", 0) - t0c) / (t1c - t0c)); float yy = cr.Y + 50 + li * lh + 10;
                bool run = J.Bool(c, "running"), er2 = J.Bool(c, "err"); double d = J.Num(c, "dur", 0); float rad = 3 + (float)(7 * Math.Min(d, pcap) / pcap);
                var col = er2 ? T.Bad : run ? T.Warn : T.Info;
                using (var b = new SolidBrush(T.Surface)) g.FillEllipse(b, x - rad - 2, yy - rad - 2, 2 * rad + 4, 2 * rad + 4);
                if (run) using (var pen = new Pen(col, 2f)) g.DrawEllipse(pen, x - rad, yy - rad, 2 * rad, 2 * rad); else using (var b = new SolidBrush(col)) g.FillEllipse(b, x - rad, yy - rad, 2 * rad, 2 * rad);
                hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)(x - rad - 3), (int)(yy - rad - 3), (int)(2 * rad + 6), (int)(2 * rad + 6)), J.Str(c, "name") + " at " + FromUnix(J.Num(c, "t", 0)).ToString("h:mm:ss tt") + (run ? "  still running" : "  took " + d.ToString("0.0") + " s") + (er2 ? "  FAILED" : "")));
            }
            Txt(g, FromUnix(t0c).ToString("h:mm tt"), T.Small, sx0, cr.Bottom - 26, T.Muted); Txt(g, FromUnix(t1c).ToString("h:mm tt"), T.Small, sx0 + swv - 40, cr.Bottom - 26, T.Muted);
            y += ch + 16;
        }
        if (turns.Length >= 3)
        {
            var cr = new Rectangle(pad, y, W, 200); double mxs = 10; foreach (var t in turns) mxs = Math.Max(mxs, J.Num(t, "s", 0)); mxs = Nice(mxs);
            var xl = new string[5]; for (int k = 0; k < 5; k++) xl[k] = FromUnix(J.Num(turns[(turns.Length - 1) * k / 4], "t", 0)).ToString("h:mm tt");
            var plot = FrameX(g, cr, "How long each turn took (seconds)", mxs, v => v.ToString("0") + " s", xl); var pts = new List<PointF>();
            for (int i = 0; i < turns.Length; i++) { var p = new PointF(plot.X + plot.Width * (float)i / (turns.Length - 1), plot.Bottom - (float)(plot.Height * J.Num(turns[i], "s", 0) / mxs)); pts.Add(p); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)p.X - 7, plot.Y, 14, plot.Height + 4), FromUnix(J.Num(turns[i], "t", 0)).ToString("h:mm:ss tt") + ": " + J.Num(turns[i], "s", 0).ToString("0.0") + " s")); }
            Series(g, pts, T.Tool, 1, plot); y += 216;
        }

        int eh = 44 + Math.Max(1, errs.Length) * 20; var er = new Rectangle(pad, y, W, eh); Card(g, er); Txt(g, "Recent errors and retries", T.Bold, er.X + 16, er.Y + 12, T.Muted); int ey = er.Y + 38;
        foreach (var o in errs.Reverse()) { Txt(g, FromUnix(J.Num(o, "t", 0)).ToString("h:mm:ss tt"), T.Small, er.X + 16, ey, T.Muted); Txt(g, J.Str(o, "kind").Replace('_', ' '), T.Small, er.X + 120, ey, T.Bad); TxtR(g, J.Str(o, "text"), T.Small, new Rectangle(er.X + 230, ey, er.Width - 250, 18), T.Text, TextFormatFlags.EndEllipsis); ey += 20; }
        if (errs.Length == 0) Txt(g, "none in the recent transcript", T.Small, er.X + 16, ey, T.Good);
        return y + eh + 16;
    }

    int DrawNetwork(Graphics g, int pad, int W, int y)
    {
        var net = J.G(Acct, "net"); var sm = J.G(net, "summary"); var st = J.G(net, "status"); var api = J.G(sm, "Anthropic API"); var bas = J.G(sm, "Internet baseline");
        int tw = (W - 3 * pad) / 4; double tt = J.Num(J.G(api, "last"), "ttfb", -1), tc = J.Num(J.G(api, "last"), "tcp", -1), loss = J.Num(api, "loss", -1);
        Tile(g, new Rectangle(pad, y, tw, 96), "API first byte", tt >= 0 ? tt.ToString("0") + " ms" : "-", "p95 " + (J.G(api, "ttfb_p95") == null ? "-" : J.Num(api, "ttfb_p95", 0).ToString("0") + " ms") + ", last hour", tt < 0 ? T.Muted : tt > 2000 ? T.Bad : tt > 800 ? T.Warn : T.Good);
        Tile(g, new Rectangle(pad + (tw + pad), y, tw, 96), "API connect", tc >= 0 ? tc.ToString("0") + " ms" : "-", "internet baseline " + (J.G(bas, "last") == null || J.G(J.G(bas, "last"), "tcp") == null ? "-" : J.Num(J.G(bas, "last"), "tcp", 0).ToString("0") + " ms"), T.Info);
        Tile(g, new Rectangle(pad + 2 * (tw + pad), y, tw, 96), "Probe loss", loss >= 0 ? loss.ToString("0") + "%" : "-", "last 20 probes of the API", loss <= 0 ? T.Good : loss < 30 ? T.Warn : T.Bad);
        string ind = J.Str(st, "indicator"); Tile(g, new Rectangle(pad + 3 * (tw + pad), y, tw, 96), "Claude status page", st == null ? "-" : ind == "none" ? "OK" : ind, st == null ? "not reachable" : J.Str(st, "description"), st == null ? T.Muted : ind == "none" ? T.Good : T.Warn);
        y += 112;

        string[] eps = { "Anthropic API", "claude.ai", "Internet baseline", "Local daemon" }; Color[] cols = { T.Info, T.Peer, T.Muted, T.Good }; int[] shapes = { 0, 1, 2, 3 };
        DateTime now = DateTime.Now, t0 = now.AddMinutes(-10); double mxv = 100;
        foreach (var ep in eps) foreach (var p in J.A(J.G(J.G(sm, ep), "series"))) { var d = FromUnix(J.Num(p, "t", 0)); if (d < t0) t0 = d; mxv = Math.Max(mxv, Math.Max(J.Num(p, "ttfb", 0), J.Num(p, "tcp", 0))); }
        double lastT = 0; foreach (var ep in eps) foreach (var p in J.A(J.G(J.G(sm, ep), "series"))) lastT = Math.Max(lastT, J.Num(p, "t", 0));
        if (lastT > 0) now = FromUnix(lastT + 120);   // the axis ends where the data ends
        if ((now - t0).TotalHours > 3) t0 = now.AddHours(-3); mxv = Nice(mxv); double span = Math.Max(60, (now - t0).TotalSeconds);
        foreach (var field in new[] { "ttfb", "tcp" })
        {
            var cr = new Rectangle(pad, y, W, 240);
            var plot = Frame(g, cr, field == "ttfb" ? "Time to first byte (milliseconds, median per 2 minutes)" : "TCP connect time (milliseconds, median per 2 minutes)", mxv, v => v.ToString("0"), t0, now, 4);
            for (int k = 0; k < eps.Length; k++)
            {
                var pts = new List<PointF>();
                foreach (var p in J.A(J.G(J.G(sm, eps[k]), "series")))
                {
                    var d = FromUnix(J.Num(p, "t", 0)); if (d < t0) continue;
                    float x = plot.X + (float)(plot.Width * (d - t0).TotalSeconds / span);
                    if (J.G(p, field) != null) { var pt = new PointF(x, plot.Bottom - (float)(plot.Height * Math.Min(mxv, J.Num(p, field, 0)) / mxv)); pts.Add(pt); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)x - 5, (int)pt.Y - 8, 10, 16), eps[k] + "  " + d.ToString("h:mm tt") + ":  " + J.Num(p, field, 0).ToString("0") + " ms")); }
                    if (J.Num(p, "fail", 0) > 0) { Marker(g, 3, x, plot.Bottom - 8, T.Bad); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle((int)x - 6, plot.Bottom - 16, 12, 16), eps[k] + " failed " + J.Num(p, "fail", 0) + " probe(s) at " + d.ToString("h:mm tt"))); }
                }
                if (field == "ttfb" && eps[k] == "Internet baseline") continue;   // the baseline is a bare TCP probe: it has no first byte
                Series(g, pts, cols[k], shapes[k], plot);
            }
            var names = field == "ttfb" ? new[] { "Anthropic API", "claude.ai", "Local daemon" } : eps; var cl = field == "ttfb" ? new[] { T.Info, T.Peer, T.Good } : cols; var sh = field == "ttfb" ? new[] { 0, 1, 3 } : shapes;
            Legend(g, cr.X + 16, cr.Y + 36, names, cl, sh); Txt(g, "▲ red = failed probes", T.Small, cr.Right - 150, cr.Y + 38, T.Bad);
            y += 256;
        }

        // where the time goes: one stacked bar per endpoint (latest probe), 2 px gaps
        int rows = eps.Length; var pr = new Rectangle(pad, y, W, 70 + rows * 34); Card(g, pr); Txt(g, "Where the time goes (latest probe: DNS, connect, TLS, first byte)", T.Bold, pr.X + 16, pr.Y + 12, T.Muted);
        string[] ph = { "dns", "tcp", "tls", "ttfb" }; string[] pn = { "DNS", "Connect", "TLS", "First byte" }; Color[] pc = { T.Peer, T.Info, T.Warn, T.Good };
        int by = pr.Y + 44; double mxt = 100; foreach (var ep in eps) { var l = J.G(J.G(sm, ep), "last"); double tot = 0; foreach (var f in ph) tot += J.Num(l, f, 0); mxt = Math.Max(mxt, tot); }
        int bx0 = pr.X + 150, bw = pr.Width - 400;
        foreach (var ep in eps)
        {
            var l = J.G(J.G(sm, ep), "last"); Txt(g, ep, T.Small, pr.X + 16, by + 2, T.Text); int x = bx0; double tot = 0;
            if (l == null || !J.Bool(l, "ok")) Txt(g, l == null ? "no probe yet" : "✕ failed: " + J.Str(l, "err"), T.Small, bx0, by + 2, l == null ? T.Muted : T.Bad);
            else
            {
                for (int i = 0; i < 4; i++) { double v = J.Num(l, ph[i], 0); tot += v; int w = (int)(bw * v / mxt); if (v > 0 && w < 3) w = 3; if (w > 2) using (var b = new SolidBrush(pc[i])) g.FillRectangle(b, x, by, w - 2, 16); hot.Add(new KeyValuePair<Rectangle, string>(new Rectangle(x, by, Math.Max(w, 2), 16), ep + " " + pn[i] + ": " + v.ToString("0") + " ms")); x += w; }
                Txt(g, tot.ToString("0") + " ms", T.Small, x + 10, by + 1, T.Muted);
            }
            by += 34;
        }
        int lx = pr.X + 150; for (int i = 0; i < 4; i++) { using (var b = new SolidBrush(pc[i])) g.FillRectangle(b, lx, by + 4, 10, 10); Txt(g, pn[i], T.Small, lx + 14, by + 1, T.Text); lx += 40 + TextRenderer.MeasureText(pn[i], T.Small).Width; }
        y += 70 + rows * 34 + 16;

        var tr = new Rectangle(pad, y, W, 60 + rows * 24); Card(g, tr); Txt(g, "Last hour", T.Bold, tr.X + 16, tr.Y + 12, T.Muted);
        string[] hd = { "Connect p50", "Connect p95", "First byte p50", "First byte p95", "Loss" }; for (int i = 0; i < hd.Length; i++) Txt(g, hd[i], T.Small, tr.X + 190 + i * 130, tr.Y + 14, T.Muted);
        int ry = tr.Y + 40;
        foreach (var ep in eps) { var e = J.G(sm, ep); Txt(g, ep, T.Small, tr.X + 16, ry, T.Text); string[] k = { "tcp_p50", "tcp_p95", "ttfb_p50", "ttfb_p95", "loss" }; for (int i = 0; i < k.Length; i++) Txt(g, J.G(e, k[i]) == null ? "-" : J.Num(e, k[i], 0).ToString("0") + (i == 4 ? "%" : " ms"), T.Small, tr.X + 190 + i * 130, ry, T.Text); ry += 24; }
        return y + 60 + rows * 24 + 16;
    }

    int DrawIncidents(Graphics g, int pad, int W, int y)
    {
        var rows = J.A(J.G(Acct, "incidents")); int c = 0, w = 0, i0 = 0;
        foreach (var r in rows) { string sv = J.Str(r, "sev"); if (sv == "critical") c++; else if (sv == "warn") w++; else i0++; }
        Txt(g, "Incidents and notifications", T.Head, pad, y, T.Text);
        string chips = c + " critical   " + w + " warnings   " + i0 + " info (listed quietly)"; Txt(g, chips, T.Small, pad + W - TextRenderer.MeasureText(chips, T.Small).Width, y + 4, c > 0 ? T.Bad : w > 0 ? T.Warn : T.Muted);
        y += 34;
        if (rows.Length == 0) { var r0 = new Rectangle(pad, y, W, 70); Card(g, r0); Txt(g, "✓ Nothing strange so far. Only warnings and critical incidents are pushed; repeats are counted, not repeated.", T.Body, r0.X + 16, r0.Y + 24, T.Good); return y + 86; }
        foreach (var r in rows)
        {
            string sv = J.Str(r, "sev"); var col = sv == "critical" ? T.Bad : sv == "warn" ? T.Warn : T.Muted; string ic = sv == "critical" ? "✕" : sv == "warn" ? "▲" : "●";
            var rc = new Rectangle(pad, y, W, 68); Card(g, rc); using (var b = new SolidBrush(col)) g.FillRectangle(b, rc.X, rc.Y + 10, 4, rc.Height - 20);
            Txt(g, ic, T.Head, rc.X + 18, rc.Y + 20, col);
            TxtR(g, J.Str(r, "title"), T.Bold, new Rectangle(rc.X + 52, rc.Y + 10, rc.Width - 330, 20), T.Text, TextFormatFlags.EndEllipsis);
            TxtR(g, J.Str(r, "detail"), T.Small, new Rectangle(rc.X + 52, rc.Y + 34, rc.Width - 330, 28), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.WordBreak);
            string when = Ago(J.Num(r, "last_t", 0)); Txt(g, when, T.Small, rc.Right - 16 - TextRenderer.MeasureText(when, T.Small).Width, rc.Y + 12, T.Muted);
            int cnt = (int)J.Num(r, "count", 1); int bx = rc.Right - 16; double act = J.Num(r, "last_t", 0) - J.Num(r, "t", 0);
            if (act > 90) { string cs = "active " + T.Span(TimeSpan.FromSeconds(act)); bx -= TextRenderer.MeasureText(cs, T.Small).Width; Txt(g, cs, T.Small, bx, rc.Y + 40, T.Text); bx -= 14; }
            if (J.Bool(r, "notify")) { string pt = "✉ pushed"; bx -= TextRenderer.MeasureText(pt, T.Small).Width; Txt(g, pt, T.Small, bx, rc.Y + 40, T.Info); }
            hot.Add(new KeyValuePair<Rectangle, string>(rc, J.Str(r, "title") + "\n" + J.Str(r, "detail") + "\nfirst seen " + FromUnix(J.Num(r, "t", 0)).ToString("ddd h:mm tt") + ", still present at " + FromUnix(J.Num(r, "last_t", 0)).ToString("h:mm tt")));
            y += 78;
        }
        return y;
    }
}

// ---------------------------------------------------------------- the "Claude harness" tab: a control room, not a list.
// Panels of different shapes, each made for its data: GRANTS as dials, the LIVE FEED as a ticker, GEMINI conversations as cards with five dots,
// MCP SERVERS as timeline bars of their last restart, a REFUSED strip; the claude-manage commands are a colour-coded button grid under it.
// Everything it shows comes from `relay.py harness`; every click that changes something opens a terminal running claude-manage, where the human
// types the sudo password or the typed YES (the app never holds a password).
class HarnessView : Panel
{
    // Redesign: big summary tiles show only the headline of each area; "Details" opens the full list below, one area at a time,
    // so the text can be large. Every hit area is at least 38 px high.
    public Dictionary<string, object> Data;
    public Action<string> Act;                       // "terminal:<claude-manage args>" or "popup:<claude-manage args>"
    readonly List<KeyValuePair<Rectangle, string>> hits = new List<KeyValuePair<Rectangle, string>>();
    readonly List<KeyValuePair<Rectangle, string>> tips = new List<KeyValuePair<Rectangle, string>>();
    readonly ToolTip tip = new ToolTip { InitialDelay = 200, ReshowDelay = 100 };
    public Action<string> Detail; public string Active = ""; string lastTip = ""; Point hp = new Point(-1, -1);
    public HarnessView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        AutoScroll = true; BackColor = T.Bg; DoubleBuffered = true; AutoScrollMinSize = new Size(760, 760);
        MouseClick += (o, e) =>
        {
            var p = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
            for (int i = hits.Count - 1; i >= 0; i--)   // the last one drawn is on top
                if (hits[i].Key.Contains(p))
                {
                    var a = hits[i].Value;
                    if (a.StartsWith("toggle:")) { if (Detail != null) Detail(a.Substring(7)); return; }
                    if (Act != null) Act(a); return;
                }
            if (Detail != null) Detail("");   // a click on empty space closes the drawer
        };
        MouseMove += (o, e) =>
        {
            var p = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y); string t = ""; foreach (var h in tips) if (h.Key.Contains(p)) { t = h.Value; break; }
            Cursor = hits.Any(h => h.Key.Contains(p)) ? Cursors.Hand : Cursors.Default; if (t != lastTip) { lastTip = t; tip.SetToolTip(this, t); }
            if (p != hp) { var oldHot = hits.Any(h => h.Key.Contains(hp)); hp = p; Invalidate(); }
        };
        MouseLeave += (o, e) => { hp = new Point(-1, -1); Invalidate(); };
    }
    // The panel paints itself with an offset. Windows moves the old pixels when it scrolls, so the whole panel is repainted on every scroll message
    // (wheel, bar, drag): otherwise stale pixels of an earlier layout stay behind (a blank gap, rows below their box).
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x115 || m.Msg == 0x114 || m.Msg == 0x20A) Invalidate();   // WM_VSCROLL, WM_HSCROLL, WM_MOUSEWHEEL
    }
    protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }
    // TextRenderer (GDI) ignores the Graphics transform that moves the shapes: every text is offset by the scroll position here.
    void Txt(Graphics g, string t, Font f, Point p, Color c) { TextRenderer.DrawText(g, t, f, new Point(p.X + AutoScrollPosition.X, p.Y + AutoScrollPosition.Y), c); }
    void Txt(Graphics g, string t, Font f, Rectangle r, Color c) { r.Offset(AutoScrollPosition); TextRenderer.DrawText(g, t, f, r, c); }
    void Txt(Graphics g, string t, Font f, Rectangle r, Color c, TextFormatFlags fl) { r.Offset(AutoScrollPosition); TextRenderer.DrawText(g, t, f, r, c, fl); }
    void Txt(Graphics g, string t, Font f, Point p, Color c, TextFormatFlags fl) { TextRenderer.DrawText(g, t, f, new Point(p.X + AutoScrollPosition.X, p.Y + AutoScrollPosition.Y), c, fl); }
    static string Sid(string s) { return s.Substring(0, Math.Min(8, s.Length)); }
    /// <summary>One line of a strip: a bold heading in the accent colour, then a small muted detail, both clipped to the room left of the buttons.</summary>
    void StripText(Graphics g, Rectangle r, string head, string detail, Color accent, int reservedRight)
    {
        int room = r.Width - reservedRight - 24; if (room < 60) return;
        int hw = TextRenderer.MeasureText(head, T.Bold).Width + 14;
        Txt(g, head, T.Bold, new Rectangle(r.X + 20, r.Y + 8, Math.Min(hw, room), 42), accent, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (room - hw > 40) Txt(g, detail, T.Small, new Rectangle(r.X + 20 + hw, r.Y + 8, room - hw, 42), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
    void Pane(Graphics g, Rectangle r, Color accent)
    {
        using (var path = T.Round(r, 12)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
        using (var p = new Pen(accent, 4)) g.DrawLine(p, r.X + 16, r.Y + 2, r.X + 72, r.Y + 2);
    }
    void Button_(Graphics g, Rectangle r, string text, Color c, string action)
    {
        bool hot = r.Contains(hp);
        using (var path = T.Round(r, 8)) using (var b = new SolidBrush(hot ? T.Border : T.Surface3)) g.FillPath(b, path);
        if (hot) using (var path = T.Round(r, 8)) using (var pn = new Pen(c, 1.5f)) g.DrawPath(pn, path);
        Txt(g, text, T.Body, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        hits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    void Tile(Graphics g, Rectangle r, string key, string title, Color accent, string head, Color headCol, string sub)
    {
        bool isOpen = Active == key, hot = r.Contains(hp);
        using (var path = T.Round(r, 12)) using (var b = new SolidBrush(isOpen || hot ? T.Surface3 : T.Surface)) g.FillPath(b, path);
        if (isOpen) using (var path = T.Round(r, 12)) using (var pn = new Pen(accent, 2)) g.DrawPath(pn, path);
        using (var p = new Pen(accent, 4)) g.DrawLine(p, r.X + 18, r.Y + 2, r.X + 76, r.Y + 2);
        Txt(g, title, T.Small, new Point(r.X + 20, r.Y + 14), T.Muted);
        Txt(g, head, T.Lead, new Rectangle(r.X + 20, r.Y + 34, r.Width - 40, 50), headCol, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        Txt(g, sub, T.Body, new Rectangle(r.X + 20, r.Y + 86, r.Width - 200, 30), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        Txt(g, "Details  \u203A", T.Body, new Rectangle(r.Right - 180, r.Bottom - 44, 164, 32), T.Info, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        hits.Add(new KeyValuePair<Rectangle, string>(r, "toggle:" + key));
    }
    static double Now() { return (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }
    static string Ago(string ts) { var d = T.When(ts); return d.HasValue ? d.Value.ToString("h:mm tt") : ""; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
        hits.Clear(); tips.Clear();
        int W = Math.Max(740, ClientSize.Width - 40), pad = 20, half = (W - pad) / 2, tileH = 132;
        if (Data == null) { Txt(g, "Reading the harness\u2026", T.Lead, new Point(pad, pad), T.Muted); return; }
        int y = pad;
        var ttys = J.A(J.G(Data, "tty")); var feed = J.A(J.G(Data, "feed")).Reverse().ToArray();
        var gm = J.G(Data, "gemini"); var convs = J.A(J.G(gm, "conversations")); var lk = J.G(gm, "lock");
        var mcps = J.A(J.G(Data, "mcp")).Where(m => J.Num(m, "processes", 0) > 0).ToArray(); var rs = J.A(J.G(Data, "restarts"));
        int activeTty = ttys.Count(t => J.Num(t, "until", 0) - Now() > 0), expired = ttys.Length - activeTty;
        int unfinished = convs.Count(c => J.Str(c, "complete_at") == ""), changedN = mcps.Count(m => J.Bool(m, "changed_after_start"));
        // ---- the requests tile: grants an agent asked the human for; one click Grants (opens the sudo terminal) or Rejects
        var pendQ = J.A(J.G(J.G(Data, "requests"), "pending"));
        var tq = new Rectangle(pad, y, W, 118);
        string qHead = pendQ.Length > 0 ? pendQ.Length + (pendQ.Length == 1 ? " request waiting for you" : " requests waiting for you") : "nothing waiting", qSub = "an agent can ask you for a host, tty or code grant";
        if (pendQ.Length > 0) qSub = T.Kind(J.Str(pendQ[0], "kind")) + ":  " + J.Str(pendQ[0], "value") + (J.Str(pendQ[0], "reason") != "" ? "  \u00B7  " + J.Str(pendQ[0], "reason") : "");
        bool anyCode = pendQ.Any(x => J.Str(x, "class") == "code"); Color qCol = anyCode ? T.Bad : pendQ.Length > 0 ? T.Warn : T.Muted;
        if (anyCode) qHead = "\u26A0 CODE INJECTION waiting for you" + (pendQ.Length > 1 ? "  (+" + (pendQ.Length - 1) + ")" : "");
        var agw = J.G(Data, "autogrant"); bool agOn = agw != null && J.Num(agw, "until", 0) > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (agOn && pendQ.Length == 0) { qHead = "\u26A1 AUTO-GRANT ON until " + DateTimeOffset.FromUnixTimeSeconds((long)J.Num(agw, "until", 0)).LocalDateTime.ToString("HH:mm") + "  \u00B7  " + (int)J.Num(agw, "count", 0) + " granted"; qCol = T.Warn; qSub = "every request an agent pushes is approved at once and appears only in the Live Feed"; }
        Tile(g, tq, "requests", "REQUESTS", qCol, qHead, qCol, qSub);
        Button_(g, new Rectangle(tq.Right - 372 - 226, tq.Y + 16, 210, 42), agOn ? "Auto-grant off" : "Auto-grant 1 hour \U0001F512", agOn ? T.Bad : T.Warn, agOn ? "quiet:autogrant off" : "terminal:autogrant on");
        if (pendQ.Length > 0)
        {
            string rid = J.Str(pendQ[0], "id");
            Button_(g, new Rectangle(tq.Right - 372, tq.Y + 16, 170, 42), "Grant \U0001F512", T.Good, "terminal:grants decide");
            Button_(g, new Rectangle(tq.Right - 190, tq.Y + 16, 170, 42), "Reject", T.Bad, "quiet:grants decide " + rid + " rejected");
        }
        y += 118 + pad;
        // ---- the signed install: a sealed hook or qr-allows file changed (a deploy, a code grant, anyone). Show changes opens the diff against the sealed
        // version; Seal records the current files as intact (your password, in a terminal). A plain panel, not a Tile: it has no drawer.
        var inst = J.G(Data, "install");
        if (inst != null && J.Bool(inst, "signed"))
        {
            var drift = J.A(J.G(inst, "drift")); bool intact = drift.Length == 0; Color ic = intact ? T.Good : T.Bad;
            var ti = new Rectangle(pad, y, W, 100);
            Pane(g, ti, ic); Txt(g, "SIGNED INSTALL", T.Small, new Point(ti.X + 16, ti.Y + 14), T.Muted);
            Txt(g, intact ? "\u2713 the sealed hook and qr-allows files are intact" : "\u26A0 " + drift.Length + (drift.Length == 1 ? " sealed file changed" : " sealed files changed") + " since you sealed",
                T.Bold, new Point(ti.X + 16, ti.Y + 40), ic);
            Txt(g, intact ? "a change to them shows here" : string.Join("   \u00B7   ", drift.Select(x => Convert.ToString(x)).Take(3).ToArray()), T.Body,
                new Rectangle(ti.X + 16, ti.Y + 68, ti.Width - 420, 26), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (!intact)
            {
                Button_(g, new Rectangle(ti.Right - 372, ti.Y + 28, 170, 42), "Show changes", T.Info, "popup:signing verify");
                Button_(g, new Rectangle(ti.Right - 190, ti.Y + 28, 170, 42), "Seal \U0001F512", T.Warn, "terminal:signing seal");
            }
            y += 100 + pad;
        }
        // ---- tiles
        var tr1 = new Rectangle(pad, y, half, tileH); var tr2 = new Rectangle(pad + half + pad, y, half, tileH);
        string fhead = "no events yet", fsub = ""; Color fcol = T.Muted;
        if (feed.Length > 0)
        {
            var r0 = feed[0]; string res = J.Str(r0, "result"); fcol = res == "auto" ? T.Warn : res == "block" || res == "refused" ? T.Bad : res == "warn" || res == "error" ? T.Warn : res == "ok" ? T.Good : T.Muted;
            fhead = (res == "auto" ? "\u26A1 " : res == "block" || res == "refused" ? "\u26D4 " : res == "ok" ? "\u2713 " : "\u2139 ") + (J.Str(r0, "action") != "" ? J.Str(r0, "action") : J.Str(r0, "tool") != "" ? J.Str(r0, "tool") : J.Str(r0, "message"));
            fsub = J.Str(r0, "source") + "  \u00B7  " + Ago(J.Str(r0, "ts")) + "  \u00B7  " + feed.Length + " recent";
        }
        Tile(g, tr1, "feed", "LIVE FEED", T.Info, fhead, fcol, fsub);
        Tile(g, tr2, "mcp", "MCP SERVERS", T.Tool, changedN > 0 ? changedN + " need a restart" : mcps.Length + " running", changedN > 0 ? T.Warn : T.Good,
             changedN > 0 ? "source changed after start" : "all current");
        y += tileH + pad;
        var tr3 = new Rectangle(pad, y, half, tileH); var tr4 = new Rectangle(pad + half + pad, y, half, tileH);
        string ghead = lk != null ? "\u26D4 locked: asks you only" : convs.Length == 0 ? "no chats tracked" : unfinished > 0 ? unfinished + " unfinished" : "all complete";
        var firstOpen = convs.FirstOrDefault(c => J.Str(c, "complete_at") == "");
        Tile(g, tr3, "gemini", "GEMINI", T.Info, ghead, lk != null ? T.Bad : unfinished > 0 ? T.Warn : T.Good,
             firstOpen != null ? (J.Str(firstOpen, "title") != "" ? J.Str(firstOpen, "title") : "c_" + J.Str(firstOpen, "conversation")) + "  " + (int)J.Num(firstOpen, "answered", 0) + "/5" : convs.Length + " conversation(s)");
        if (lk != null) Button_(g, new Rectangle(tr3.Right - 160, tr3.Y + 14, 142, 40), "lift \U0001F512", T.Bad, "terminal:gemini lift c_" + J.Str(lk, "conversation"));
        // WORKFLOW: the same command as claude-manage start-workflow; four compact buttons in two rows inside the tile
        Pane(g, tr4, T.Tool); Txt(g, "WORKFLOW", T.Small, new Point(tr4.X + 16, tr4.Y + 16), T.Muted); Txt(g, "restart the daemons", T.Bold, new Point(tr4.X + 16, tr4.Y + 46), T.Tool);
        int bw = 104, bx0 = tr4.Right - 2 * (bw + 8) - 6;
        Button_(g, new Rectangle(bx0, tr4.Y + 12, bw, 34), "both", T.Tool, "popup:start-workflow all");
        Button_(g, new Rectangle(bx0 + bw + 8, tr4.Y + 12, bw, 34), "gcp", T.Tool, "popup:start-workflow gcp");
        Button_(g, new Rectangle(bx0, tr4.Y + 54, bw, 34), "web UI", T.Tool, "popup:start-workflow watch");
        Button_(g, new Rectangle(bx0 + bw + 8, tr4.Y + 54, bw, 34), "projects", T.Info, "popup:start-workflow projects");
        y += tileH + pad;
        var errs = J.A(J.G(Data, "errors")); if (errs.Length > 0) { Txt(g, "could not read: " + string.Join(", ", errs.Select(x => Convert.ToString(x)).ToArray()), T.Body, new Point(pad, y), T.Warn); y += 30; }
        var wantSize = new Size(760, y + pad); if (AutoScrollMinSize != wantSize) BeginInvoke((Action)(() => { AutoScrollMinSize = wantSize; Invalidate(); }));   // never resize the scroll area while painting
    }
}


/// <summary>Account picker: a button that opens a dark menu listing every stored account. Replaces the ComboBox, whose drop-down list did not open reliably while the window was repainting.</summary>
class AcctPicker : Button
{
    public readonly List<string> Items = new List<string>(); string sel;
    public string SelectedItem { get { return sel; } set { sel = value; Text = (value ?? "choose an account") + "  \u25BE"; } }
    public int SelectedIndex { set { SelectedItem = value >= 0 && value < Items.Count ? Items[value] : null; } }
    public AcctPicker()
    {
        FlatStyle = FlatStyle.Flat; FlatAppearance.BorderColor = T.Muted; BackColor = T.Surface2; ForeColor = T.Text; Font = T.Body; Width = 380; Height = 46; TextAlign = ContentAlignment.MiddleLeft; Cursor = Cursors.Hand;
        SelectedItem = null;
        Click += delegate
        {
            var m = new ContextMenuStrip { BackColor = T.Surface, ForeColor = T.Text, ShowImageMargin = false, Font = T.Body, Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()) };
            foreach (var n in Items.ToList()) { var nn = n; var it = new ToolStripMenuItem(n) { Checked = n == sel, ForeColor = T.Text, Padding = new Padding(8, 10, 8, 10) }; it.Click += delegate { SelectedItem = nn; }; m.Items.Add(it); }
            if (Items.Count == 0) m.Items.Add(new ToolStripMenuItem("no stored accounts yet") { Enabled = false });
            m.Show(this, new Point(0, Height));
        };
    }
}

class DarkMenuColors : ProfessionalColorTable
{
    public override Color MenuItemSelected { get { return T.Surface3; } }
    public override Color MenuItemBorder { get { return T.Surface3; } }
    public override Color MenuBorder { get { return T.Surface3; } }
    public override Color ToolStripDropDownBackground { get { return T.Surface; } }
    public override Color ImageMarginGradientBegin { get { return T.Surface; } }
    public override Color ImageMarginGradientMiddle { get { return T.Surface; } }
    public override Color ImageMarginGradientEnd { get { return T.Surface; } }
    public override Color SeparatorDark { get { return T.Surface3; } }
    public override Color SeparatorLight { get { return T.Surface3; } }
}
/// <summary>Details drawer: slides in from the right of the Harness tab and shows the full list behind a tile. It scrolls itself: shapes and text are both
/// offset by the same value (TextRenderer ignores a Graphics transform), so nothing can drift apart.</summary>
class Drawer : Panel
{
    public Dictionary<string, object> Data; public string Key = ""; public Action<string> Act; public Action Close;
    readonly List<KeyValuePair<Rectangle, string>> hits = new List<KeyValuePair<Rectangle, string>>(), tips = new List<KeyValuePair<Rectangle, string>>();
    readonly ToolTip tip = new ToolTip { InitialDelay = 200, ReshowDelay = 100 };
    int scroll, contentH; string lastTip = ""; Point hp = new Point(-1, -1); const int Pad = 20;
    // the Requests drawer has two tabs under its title: Activities (what the agents asked) and Management (what you granted, with Revert)
    int HeadH { get { return Key == "requests" ? 116 : 64; } }
    string sub = "activities"; readonly List<KeyValuePair<Rectangle, string>> fixedHits = new List<KeyValuePair<Rectangle, string>>();
    string openReason = "";   // the request card that is expanded in place
    public bool CollapseReason() { if (openReason == "") return false; openReason = ""; Invalidate(); return true; }
    void Pill(Graphics g, Rectangle r, string text, bool open, Color c, string action)
    {
        var rs = S(r); bool hot = rs.Contains(hp);
        using (var path = T.Round(rs, 16)) { using (var b = new SolidBrush(hot ? T.Border : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(c, hot ? 2f : 1.2f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, text, T.Small, new Rectangle(rs.X + 12, rs.Y, rs.Width - 38, rs.Height), hot ? T.Text : c, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        float cx = rs.Right - 20, cy = rs.Y + rs.Height / 2f, d = 4f;
        using (var pn = new Pen(hot ? T.Text : c, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawLines(pn, open ? new[] { new PointF(cx - d, cy + d / 2), new PointF(cx, cy - d / 2), new PointF(cx + d, cy + d / 2) } : new[] { new PointF(cx - d, cy - d / 2), new PointF(cx, cy + d / 2), new PointF(cx + d, cy - d / 2) });
        hits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    void Tile(Graphics g, Rectangle r, string label, string value, Color c)
    {
        var rs = S(r);
        using (var path = T.Round(rs, 8)) using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path);
        using (var pn = new Pen(c, 3)) g.DrawLine(pn, rs.X + 1, rs.Y + 12, rs.X + 1, rs.Bottom - 12);
        TextRenderer.DrawText(g, label, T.Small, new Rectangle(rs.X + 12, rs.Y + 6, rs.Width - 18, 20), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, value, T.Body, new Rectangle(rs.X + 12, rs.Y + 28, rs.Width - 18, 26), T.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
    public Drawer()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = T.Surface2; DoubleBuffered = true; Visible = false;
    }
    public void Open(string key) { Key = key; scroll = 0; sub = "activities"; Invalidate(); }
    static double Now() { return (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }
    static string Sid(string s) { return s.Substring(0, Math.Min(8, s.Length)); }
    static string Ago(string ts) { var d = T.When(ts); return d.HasValue ? d.Value.ToString("h:mm tt") : ""; }
    void Txt(Graphics g, string t, Font f, Rectangle r, Color c, TextFormatFlags fl) { r.Offset(0, -scroll); TextRenderer.DrawText(g, t, f, r, c, fl | TextFormatFlags.NoPrefix); }
    void Txt(Graphics g, string t, Font f, Point p, Color c) { TextRenderer.DrawText(g, t, f, new Point(p.X, p.Y - scroll), c, TextFormatFlags.NoPrefix); }
    Rectangle S(Rectangle r) { r.Offset(0, -scroll); return r; }
    void Btn(Graphics g, Rectangle r, string text, Color c, string action)
    {
        var rs = S(r); bool hot = rs.Contains(hp);
        using (var path = T.Round(rs, 8)) { using (var b = new SolidBrush(hot ? T.Border : T.Surface3)) g.FillPath(b, path); if (hot) using (var pn = new Pen(c, 1.5f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, text, T.Body, rs, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        hits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    protected override void OnMouseWheel(MouseEventArgs e) { SetScroll(scroll - Math.Sign(e.Delta) * 90); }
    void SetScroll(int v) { int max = Math.Max(0, contentH - (Height - HeadH)); v = Math.Max(0, Math.Min(max, v)); if (v != scroll) { scroll = v; Invalidate(); } }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); hp = e.Location; var c = new Point(e.X, e.Y + scroll); bool inBody = e.Y >= HeadH;
        bool hand = new Rectangle(Width - 56, 10, 44, 44).Contains(e.Location) || fixedHits.Any(h => h.Key.Contains(e.Location)) || (inBody && hits.Any(h => h.Key.Contains(c)));
        Cursor = hand ? Cursors.Hand : Cursors.Default; string t = ""; if (inBody) foreach (var h in tips) if (h.Key.Contains(c)) { t = h.Value; break; }
        if (t != lastTip) { lastTip = t; tip.SetToolTip(this, t); } Invalidate();
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hp = new Point(-1, -1); Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (new Rectangle(Width - 56, 10, 44, 44).Contains(e.Location)) { if (Close != null) Close(); return; }
        foreach (var fh in fixedHits) if (fh.Key.Contains(e.Location)) { if (fh.Value.StartsWith("sub:")) { sub = fh.Value.Substring(4); scroll = 0; Invalidate(); } return; }
        if (e.Y < HeadH) return; var c = new Point(e.X, e.Y + scroll);
        for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(c))
        {
            string a = hits[i].Value;
            if (a.StartsWith("expand:")) { string id = a.Substring(7); openReason = openReason == id ? "" : id; Invalidate(); return; }
            if (Act != null) Act(a); return;
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Surface2); hits.Clear(); tips.Clear(); fixedHits.Clear();
        int W = Width - Pad * 2, y = HeadH + Pad, x = Pad;   // content coordinates start under the header
        string title = Key == "workers" ? "CLAUDE COMMUNICATION" : Key == "requests" ? "REQUESTS" : Key == "grants" ? "GRANTS" : Key == "feed" ? "LIVE FEED" : Key == "gemini" ? "GEMINI" : Key == "mcp" ? "MCP SERVERS" : "";
        Color acc = Key == "workers" ? T.Peer : Key == "requests" ? T.Warn : Key == "grants" ? T.Peer : Key == "feed" ? T.Info : Key == "gemini" ? T.Info : T.Tool;
        g.SetClip(new Rectangle(0, HeadH, Width, Height - HeadH));
        if (Data != null)
        {
            var ttys = J.A(J.G(Data, "tty")); var feed = J.A(J.G(Data, "feed")).Reverse().ToArray();
            var gm = J.G(Data, "gemini"); var convs = J.A(J.G(gm, "conversations")); var lk = J.G(gm, "lock");
            var mcps = J.A(J.G(Data, "mcp")).Where(m => J.Num(m, "processes", 0) > 0).ToArray(); var rs = J.A(J.G(Data, "restarts"));
            if (Key == "requests" && sub == "management")
            {
                // Management: everything granted, each with a Revert that undoes it exactly and marks it rejected
                object al = Data.ContainsKey("applied") ? Data["applied"] : null; var all = J.A(al);
                Txt(g, "Everything you granted. Revert undoes a grant exactly and marks it rejected. It asks for your password in a terminal; a code change also asks for the hash of its patch.", T.Body, new Rectangle(x, y, W, 52), T.Muted, TextFormatFlags.WordBreak); y += 60;
                if (al == null) { Txt(g, "The harness has no 'applied' command yet: apply the CODE grant 'Revert grants and approve session messages' first.", T.Body, new Rectangle(x, y, W, 52), T.Warn, TextFormatFlags.WordBreak); y += 56; }
                string[] gk = { "code", "access", "rejected" }, gt = { "CODE CHANGES", "ACCESS GRANTED", "REVERTED" };
                for (int gi = 0; al != null && gi < 3; gi++)
                {
                    string gcls = gk[gi];
                    var its = all.Where(i0 => gcls == "rejected" ? J.Str(i0, "status") == "rejected" : J.Str(i0, "status") != "rejected" && (J.Str(i0, "class") == "code") == (gcls == "code")).ToArray();
                    Txt(g, gt[gi] + " (" + its.Length + ")", T.Small, new Point(x, y), gi == 0 ? T.Bad : gi == 1 ? T.Good : T.Muted); y += 34;
                    if (its.Length == 0) { Txt(g, "none", T.Body, new Point(x, y), T.Muted); y += 34; }
                    foreach (var it in its)
                    {
                        string ikey = J.Str(it, "key"), why = J.Str(it, "why"), ititle = J.Str(it, "title"), ikind = J.Str(it, "kind"); bool rev = J.G(it, "revertible") is bool && (bool)J.G(it, "revertible"), done = J.Str(it, "status") == "rejected";
                        double sn = J.Num(it, "since", 0); var sw = sn > 0 ? T.When(DateTimeOffset.FromUnixTimeSeconds((long)sn).UtcDateTime.ToString("o")) : null;
                        string sinceS = sw.HasValue ? sw.Value.ToString("d MMM, h:mm tt") : "", ises = J.Str(it, "session");
                        int bw = 190, wh = (!rev && !done && why != "") ? TextRenderer.MeasureText(g, why, T.Small, new Size(W - 32, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height : 0;
                        var mr = new Rectangle(x, y, W, 94 + (wh > 0 ? wh + 10 : 0));
                        using (var path = T.Round(S(mr), 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                        Color mc = done ? T.Muted : gcls == "code" ? T.Bad : T.Good;
                        using (var pn = new Pen(mc, 3)) g.DrawLine(pn, mr.X + 10, mr.Y + 2 - scroll, mr.Right - 10, mr.Y + 2 - scroll);
                        Txt(g, ((gcls == "code" ? "⚠ CODE  ·  " : "ACCESS  ·  ") + T.Kind(ikind)).ToUpper(), T.Small, new Rectangle(mr.X + 16, mr.Y + 10, mr.Width - 32 - bw, 24), mc, TextFormatFlags.EndEllipsis);
                        Txt(g, ititle, T.Bold, new Rectangle(mr.X + 16, mr.Y + 34, mr.Width - 32 - bw - 16, 30), done ? T.Muted : T.Text, TextFormatFlags.EndEllipsis);
                        Txt(g, (sinceS != "" ? "since " + sinceS + "  ·  " : "") + (ises != "" ? "asked by " + Sid(ises) + "  ·  " : "") + ikey, T.Small, new Rectangle(mr.X + 16, mr.Y + 64, mr.Width - 32, 24), T.Muted, TextFormatFlags.EndEllipsis);
                        tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(mr.X + 16, mr.Y + 34, mr.Width - 32 - bw - 16, 30), ititle));
                        if (done) Txt(g, "✕ rejected", T.Body, new Rectangle(mr.Right - 16 - bw, mr.Y + 22, bw, 42), T.Bad, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                        else if (rev)
                        {
                            Btn(g, new Rectangle(mr.Right - 16 - bw, mr.Y + 22, bw, 42), "Revert \U0001F512", T.Bad, "terminal:applied revert " + ikey);
                            tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(mr.Right - 16 - bw, mr.Y + 22, bw, 42), "Opens a terminal: your sudo password" + (gcls == "code" ? ", then the hash of the patch" : "") + ". The grant is undone and counts as rejected."));
                        }
                        else
                        {
                            Txt(g, "cannot be undone", T.Body, new Rectangle(mr.Right - 16 - bw, mr.Y + 22, bw, 42), T.Warn, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                            if (wh > 0) Txt(g, why, T.Small, new Rectangle(mr.X + 16, mr.Y + 92, W - 32, wh + 4), T.Warn, TextFormatFlags.WordBreak);
                        }
                        y += mr.Height + 12;
                    }
                    y += 10;
                }
            }
            else if (Key == "requests")
            {
                var rq = J.G(Data, "requests"); var pend = J.A(J.G(rq, "pending")); var rec = J.A(J.G(rq, "recent"));
                foreach (var r in pend)
                {
                    string rid = J.Str(r, "id"), kd = J.Str(r, "kind"); bool open = openReason == rid;
                    bool codeReq = J.Str(r, "class") == "code";
                    string rsn = J.Str(r, "reason") != "" ? J.Str(r, "reason") : "(no reason given)";
                    if (codeReq) rsn = rsn + "     \u26A0 SIDE EFFECTS: " + J.Str(r, "side_effects") + "     FILES: " + string.Join(", ", J.A(J.G(r, "files")).Select(f0 => Convert.ToString(f0)).ToArray()) + "  (+" + (int)J.Num(r, "added", 0) + " -" + (int)J.Num(r, "removed", 0) + ")";
                    bool canExp = open || TextRenderer.MeasureText(g, rsn, T.Body, new Size(100000, 30), TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width > W - 32 - 150;
                    var asked = T.When(DateTimeOffset.FromUnixTimeSeconds((long)J.Num(r, "ts", 0)).UtcDateTime.ToString("o"));
                    string dateS = asked.HasValue ? asked.Value.ToString("ddd d MMM yyyy, h:mm:ss tt") : "?", ageS = "?";
                    if (asked.HasValue) { var ag = DateTime.Now - asked.Value; ageS = ag.TotalMinutes < 1 ? "just now" : ag.TotalMinutes < 60 ? (int)ag.TotalMinutes + " min ago" : (int)ag.TotalHours + " h " + ag.Minutes + " min ago"; }
                    int words = rsn.Split(new[] { ' ', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length, tw = W - 32, tileW = (tw - 20) / 3;
                    int boxTextH = open ? TextRenderer.MeasureText(g, rsn, T.Body, new Size(tw - 36, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height : 0;
                    int ch = open ? 96 + 130 + 14 + 28 + boxTextH + 28 + 8 + 42 + 18 : 168;
                    var cr = new Rectangle(x, y, W, ch);
                    using (var path = T.Round(S(cr), 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                    using (var pn = new Pen(codeReq ? T.Bad : T.Warn, codeReq ? 5 : 3)) g.DrawLine(pn, cr.X + 10, cr.Y + 2 - scroll, cr.Right - 10, cr.Y + 2 - scroll);
                    if (codeReq) using (var path = T.Round(S(cr), 10)) using (var pn = new Pen(T.Bad, 2)) g.DrawPath(pn, path);
                    bool irrel = kd == "host" && J.Str(r, "relevance") == "irrelevant";
                    Txt(g, ((codeReq ? "\u26A0 CODE  \u00B7  " : "ACCESS  \u00B7  ") + T.Kind(kd) + (kd == "host" ? (irrel ? " (irrelevant)" : " (relevant)") : "")).ToUpper(), T.Small, new Rectangle(cr.X + 16, cr.Y + 10, cr.Width - 32, 24), irrel ? T.Muted : T.KindColor(kd), TextFormatFlags.EndEllipsis);
                    Txt(g, J.Str(r, "value"), T.Bold, new Rectangle(cr.X + 16, cr.Y + 34, cr.Width - 32, 30), T.Text, TextFormatFlags.EndEllipsis);
                    Txt(g, "asked " + (asked.HasValue ? asked.Value.ToString("h:mm tt") : "") + (kd == "tty" ? "  \u00B7  " + J.Num(r, "hours", 2) + " h" : ""), T.Small, new Rectangle(cr.X + 16, cr.Y + 64, cr.Width - 32, 24), T.Muted, TextFormatFlags.EndEllipsis);
                    int by;
                    if (!open)
                    {
                        Txt(g, rsn, T.Body, new Rectangle(cr.X + 16, cr.Y + 88, cr.Width - 32 - (canExp ? 150 : 0), 30), T.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                        if (canExp) Pill(g, new Rectangle(cr.Right - 16 - 134, cr.Y + 84, 134, 32), "Read all", false, T.Warn, "expand:" + rid);
                        by = cr.Y + 118;
                    }
                    else
                    {
                        Pill(g, new Rectangle(cr.Right - 16 - 134, cr.Y + 58, 134, 32), "Show less", true, T.Warn, "expand:" + rid);
                        string by0 = J.Str(r, "by"), dur = kd == "host" ? "until you remove it" : J.Num(r, "hours", 2) + " h";
                        var tl = new[] { new[] { "ASKED", dateS }, new[] { "WAITING", ageS }, new[] { "REQUESTED BY", by0 != "" ? by0.Substring(0, Math.Min(8, by0.Length)) : "unknown" }, new[] { "LASTS", dur }, new[] { "REQUEST ID", rid }, new[] { "REASON", words + " words, " + rsn.Length + " chars" } };
                        for (int k = 0; k < tl.Length; k++) Tile(g, new Rectangle(cr.X + 16 + (k % 3) * (tileW + 10), cr.Y + 96 + (k / 3) * 66, tileW, 56), tl[k][0], tl[k][1], k < 3 ? T.Info : T.Peer);
                        int ry = cr.Y + 96 + 130 + 14;
                        Txt(g, codeReq ? "REASON AND SIDE EFFECTS IN FULL" : "REASON IN FULL", T.Small, new Rectangle(cr.X + 16, ry, tw, 24), codeReq ? T.Bad : T.Warn, TextFormatFlags.NoPrefix); ry += 28;
                        var bx = new Rectangle(cr.X + 16, ry, tw, boxTextH + 28);
                        using (var path = T.Round(S(bx), 8)) { using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(T.Border)) g.DrawPath(pn, path); }
                        Txt(g, rsn, T.Body, new Rectangle(bx.X + 18, bx.Y + 14, tw - 36, boxTextH + 4), T.Text, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                        by = cr.Bottom - 18 - 42;
                    }
                    if (irrel)   // the agent judged this source irrelevant: agreeing discards it; disagreeing allows it (sudo) and the agent must then extract it
                    {
                        Btn(g, new Rectangle(cr.X + 16, by, 200, 42), "Agree: irrelevant", T.Good, "quiet:grants decide " + rid + " granted");
                        Btn(g, new Rectangle(cr.X + 230, by, 250, 42), "It is relevant \U0001F512", T.Warn, "terminal:grants decide " + rid + " rejected");
                    }
                    else
                    {
                        Btn(g, new Rectangle(cr.X + 16, by, 190, 42), "Grant \U0001F512", T.Good, "terminal:grants decide");
                        Btn(g, new Rectangle(cr.X + 220, by, 150, 42), "Reject", T.Bad, "quiet:grants decide " + rid + " rejected");
                    }
                    y += ch + 14;
                }
                if (pend.Length == 0) { Txt(g, "Nothing is waiting for you.", T.Body, new Point(x, y + 8), T.Muted); y += 54; }
                if (rec.Length > 0)
                {
                    Txt(g, "DECIDED", T.Small, new Point(x, y), T.Muted); y += 34;
                    foreach (var r in rec)
                    {
                        string st = J.Str(r, "status"); Color c = st == "granted" ? T.Good : st == "rejected" ? T.Bad : T.Muted;
                        Txt(g, (st == "granted" ? "\u2713 " : st == "rejected" ? "\u2715 " : "\u2026 ") + st, T.Body, new Rectangle(x, y, 150, 30), c, TextFormatFlags.VerticalCenter);
                        Txt(g, T.Kind(J.Str(r, "kind")) + "  \u00B7  " + J.Str(r, "value"), T.Body, new Rectangle(x + 150, y, W - 150, 30), T.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter); y += 36;
                    }
                }
            }
            else if (Key == "workers")
            {
                // Worker permissions: a Workflow project's Creator asks with allow_worker for ONE permission (one tool class) of one Worker session;
                // only the human grants it (sudo, in a terminal) or revokes it. The requests come from the grant queue (kind worker_permission), the granted ones from claude-manage workers list.
                // Claude communication: the messages Claude sessions send each other. Every session starts on auto-accept; an unticked session has each message held here.
                Txt(g, "Messages one Claude session sends to another. Every session starts on auto-accept. Untick a session and each message it sends waits here for you: Accept delivers it, Reject drops it.", T.Body, new Rectangle(x, y, W, 52), T.Muted, TextFormatFlags.WordBreak); y += 60;
                var pendM = J.A(J.G(J.G(Data, "requests"), "pending")).Where(r => J.Str(r, "kind") == "message").ToArray();
                Txt(g, "MESSAGES WAITING FOR YOU (" + pendM.Length + ")", T.Small, new Point(x, y), T.Warn); y += 34;
                foreach (var r in pendM)
                {
                    string mid = J.Str(r, "id"), mtx = J.Str(r, "message") != "" ? J.Str(r, "message") : J.Str(r, "reason"), mroute = J.Str(r, "route");
                    bool mdeliver = J.Str(r, "deliver") != "";
                    var masked = T.When(DateTimeOffset.FromUnixTimeSeconds((long)J.Num(r, "ts", 0)).UtcDateTime.ToString("o"));
                    int mtw = W - 32, mth = Math.Min(160, TextRenderer.MeasureText(g, mtx, T.Body, new Size(mtw, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height);
                    var mcr = new Rectangle(x, y, W, 98 + mth + 16 + 42 + 18);
                    using (var path = T.Round(S(mcr), 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                    using (var pn = new Pen(T.Peer, 3)) g.DrawLine(pn, mcr.X + 10, mcr.Y + 2 - scroll, mcr.Right - 10, mcr.Y + 2 - scroll);
                    Txt(g, ("MESSAGE  ·  " + mroute).ToUpper(), T.Small, new Rectangle(mcr.X + 16, mcr.Y + 12, mcr.Width - 32, 24), T.Peer, TextFormatFlags.EndEllipsis);
                    Txt(g, J.Str(r, "sender") + "  →  " + J.Str(r, "to"), T.Bold, new Rectangle(mcr.X + 16, mcr.Y + 38, mcr.Width - 32, 30), T.Text, TextFormatFlags.EndEllipsis);
                    Txt(g, "asked " + (masked.HasValue ? masked.Value.ToString("h:mm tt") : "?") + "  ·  request " + mid + "  ·  " + (mdeliver ? "Accept: Claude Relay delivers it" : "Accept: the sender repeats the call once"), T.Small, new Rectangle(mcr.X + 16, mcr.Y + 70, mcr.Width - 32, 24), T.Muted, TextFormatFlags.EndEllipsis);
                    Txt(g, mtx, T.Body, new Rectangle(mcr.X + 16, mcr.Y + 98, mtw, mth + 4), T.Text, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
                    int mby = mcr.Bottom - 18 - 42;
                    Btn(g, new Rectangle(mcr.X + 16, mby, 190, 42), "Accept \U0001F512", T.Good, "terminal:grants decide");
                    Btn(g, new Rectangle(mcr.X + 220, mby, 150, 42), "Reject", T.Bad, "quiet:grants decide " + mid + " rejected");
                    tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(mcr.X + 16, mby, 190, 42), "Opens a grant session in a terminal: your sudo password, then g for this request"));
                    y += mcr.Height + 14;
                }
                if (pendM.Length == 0) { Txt(g, "No message is waiting.", T.Body, new Point(x, y + 4), T.Muted); y += 46; }
                y += 10;
                object agl = Data.ContainsKey("messages") ? Data["messages"] : null; var agr = J.A(agl);
                Txt(g, "AGENTS  ·  tick = auto-accept (" + agr.Count(a1 => !(J.G(a1, "held") is bool && (bool)J.G(a1, "held"))) + " of " + agr.Length + ")", T.Small, new Point(x, y), T.Peer); y += 34;
                if (agl == null) { Txt(g, "The harness has no 'messages' command yet: apply the CODE grant 'Revert grants and approve session messages' first.", T.Body, new Rectangle(x, y, W, 52), T.Warn, TextFormatFlags.WordBreak); y += 56; }
                foreach (var ag in agr)
                {
                    string asid = J.Str(ag, "session"), anm = J.Str(ag, "name"); bool aheld = J.G(ag, "held") is bool && (bool)J.G(ag, "held"), alive = !(J.G(ag, "live") is bool) || (bool)J.G(ag, "live");
                    var ar = new Rectangle(x, y, W, 58); var ars = S(ar); bool ahot = ars.Contains(hp);
                    using (var path = T.Round(ars, 8)) using (var b = new SolidBrush(ahot ? T.Surface3 : T.Surface)) g.FillPath(b, path);
                    var cbx = new Rectangle(ars.X + 16, ars.Y + 17, 24, 24);
                    using (var path = T.Round(cbx, 5)) { using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(aheld ? T.Warn : T.Good, 2)) g.DrawPath(pn, path); }
                    if (!aheld) using (var pn = new Pen(T.Good, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(pn, new[] { new PointF(cbx.X + 5, cbx.Y + 12), new PointF(cbx.X + 10, cbx.Y + 17), new PointF(cbx.X + 19, cbx.Y + 7) });
                    Txt(g, (anm != "" ? anm : "session") + "  ·  " + Sid(asid) + (alive ? "" : "  ·  not running"), T.Body, new Rectangle(ar.X + 56, ar.Y, ar.Width - 340, ar.Height), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    Txt(g, aheld ? "HELD: each message waits for you" : "auto-accept", T.Small, new Rectangle(ar.Right - 280, ar.Y, 264, ar.Height), aheld ? T.Warn : T.Good, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    hits.Add(new KeyValuePair<Rectangle, string>(ar, "terminal:messages " + (aheld ? "auto " : "hold ") + asid));
                    tips.Add(new KeyValuePair<Rectangle, string>(ar, aheld ? "Click to auto-accept this session's messages again (asks your sudo password in a terminal)" : "Click to hold this session's messages for your approval (asks your sudo password in a terminal)"));
                    y += 66;
                }
                if (agl != null && agr.Length == 0) { Txt(g, "No Claude session is running.", T.Body, new Point(x, y + 4), T.Muted); y += 46; }
                y += 16;
                Txt(g, "WORKER PERMISSIONS", T.Small, new Point(x, y), T.Peer); y += 34;
                Txt(g, "A Workflow project's Creator asks for one permission (one tool class) of one Worker session. Only you grant or revoke it; the Creator cannot.", T.Body, new Rectangle(x, y, W, 52), T.Muted, TextFormatFlags.WordBreak); y += 60;
                var pendW = J.A(J.G(J.G(Data, "requests"), "pending")).Where(r => J.Str(r, "kind") == "worker_permission").ToArray();
                Txt(g, "WAITING FOR YOU (" + pendW.Length + ")", T.Small, new Point(x, y), T.Warn); y += 34;
                foreach (var r in pendW)
                {
                    string rid = J.Str(r, "id"), rsn = J.Str(r, "reason") != "" ? J.Str(r, "reason") : "(no reason given)", cls = J.Str(r, "permission"), ses = J.Str(r, "session");
                    var asked = T.When(DateTimeOffset.FromUnixTimeSeconds((long)J.Num(r, "ts", 0)).UtcDateTime.ToString("o"));
                    int tw = W - 32, rh = TextRenderer.MeasureText(g, rsn, T.Body, new Size(tw, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    var cr = new Rectangle(x, y, W, 16 + 26 + 32 + 26 + rh + 16 + 42 + 18);
                    using (var path = T.Round(S(cr), 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                    using (var pn = new Pen(T.Peer, 3)) g.DrawLine(pn, cr.X + 10, cr.Y + 2 - scroll, cr.Right - 10, cr.Y + 2 - scroll);
                    Txt(g, ("WORKER PERMISSION  ·  " + cls + " tools").ToUpper(), T.Small, new Rectangle(cr.X + 16, cr.Y + 12, cr.Width - 32, 24), T.Peer, TextFormatFlags.EndEllipsis);
                    Txt(g, J.Str(r, "alias") + "  ·  session " + Sid(ses), T.Bold, new Rectangle(cr.X + 16, cr.Y + 38, cr.Width - 32, 30), T.Text, TextFormatFlags.EndEllipsis);
                    Txt(g, "asked " + (asked.HasValue ? asked.Value.ToString("h:mm tt") : "?") + "  ·  request " + rid + "  ·  lasts until you revoke it", T.Small, new Rectangle(cr.X + 16, cr.Y + 70, cr.Width - 32, 24), T.Muted, TextFormatFlags.EndEllipsis);
                    Txt(g, rsn, T.Body, new Rectangle(cr.X + 16, cr.Y + 98, tw, rh + 4), T.Text, TextFormatFlags.WordBreak);
                    int by = cr.Bottom - 18 - 42;
                    Btn(g, new Rectangle(cr.X + 16, by, 190, 42), "Grant \U0001F512", T.Good, "terminal:grants decide");
                    Btn(g, new Rectangle(cr.X + 220, by, 150, 42), "Reject", T.Bad, "quiet:grants decide " + rid + " rejected");
                    tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(cr.X + 16, by, 190, 42), "Opens a grant session in a terminal: your sudo password, then g for this request"));
                    y += cr.Height + 14;
                }
                if (pendW.Length == 0) { Txt(g, "Nothing is waiting for you.", T.Body, new Point(x, y + 4), T.Muted); y += 46; }
                y += 10;
                object wl = Data.ContainsKey("workers") ? Data["workers"] : null;
                var granted = J.A(wl);
                Txt(g, "GRANTED (" + granted.Length + ")", T.Small, new Point(x, y), T.Good); y += 34;
                if (wl == null) { Txt(g, "The harness has no 'workers' command yet: apply the CODE grant 'Worker permissions' first.", T.Body, new Rectangle(x, y, W, 52), T.Warn, TextFormatFlags.WordBreak); y += 56; }
                foreach (var p in granted)
                {
                    string proj = J.Str(p, "project"), ses = J.Str(p, "session"), cls = J.Str(p, "class"), al = J.Str(p, "alias") != "" ? J.Str(p, "alias") : Sid(proj);
                    bool trusted = J.G(p, "trusted") is bool && (bool)J.G(p, "trusted");
                    var rr = new Rectangle(x, y, W, 58);
                    using (var path = T.Round(S(rr), 8)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                    Txt(g, al + "  ·  session " + Sid(ses) + "  ·  " + cls + (trusted ? "" : "  ·  UNTRUSTED (not root-owned): ignored"), T.Body, new Rectangle(rr.X + 16, rr.Y, rr.Width - 200, rr.Height), trusted ? T.Text : T.Bad, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    Txt(g, "since " + J.Str(p, "granted_at"), T.Small, new Rectangle(rr.Right - 360, rr.Y, 160, rr.Height), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                    Btn(g, new Rectangle(rr.Right - 16 - 160, rr.Y + 8, 160, 42), "Revoke \U0001F512", T.Bad, "terminal:workers revoke " + proj + "/" + ses + "/" + cls);
                    y += rr.Height + 10;
                }
                if (wl != null && granted.Length == 0) { Txt(g, "No Worker holds a permission.", T.Body, new Point(x, y + 4), T.Muted); y += 46; }
            }
            else if (Key == "grants")
            {
                // label each grant type so they cannot be mistaken for one another. Both types always have a heading, even when none exists.
                Txt(g, "TERMINAL TYPING  \u00B7  agents may type into one session", T.Small, new Point(x, y), T.Tool); y += 28;
                if (ttys.Length == 0) { Txt(g, "none granted", T.Body, new Point(x, y), T.Muted); y += 34; }
                foreach (var t in ttys)
                {
                    double left = J.Num(t, "until", 0) - Now(); string sid = J.Str(t, "session"); var dial = new Rectangle(x, y + 4, 58, 58);
                    using (var p = new Pen(T.Surface3, 7)) g.DrawArc(p, S(dial), 0, 360);
                    if (left > 0) using (var p = new Pen(left < 1800 ? T.Warn : T.Good, 7)) g.DrawArc(p, S(dial), -90, (float)(360 * Math.Min(1, left / (2 * 3600))));
                    Txt(g, "tty", T.Small, dial, T.Tool, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    Txt(g, Sid(sid), T.Bold, new Point(x + 76, y + 6), T.Text);
                    Txt(g, left > 0 ? T.Span(TimeSpan.FromSeconds(left)) + " left" : "expired", T.Body, new Point(x + 76, y + 34), left > 0 ? T.Good : T.Bad);
                    Btn(g, new Rectangle(x + W - 150, y + 12, 150, 42), left > 0 ? "revoke \U0001F512" : "grant \U0001F512", left > 0 ? T.Bad : T.Good, "terminal:tty " + (left > 0 ? "revoke " : "grant ") + sid);
                    tips.Add(new KeyValuePair<Rectangle, string>(dial, "TERMINAL TYPING: agents may type into session " + sid + (left > 0 ? " for " + T.Span(TimeSpan.FromSeconds(left)) : " (expired)")));
                    y += 78;
                }
            }
            else if (Key == "feed")
            {
                Btn(g, new Rectangle(x, y, 150, 40), "full feed", T.Info, "popup:logs feed 80"); y += 56;
                foreach (var r in feed.Take(20))
                {
                    string res = J.Str(r, "result"); Color c = res == "auto" ? T.Warn : res == "block" || res == "refused" ? T.Bad : res == "warn" || res == "error" ? T.Warn : res == "ok" ? T.Good : T.Muted;
                    string icon = res == "auto" ? "\u26A1 AUTO" : res == "block" || res == "refused" ? "⛔" : res == "warn" || res == "error" ? "⚠" : res == "ok" ? "✓" : "ℹ";
                    Txt(g, icon + " " + J.Str(r, "source"), T.Body, new Rectangle(x, y, W - 120, 28), c, TextFormatFlags.EndEllipsis);
                    Txt(g, Ago(J.Str(r, "ts")), T.Small, new Rectangle(x + W - 110, y, 110, 28), T.Muted, TextFormatFlags.Right);
                    Txt(g, (J.Str(r, "tool") != "" ? J.Str(r, "tool") + ": " : J.Str(r, "action") != "" ? J.Str(r, "action") + " " : "") + J.Str(r, "message"), T.Body, new Rectangle(x, y + 28, W, 30), T.Text, TextFormatFlags.EndEllipsis);
                    tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(0, y, Width, 60), J.Str(r, "ts") + "  " + J.Str(r, "source") + "\n" + J.Str(r, "message")));
                    using (var p = new Pen(T.Surface3)) g.DrawLine(p, x, y + 62 - scroll, x + W, y + 62 - scroll);
                    y += 68;
                }
                if (feed.Length == 0) { Txt(g, "No hook decision or claude-manage run yet.", T.Body, new Point(x, y + 8), T.Muted); y += 50; }
            }
            else if (Key == "gemini")
            {
                if (lk != null)
                {
                    var lr = new Rectangle(x, y, W, 92);
                    using (var path = T.Round(S(lr), 8)) using (var b = new SolidBrush(Color.FromArgb(60, T.Bad))) g.FillPath(b, path);
                    Txt(g, "⛔ session " + Sid(J.Str(lk, "session")) + " may only ask you about c_" + J.Str(lk, "conversation"), T.Body, new Rectangle(lr.X + 14, lr.Y + 8, lr.Width - 28, 36), T.Bad, TextFormatFlags.EndEllipsis);
                    Btn(g, new Rectangle(lr.X + 14, lr.Y + 46, 150, 38), "lift \U0001F512", T.Bad, "terminal:gemini lift c_" + J.Str(lk, "conversation")); y += 108;
                }
                foreach (var c in convs)
                {
                    var cr = new Rectangle(x, y, W, 112); bool done = J.Str(c, "complete_at") != ""; int n = (int)J.Num(c, "answered", 0);
                    using (var path = T.Round(S(cr), 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
                    using (var pn = new Pen(done ? T.Good : T.Warn, 3)) g.DrawLine(pn, cr.X + 10, cr.Y + 2 - scroll, cr.Right - 10, cr.Y + 2 - scroll);
                    Txt(g, J.Str(c, "title") != "" ? J.Str(c, "title") : "c_" + J.Str(c, "conversation"), T.Bold, new Rectangle(cr.X + 14, cr.Y + 10, cr.Width - 28, 30), T.Text, TextFormatFlags.EndEllipsis);
                    for (int k = 0; k < 5; k++) using (var b = new SolidBrush(k < n ? (done ? T.Good : T.Warn) : T.Surface3)) g.FillEllipse(b, cr.X + 16 + k * 26, cr.Y + 58 - scroll, 18, 18);
                    Txt(g, n + "/5 " + (done ? "complete" : "unfinished"), T.Body, new Point(cr.X + 156, cr.Y + 52), done ? T.Good : T.Warn);
                    if (!done) Btn(g, new Rectangle(cr.Right - 112, cr.Y + 52, 98, 40), "lift \U0001F512", T.Bad, "terminal:gemini lift c_" + J.Str(c, "conversation"));
                    var qs = J.A(J.G(c, "questions")); tips.Add(new KeyValuePair<Rectangle, string>(cr, "c_" + J.Str(c, "conversation") + "\n" + string.Join("\n", qs.Select(q => "• " + Convert.ToString(q)).ToArray())));
                    y += 126;
                }
                if (convs.Length == 0) { Txt(g, "No Gemini conversation is tracked.", T.Body, new Point(x, y + 8), T.Muted); y += 50; }
            }
            else if (Key == "mcp")
            {
                Txt(g, "bar = last restart: menu · pick · reconnect · back · prompt", T.Small, new Rectangle(x, y, W, 28), T.Muted, TextFormatFlags.EndEllipsis); y += 40;
                var last = new Dictionary<string, object>(); foreach (var r in rs) if (J.Str(r, "event") == "server") last[J.Str(r, "server")] = r;
                var segCol = new[] { T.Info, T.Peer, T.Tool, T.Good, T.Muted, T.Warn }; var segKeys = new[] { "menu_open", "pick_server", "pick_reconnect", "new_process", "list_back", "prompt" };
                foreach (var m in mcps)
                {
                    string nm = J.Str(m, "server"); bool changed = J.Bool(m, "changed_after_start");
                    Txt(g, nm, T.Body, new Rectangle(x, y, W - 150, 30), changed ? T.Warn : T.Text, TextFormatFlags.EndEllipsis);
                    Txt(g, changed ? "⚠ changed" : T.Span(TimeSpan.FromSeconds(J.Num(m, "age_s", 0))), T.Small, new Rectangle(x + W - 150, y, 150, 30), changed ? T.Warn : T.Muted, TextFormatFlags.Right);
                    var bar = new Rectangle(x, y + 36, W, 12); using (var b = new SolidBrush(T.Surface3)) g.FillRectangle(b, S(bar));
                    object lr2; if (last.TryGetValue(nm, out lr2))
                    {
                        double total = segKeys.Sum(k => J.Num(lr2, k, 0)); float bx = bar.X;
                        for (int k = 0; k < segKeys.Length; k++) { float w = (float)(bar.Width * J.Num(lr2, segKeys[k], 0) / Math.Max(10, total)); using (var b = new SolidBrush(segCol[k])) g.FillRectangle(b, bx, bar.Y - scroll, Math.Max(0, w - 1), bar.Height); bx += w; }
                        tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(0, y, Width, 56), nm + " last restart " + J.Str(lr2, "ts") + ": " + string.Join(", ", segKeys.Select(k => k + " " + J.Num(lr2, k, 0) + " s").ToArray())));
                    }
                    if (changed) tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(0, y, Width, 56), nm + ": its source files changed after it started; restart it (claude-manage mcp restart)"));
                    y += 62;
                }
            }
        }
        contentH = y + Pad; g.ResetClip();
        // fixed header on top, slim scrollbar
        using (var b = new SolidBrush(T.Surface2)) g.FillRectangle(b, 0, 0, Width, HeadH);
        using (var p = new Pen(acc, 4)) g.DrawLine(p, Pad, 3, Pad + 60, 3);
        TextRenderer.DrawText(g, title, T.Lead, new Rectangle(Pad, 8, Width - 90, 50), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (Key == "requests")   // the two tabs, fixed under the title
        {
            int pendN = Data == null ? 0 : J.A(J.G(J.G(Data, "requests"), "pending")).Length;
            int appN = Data == null ? 0 : J.A(J.G(Data, "applied")).Count(a0 => J.Str(a0, "status") != "rejected");
            string[] tid = { "activities", "management" }, tlb = { "Activities (" + pendN + ")", "Management (" + appN + ")" };
            int tx = Pad;
            for (int tk = 0; tk < 2; tk++)
            {
                int tw0 = TextRenderer.MeasureText(tlb[tk], T.Bold).Width + 36; var tr = new Rectangle(tx, 70, tw0, 36); bool sel = sub == tid[tk], tover = tr.Contains(hp);
                using (var path = T.Round(tr, 8)) using (var b = new SolidBrush(sel ? T.Surface3 : tover ? T.Border : T.Surface)) g.FillPath(b, path);
                if (sel) using (var pn = new Pen(acc, 3)) g.DrawLine(pn, tr.X + 10, tr.Bottom - 2, tr.Right - 10, tr.Bottom - 2);
                TextRenderer.DrawText(g, tlb[tk], T.Bold, tr, sel ? T.Text : T.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                fixedHits.Add(new KeyValuePair<Rectangle, string>(tr, "sub:" + tid[tk])); tx += tw0 + 10;
            }
        }
        var xr = new Rectangle(Width - 56, 10, 44, 44); bool xh = xr.Contains(hp);
        if (Close != null)   // a drawer closes; the same panel shown as a whole tab (Worker permissions) has nothing to close
        {
            if (xh) using (var path = T.Round(xr, 8)) using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path);
            TextRenderer.DrawText(g, "✕", T.Body, xr, xh ? T.Text : T.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        using (var p = new Pen(T.Surface3)) g.DrawLine(p, 0, HeadH - 1, Width, HeadH - 1);
        int view = Height - HeadH; if (contentH > view)
        {
            int th = Math.Max(40, view * view / contentH), ty = HeadH + (int)((long)(view - th) * scroll / Math.Max(1, contentH - view));
            using (var path = T.Round(new Rectangle(Width - 9, ty, 5, th), 2)) using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path);
        }
        using (var p = new Pen(T.Surface3, 2)) g.DrawLine(p, 0, 0, 0, Height);   // the edge that meets the main view
        if (scroll > Math.Max(0, contentH - view)) SetScroll(scroll);
    }
}

/// <summary>One input of a claude-manage command, read from its argument spec ("SESSION_ID [HOURS]", "FILE...|--all", "[--force]", "TERMINAL SERVER... --then TEXT").</summary>
class ArgField
{
    public string Label = "", Hint = "", FlagName = "", Key = "", Default = ""; public bool Optional, Multi, Flag, Session; public string[] Choices; public Control Ctl;
    public static List<ArgField> Parse(string spec)
    {
        var res = new List<ArgField>(); var toks = Regex.Matches(spec ?? "", @"\[[^\]]+\]|\S+").Cast<Match>().Select(m => m.Value).ToList();
        for (int i = 0; i < toks.Count; i++)
        {
            string t = toks[i]; bool opt = t.StartsWith("["); string inner = opt ? t.Substring(1, t.Length - 2) : t; var f = new ArgField { Optional = opt };
            if (inner.StartsWith("--") && !inner.Contains("|"))
            {
                var sp = inner.Split(' ');
                if (sp.Length > 1) { f.FlagName = sp[0]; f.Label = sp[0] + " " + sp[1].ToLower(); f.Optional = true; }                    // [--source NAME]
                else if (!opt && i + 1 < toks.Count && !toks[i + 1].StartsWith("[") && !toks[i + 1].StartsWith("--")) { f.FlagName = inner; f.Label = inner + " " + toks[i + 1].ToLower(); f.Optional = true; i++; }   // --then TEXT
                else { f.Flag = true; f.FlagName = inner; f.Label = inner; f.Optional = true; }                                          // [--all]
            }
            else if (inner.Contains("|"))
            {
                var parts = inner.Split('|');
                if (parts.All(p => Regex.IsMatch(p, @"^[a-z\-]+$"))) { f.Choices = parts; f.Label = "choose"; }
                else { f.Label = parts[0].Replace("...", "").Replace("_", " ").ToLower(); f.Multi = parts[0].EndsWith("..."); f.Hint = "or " + string.Join(" / ", parts.Skip(1)); }
            }
            else
            {
                var kv = Regex.Match(inner, @"^(\w+)=N$");
                if (kv.Success) { f.Key = kv.Groups[1].Value; f.Label = f.Key + " number"; }
                else { f.Multi = inner.EndsWith("..."); f.Label = inner.Replace("...", "").Replace("_", " ").ToLower(); f.Session = inner == "SESSION_ID" || inner == "TERMINAL"; if (inner == "HOURS") f.Default = "2"; if (f.Multi) f.Hint = "several allowed, separated by spaces"; }
            }
            res.Add(f);
        }
        return res;
    }
    /// <summary>The words this field adds to the command (none when empty), or null when a required field is empty.</summary>
    public string[] Words()
    {
        string v = Ctl is CheckBox ? ((CheckBox)Ctl).Checked ? "1" : "" : Ctl is ComboBox ? ((ComboBox)Ctl).Text.Trim() : ((TextBox)Ctl).Text.Trim();
        if (Session && v.Contains(" ")) v = v.Substring(0, v.IndexOf(' '));   // "id  name" from the list: the id
        if (v == "") return Optional ? new string[0] : null;
        if (Flag) return new[] { FlagName };
        if (Key != "") return new[] { Key + "=" + v };
        if (FlagName != "") return new[] { FlagName, v };
        return Multi ? v.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries) : new[] { v };
    }
}

class PopRow { public string Title, Args, Help; public bool Sudo; public Action Run; }
/// <summary>Sub-command pop-up: one shared, never-activating window for every main command. It is NOT a ContextMenuStrip, which grabs the mouse and
/// ignored hovering another main command; here the owner swaps the content at once, and the window fades in and out.</summary>
class HoverPop : Form
{
    public List<PopRow> Rows = new List<PopRow>(); public string Head = ""; public Color Accent = T.Info;
    int hot = -1, off = 0; const int RowH = 70, HeadH = 62, Pad = 12;
    readonly System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer { Interval = 15 }; double target;
    public HoverPop()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = T.Surface; DoubleBuffered = true; TopMost = true; Opacity = 0;
        fade.Tick += delegate { double d = target - Opacity; if (Math.Abs(d) < 0.06) { Opacity = target; fade.Stop(); if (target <= 0 && Visible) Hide(); } else Opacity += d > 0 ? 0.14 : -0.2; };
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80; return cp; } }   // no activation, tool window (no taskbar button)
    public void FadeTo(double o) { target = o; fade.Start(); }
    public void Pulse() { Opacity = 0.55; FadeTo(1); }
    public int MaxHeight = 700;
    public void Fit(int width)
    {
        int h = HeadH + Rows.Count * RowH + Pad * 2; Height = Math.Min(h, MaxHeight); Width = width; off = 0; hot = -1;
        using (var p = T.Round(new Rectangle(0, 0, Width, Height), 14)) Region = new Region(p); Invalidate();
    }
    int RowAt(Point p) { int i = (p.Y - HeadH - Pad + off) / RowH; return p.Y >= HeadH && i >= 0 && i < Rows.Count ? i : -1; }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int i = RowAt(e.Location); if (i != hot) { hot = i; Cursor = i >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { int max = Math.Max(0, HeadH + Rows.Count * RowH + Pad * 2 - Height); off = Math.Max(0, Math.Min(max, off - Math.Sign(e.Delta) * RowH)); Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e) { int i = RowAt(e.Location); if (i >= 0 && Rows[i].Run != null) { var run = Rows[i].Run; Hide(); Opacity = 0; run(); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Surface);
        // rows first (scrolled), then the header on top so it stays put
        for (int i = 0; i < Rows.Count; i++)
        {
            var r = new Rectangle(Pad, HeadH + Pad + i * RowH - off, Width - Pad * 2, RowH - 6); if (r.Bottom < HeadH || r.Y > Height) continue;
            var row = Rows[i];
            if (i == hot) { using (var p = T.Round(r, 10)) { using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, p); using (var pn = new Pen(row.Sudo ? T.Warn : Accent, 1.5f)) g.DrawPath(pn, p); } }
            var tc = row.Sudo ? T.Warn : T.Text;
            int tw = TextRenderer.MeasureText(row.Title, T.Bold).Width;
            TextRenderer.DrawText(g, row.Title, T.Bold, new Point(r.X + 14, r.Y + 6), tc);
            if (row.Args != "") TextRenderer.DrawText(g, row.Args, T.Mono, new Rectangle(r.X + 24 + tw, r.Y + 9, r.Width - tw - 80, 26), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, row.Help, T.Small, new Rectangle(r.X + 14, r.Y + 34, r.Width - 28, 26), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (row.Sudo) TextRenderer.DrawText(g, "\U0001F512", T.Body, new Rectangle(r.Right - 44, r.Y + 6, 34, 28), T.Warn, TextFormatFlags.Right);
        }
        using (var b = new SolidBrush(T.Surface)) g.FillRectangle(b, 0, 0, Width, HeadH);
        using (var p = new Pen(Accent, 4)) g.DrawLine(p, Pad + 4, 2, Pad + 64, 2);
        TextRenderer.DrawText(g, Head, T.Body, new Rectangle(Pad + 6, 12, Width - Pad * 2, 44), Accent, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
        using (var p = new Pen(T.Surface3)) g.DrawLine(p, Pad, HeadH - 2, Width - Pad, HeadH - 2);
        using (var path = T.Round(new Rectangle(0, 0, Width - 1, Height - 1), 14)) using (var pn = new Pen(T.Surface3, 2)) g.DrawPath(pn, path);
    }
}
class MainForm : Form
{
    // two main tabs: "Claude monitoring" holds the six tabs above unchanged; "Claude harness" is the control room
    Panel headBar, mainBar, pHarness, pCode; RichTextBox rtCode; Label mCode, codeInfo, codeToggle; bool busyCode, splitSet; SplitContainer codeSplit; ListBox codeList; object[] codeDocs = new object[0]; List<int[]> codeMap = new List<int[]>(); HarnessView hv; FlowLayoutPanel cmdGrid; Label mMon, mHar; string mainTab = "monitor"; bool busyHarness, gridBuilt;
    List<Label> tabs = new List<Label>(); string curTab = "Chat"; bool needDecision, seenInit; NotifyIcon ni; HashSet<int> toasted = new HashSet<int>(); double lastViewed; Panel pChat, pStatsHost, decisionPanel; ComboBox combo; Label status;
    FlowLayoutPanel acctBar; AcctPicker acctPick; Label acctAge; string askedSync = ""; double askedSyncAt; string offeredFor = "";
    FlowLayoutPanel cards; TextBox input; Label info, cloudMsg; CheckBox showAll, autoSwitch; Button syncBtn; bool suppress; int scrollTries; string lastState = ""; StatsView stats; Label decText; Button b1, b2;
    List<Sess> sessions = new List<Sess>(); Sess cur; string sig = ""; bool pendingFast, busyScreen; Dictionary<string, object> qCache = new Dictionary<string, object>(); System.Windows.Forms.Timer tScr;
    class Sent { public string Text; public DateTime At; public string State = "Sent"; public string Err = ""; }
    List<Sent> sent = new List<Sent>();
    List<string> screens = new List<string>(); List<string[]> side = new List<string[]>(); bool mcpMode, autoMcpDone; object mcpData; CheckBox btwCard;
    System.Windows.Forms.Timer tFast, tSlow; bool busyFast, busyAcct;

    public MainForm()
    {
        Text = "Claude Relay"; BackColor = T.Bg; ForeColor = T.Text; Font = T.Body; T.DarkTitle(this); Size = new Size(1240, 820); MinimumSize = new Size(1040, 600); StartPosition = FormStartPosition.CenterScreen;
        var head = new Panel { Dock = DockStyle.Top, Height = 66, BackColor = T.Surface2 }; headBar = head;
        int tl = 10; foreach (var nm in new[] { "Chat", "Usage", "Tokens", "Session", "Network", "Incidents" }) { var lb = Tab(nm, tl); lb.Tag = nm; var n2 = nm; lb.Click += delegate { ShowTab(n2); }; tabs.Add(lb); tl += lb.Width + 2; }
        ni = new NotifyIcon { Icon = SystemIcons.Warning, Visible = true, Text = "Claude Relay" }; ni.BalloonTipClicked += delegate { Activate(); if (balloonIsRequest) { balloonIsRequest = false; ShowMain("harness"); OpenDrawer("requests"); } else ShowTab("Incidents"); };
        FormClosed += delegate { ni.Visible = false; ni.Dispose(); };
        combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 34, Width = 360, FlatStyle = FlatStyle.Flat, BackColor = T.Surface, ForeColor = T.Text, Anchor = AnchorStyles.Top | AnchorStyles.Right, Top = 14 };
        combo.MouseWheel += (o, e) => { if (!combo.DroppedDown) ((HandledMouseEventArgs)e).Handled = true; };
        combo.DrawItem += DrawSess; combo.SelectedIndexChanged += delegate { PickSession(); };
        status = new Label { AutoSize = true, ForeColor = T.Muted, Font = T.Small, Anchor = AnchorStyles.Top | AnchorStyles.Right, Top = 22, Text = "" };
        head.Controls.AddRange(tabs.ToArray()); head.Controls.AddRange(new Control[] { combo, status });
        head.Resize += delegate { combo.Left = head.Width - combo.Width - 14; PlaceStatus(); };
        Controls.Add(head);

        // chat page
        pChat = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg, Padding = new Padding(12) };
        info = new Label { Dock = DockStyle.Top, Height = 28, ForeColor = T.Muted, Font = T.Small, Text = "" };
        showAll = new CheckBox { Text = "show items already on screen", ForeColor = T.Muted, Font = T.Small, AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right };
        cards = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = T.Bg };
        cards.Resize += delegate { RefitCards(); };
        cards.MouseEnter += delegate { cards.Focus(); };
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 190, BackColor = T.Bg };
        input = new TextBox { Multiline = true, Dock = DockStyle.Top, Height = 104, BackColor = T.Inset, ForeColor = T.Text, BorderStyle = BorderStyle.FixedSingle, Font = T.Body, ScrollBars = ScrollBars.Vertical };
        input.KeyDown += InputKey;
        // Details hidden by default: the everyday keys show; "More keys" opens the rest, so the buttons can be big.
        var keys = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 8, 0, 0), WrapContents = false };
        var keys2 = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 4, 0, 0), WrapContents = true, Visible = false };
        keys.Controls.Add(Btn("Send \u23CE", delegate { SendNow(); }, T.Info));
        foreach (var c in new[] { "/mcp", "/login", "/context", "/clear" }) { var cc = c; keys.Controls.Add(Btn(cc, delegate { Fire(cc, true); }, T.Tool)); }
        keys.Controls.Add(Btn("/btw", delegate { input.Text = "/btw "; input.Focus(); input.SelectionStart = input.Text.Length; }, T.Tool));
        var moreBtn = Btn("More keys \u25BE", null, T.Muted); moreBtn.Click += delegate { keys2.Visible = !keys2.Visible; moreBtn.Text = keys2.Visible ? "Fewer keys \u25B4" : "More keys \u25BE"; bottom.Height = keys2.Visible ? 330 : 190; };
        keys.Controls.Add(moreBtn);
        btwCard = new CheckBox { Text = "/btw as side card (fork)", Checked = true, ForeColor = T.Muted, Font = T.Small, AutoSize = true, Margin = new Padding(0, 10, 14, 0) }; keys2.Controls.Add(btwCard);
        keys2.Controls.Add(Btn("MCP servers", delegate { ToggleMcp(); }, T.Peer));
        foreach (var k in new[] { "Esc", "\u2191", "\u2193", "\u2190", "\u2192", "Tab", "Enter" }) { var kk = k; keys2.Controls.Add(Btn(kk, delegate { Key(kk); }, T.Muted)); }
        bottom.Controls.Add(keys2);
        bottom.Controls.Add(keys); bottom.Controls.Add(input);
        bottom.Controls.SetChildIndex(keys2, 0); bottom.Controls.SetChildIndex(keys, 1); bottom.Controls.SetChildIndex(input, 2);
        cloudMsg = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = T.Muted, Font = T.Small, Visible = false, Text = "This session runs in the cloud.\nChat is in the claude-in-gcp Web UI; its numbers are on the Statistics tab." };
        pChat.Controls.Add(cards); pChat.Controls.Add(cloudMsg); pChat.Controls.Add(bottom); pChat.Controls.Add(info);
        info.Controls.Add(showAll); showAll.Left = 640; info.Resize += delegate { showAll.Left = info.Width - showAll.Width - 4; };
        Controls.Add(pChat);

        // statistics page
        pStatsHost = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg };
        decisionPanel = new Panel { Dock = DockStyle.Top, Height = 0, BackColor = T.Surface, Visible = false };
        decText = new Label { Left = 16, Top = 10, Width = 700, Height = 44, ForeColor = T.Text, Font = T.Body };
        b1 = Btn("", null, T.Warn); b1.Left = 16; b1.Top = 56; b1.Width = 330; b2 = Btn("", null, T.Info); b2.Left = 356; b2.Top = 56; b2.Width = 330;
        decisionPanel.Controls.AddRange(new Control[] { decText, b1, b2 });
        autoSwitch = new CheckBox { Text = "background process swaps accounts automatically at 97%", Checked = true, ForeColor = T.Muted, Font = T.Small, AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(16, 4, 0, 6), BackColor = T.Bg };
        stats = new StatsView { Dock = DockStyle.Fill };
        autoSwitch.CheckedChanged += delegate { if (!suppress) Send("set_auto " + (autoSwitch.Checked ? "on" : "off"), "Asked the background process to turn automatic swapping " + (autoSwitch.Checked ? "on" : "off") + "."); };
        syncBtn = Btn("Sync usage of all accounts", delegate { Send("resync all", "Sync started: every stored account\u2019s 5-hour and weekly numbers are being read again."); }, T.Info); syncBtn.Dock = DockStyle.Bottom; syncBtn.Height = 30; syncBtn.Visible = false;
        // Account bar: sync now, add or remove accounts by hand. The automated browser sign-in opens only after the person allows it here.
        acctBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 72, BackColor = T.Surface, Padding = new Padding(14, 8, 14, 0), WrapContents = false, Visible = false };
        acctPick = new AcctPicker { Margin = new Padding(0, 0, 8, 0) };
        acctBar.Controls.Add(Btn("\u27F3 Sync all", delegate { Send("resync all", "Sync started: every stored account is read again now (one at a time, never a burst)."); }, T.Info));
        acctBar.Controls.Add(acctPick);
        acctBar.Controls.Add(Btn("Use this account", delegate { UseOne(); }, T.Good));
        var moreAcct = Btn("More \u25BE", null, T.Muted);   // details hidden: the rarely used account actions live in one menu
        moreAcct.Click += delegate
        {
            var m = new ContextMenuStrip { BackColor = T.Surface, ForeColor = T.Text, ShowImageMargin = false, Font = T.Body, Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()) };
            Action<string, Color, Action> add = (t, c, act) => { var it = new ToolStripMenuItem(t) { ForeColor = c, Padding = new Padding(8, 10, 8, 10) }; it.Click += delegate { act(); }; m.Items.Add(it); };
            add("Sync this account", T.Text, SyncOne); add("+ Add account\u2026", T.Good, AddAccount); add("Remove\u2026", T.Bad, RemoveAccount);
            m.Show(moreAcct, new Point(0, moreAcct.Height));
        };
        acctBar.Controls.Add(moreAcct);
        acctAge = new Label { AutoSize = true, Font = T.Small, ForeColor = T.Muted, Margin = new Padding(10, 9, 0, 0) };
        acctBar.Controls.Add(acctAge);
        pStatsHost.Controls.Add(stats); pStatsHost.Controls.Add(syncBtn); pStatsHost.Controls.Add(autoSwitch); pStatsHost.Controls.Add(acctBar); pStatsHost.Controls.Add(decisionPanel);
        Controls.Add(pStatsHost);
        Controls.SetChildIndex(head, Controls.Count - 1);   // docked Top controls must be laid out before the Fill pages
        // the harness page and the main tab row
        pHarness = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg, Visible = false };
        hv = new HarnessView { Dock = DockStyle.Fill }; hv.Act = HarnessAct;
        cmdGrid = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 150, AutoScroll = true, BackColor = T.Surface2, Padding = new Padding(12, 8, 12, 4) };
        pHarness.Controls.Add(hv); pHarness.Controls.Add(cmdGrid); Controls.Add(pHarness);
        // the Details drawer: slides in from the right over the Harness view; no "Hide details" button, it closes with its X, a click outside, a click on the same tile, or Esc
        drawer = new Drawer { Act = HarnessAct, Close = delegate { OpenDrawer(""); } };
        pHarness.Controls.Add(drawer); drawer.BringToFront();
        hv.Detail = k => OpenDrawer(k == "" || k == hv.Active ? "" : k);
        slideT = new System.Windows.Forms.Timer { Interval = 12 };
        slideT.Tick += delegate
        {
            int d = slideTarget - drawer.Left;
            if (Math.Abs(d) <= 3) { drawer.Left = slideTarget; slideT.Stop(); if (!drawerOpen) drawer.Visible = false; }
            else drawer.Left += (int)(d * 0.3) + Math.Sign(d);
        };
        pHarness.Resize += delegate { LayoutDrawer(); }; cmdGrid.SizeChanged += delegate { LayoutDrawer(); };
        mainBar = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = T.Inset };
        mMon = new Label { Text = "\u25C9  Claude monitoring", Left = 10, Top = 7, Width = 270, Height = 40, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        mHar = new Label { Text = "\u2699  Claude harness", Left = 288, Top = 7, Width = 250, Height = 40, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        mMon.Click += delegate { ShowMain("monitor"); }; mHar.Click += delegate { ShowMain("harness"); };
        mCode = new Label { Text = "\u2039/\u203A  Claude codebase", Left = 546, Top = 7, Width = 270, Height = 40, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        mCode.Click += delegate { ShowMain("codebase"); };
        // the Worker permissions tab: "Create a separate tab for me to press Grants for this kind of thing". The same harness data as the Claude harness tab;
        // Grant and Revoke open a terminal (the sudo password), Reject is quiet.
        mWork = new Label { Text = "⚿  Claude communication", Left = 824, Top = 7, Width = 280, Height = 40, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        mWork.Click += delegate { ShowMain("workers"); };
        pWorkers = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg, Visible = false };
        cm = new CommView { Dock = DockStyle.Fill, Act = HarnessAct };   // the constellation view replaces the plain list
        pWorkers.Controls.Add(cm); Controls.Add(pWorkers);
        // the Claude codebase tab: every code citation of every system of references, with the cited lines of code
        pCode = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg, Visible = false };
        rtCode = new RichTextBox { Dock = DockStyle.Fill, BackColor = T.Surface2, ForeColor = T.Text, Font = new Font("Consolas", 11f), ReadOnly = true, BorderStyle = BorderStyle.None, WordWrap = true, ScrollBars = RichTextBoxScrollBars.Vertical, DetectUrls = false };
        codeList = new ListBox { Dock = DockStyle.Fill, BackColor = T.Surface, ForeColor = T.Text, Font = T.Body, BorderStyle = BorderStyle.None, IntegralHeight = false, HorizontalScrollbar = true };
        codeList.SelectedIndexChanged += delegate { ShowCodeSel(); };
        // the code on the left (70%), the list of cited sections on the right (30%); a draggable vertical line between them and a middle button that collapses the list
        codeSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, BackColor = T.Surface3, SplitterWidth = 10, FixedPanel = FixedPanel.None };
        codeSplit.Panel1.Controls.Add(rtCode); codeSplit.Panel2.Controls.Add(codeList);
        codeSplit.Panel1.BackColor = T.Surface2; codeSplit.Panel2.BackColor = T.Surface;
        var codeBar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = T.Inset };
        codeInfo = new Label { Left = 450, Top = 0, Width = 520, Height = 46, TextAlign = ContentAlignment.MiddleLeft, ForeColor = T.Muted, Font = T.Body, Text = "reading the code citations\u2026" };
        var codeRefresh = new Label { Text = "Refresh", Left = 990, Top = 6, Width = 120, Height = 34, TextAlign = ContentAlignment.MiddleCenter, BackColor = T.Surface3, ForeColor = T.Text, Font = T.Bold, Cursor = Cursors.Hand };
        codeRefresh.Click += delegate { if (codeSub == "commits") PollCommits(); else PollCode(); };
        // every commit is held for you first. Commits (approve, reject, filter) and the code citations are the two views of this tab.
        subCommits = new Label { Text = "Commits", Left = 16, Top = 6, Width = 240, Height = 34, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        subCites = new Label { Text = "Code citations", Left = 264, Top = 6, Width = 170, Height = 34, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        subCommits.Click += delegate { ShowCodeSub("commits"); }; subCites.Click += delegate { ShowCodeSub("cites"); };
        cv = new CommitsView { Dock = DockStyle.Fill, Act = CommitAct };
        codeBar.Controls.AddRange(new Control[] { subCommits, subCites, codeInfo, codeRefresh });
        codeToggle = new Label { Width = 20, Height = 70, Text = "\u203A", TextAlign = ContentAlignment.MiddleCenter, BackColor = T.Surface3, ForeColor = T.Text, Font = T.Bold, Cursor = Cursors.Hand };
        codeToggle.Click += delegate { codeSplit.Panel2Collapsed = !codeSplit.Panel2Collapsed; PlaceCodeToggle(); };
        codeSplit.SplitterMoved += delegate { PlaceCodeToggle(); };
        codeSplit.SizeChanged += delegate { if (!splitSet && codeSplit.Width > 500) { splitSet = true; codeSplit.Panel2MinSize = 160; codeSplit.Panel1MinSize = 240; codeSplit.SplitterDistance = (int)(codeSplit.Width * 0.7); } PlaceCodeToggle(); };
        pCode.Controls.Add(codeSplit); pCode.Controls.Add(cv); pCode.Controls.Add(codeBar); pCode.Controls.Add(codeToggle); codeToggle.BringToFront(); Controls.Add(pCode);
        mainBar.Controls.AddRange(new Control[] { mMon, mHar, mCode, mWork }); Controls.Add(mainBar);
        Controls.SetChildIndex(mainBar, Controls.Count - 1); Controls.SetChildIndex(pHarness, 0); Controls.SetChildIndex(pCode, 0); Controls.SetChildIndex(pWorkers, 0);
        ShowMain(Environment.GetCommandLineArgs().Any(x => x == "--tab=Harness") ? "harness" : Environment.GetCommandLineArgs().Any(x => x == "--tab=Codebase") ? "codebase" : Environment.GetCommandLineArgs().Any(x => x == "--tab=Workers") ? "workers" : "monitor");
        // development: --shot=PATH draws this window into a PNG after the first data arrived, then exits (no screen capture of the desktop)
        var shot = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--shot="));
        if (shot != null)
        {
            var tShot = new System.Windows.Forms.Timer { Interval = mainTab == "codebase" ? 45000 : 9000 };   // the codebase tab asks every registered system, which takes longer
            Action<string> snap = delegate (string file) { try { using (var bmp = new Bitmap(Width, Height)) { using (var gp = Graphics.FromImage(bmp)) { var hdcp = gp.GetHdc(); PrintWindow(Handle, hdcp, 2); gp.ReleaseHdc(hdcp); } bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png); } } catch { } };
            tShot.Tick += delegate
            {
                tShot.Stop(); snap(shot.Substring(7));
                if (mainTab == "codebase" && codeSplit != null)   // the divider and the collapse button, exercised by code the way a click and a drag do: FILE.moved.png and FILE.collapsed.png
                {
                    try
                    {
                        codeSplit.SplitterDistance = codeSplit.Width / 2; PlaceCodeToggle(); Application.DoEvents(); System.Threading.Thread.Sleep(400); Application.DoEvents(); snap(shot.Substring(7) + ".moved.png");
                        typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(codeToggle, new object[] { EventArgs.Empty }); Application.DoEvents(); System.Threading.Thread.Sleep(400); Application.DoEvents(); snap(shot.Substring(7) + ".collapsed.png");
                    }
                    catch { }
                }
                Close();
            };
            Shown += delegate { tShot.Start(); };
        }
        // development: --popshot=PREFIX opens the sub-command pop-up of the 8th and then the 1st main command by code and saves each pop-up picture
        var ps = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--popshot="));
        if (ps != null)
        {
            var tp = new System.Windows.Forms.Timer { Interval = 8000 };
            tp.Tick += delegate
            {
                tp.Stop(); try
                {
                    foreach (var idx in new[] { 7, 0 })
                    {
                        if (cmdGrid.Controls.Count <= idx) continue; ShowPopFor(cmdGrid.Controls[idx]); pop.Opacity = 1; pop.Refresh();
                        using (var bmp = new Bitmap(pop.Width, pop.Height)) { pop.DrawToBitmap(bmp, new Rectangle(0, 0, pop.Width, pop.Height)); bmp.Save(ps.Substring(10) + idx + ".png", System.Drawing.Imaging.ImageFormat.Png); }
                    }
                } catch (Exception ex) { File.WriteAllText(ps.Substring(10) + "err.txt", ex.ToString()); }
                Close();
            };
            Shown += delegate { tp.Start(); };
        }
        // development: --drawshot=PREFIX opens each Details drawer by code and saves the whole window picture
        var dsh = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--drawshot="));
        if (dsh != null)
        {
            var td = new System.Windows.Forms.Timer { Interval = 8000 };
            td.Tick += delegate
            {
                td.Stop(); try
                {
                    foreach (var k in new[] { "requests", "feed", "gemini", "mcp" })
                    {
                        OpenDrawer(k); slideT.Stop(); drawer.Left = slideTarget; drawer.Refresh(); Refresh();
                        using (var bmp = new Bitmap(Width, Height)) { DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height)); bmp.Save(dsh.Substring(11) + k + ".png", System.Drawing.Imaging.ImageFormat.Png); } using (var bmp = new Bitmap(drawer.Width, drawer.Height)) { drawer.DrawToBitmap(bmp, new Rectangle(0, 0, drawer.Width, drawer.Height)); bmp.Save(dsh.Substring(11) + "D" + k + ".png", System.Drawing.Imaging.ImageFormat.Png); File.WriteAllText(dsh.Substring(11) + k + ".txt", "left " + drawer.Left + " vis " + drawer.Visible + " w " + drawer.Width + " h " + drawer.Height + " ph " + pHarness.Width); }
                    }
                } catch (Exception ex) { File.WriteAllText(dsh.Substring(11) + "err.txt", ex.ToString()); }
                Close();
            };
            Shown += delegate { td.Start(); };
        }
        // development: --argshot=PREFIX opens the argument dialog of three commands by code, saves each picture and closes it
        var ash = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--argshot="));
        if (ash != null)
        {
            var ta0 = new System.Windows.Forms.Timer { Interval = 8000 };
            ta0.Tick += delegate
            {
                ta0.Stop(); int n = 0;
                foreach (var spec in new[] { new[] { "tty", "grant", "SESSION_ID [HOURS]", "allow typing into that terminal (default 2 h)" }, new[] { "unlisten", "reject", "FILE...", "delete in-review listeners" }, new[] { "gemini", "clean", "[--all]", "delete completed records" } })
                {
                    var cap = new System.Windows.Forms.Timer { Interval = 900 }; int k = n++;
                    cap.Tick += delegate { cap.Stop(); var f = Application.OpenForms.Cast<Form>().LastOrDefault(x => x != this && x.Text.StartsWith("claude-manage")); if (f != null) { using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(ash.Substring(10) + k + ".png", System.Drawing.Imaging.ImageFormat.Png); } f.DialogResult = DialogResult.Cancel; } };
                    cap.Start(); AskArgs(spec[0], spec[1], spec[2], spec[3]);
                }
                Close();
            };
            Shown += delegate { ta0.Start(); };
        }
        var ta = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--tab=")); string want0 = ta == null ? "Chat" : ta.Substring(6); if (want0 == "stats") want0 = "Usage";
        ShowTab(tabs.Any(t => (string)t.Tag == want0) ? want0 : "Chat");

        tScr = new System.Windows.Forms.Timer { Interval = 4000 }; tScr.Tick += delegate { PollScreens(); };
        tFast = new System.Windows.Forms.Timer { Interval = 1500 }; tFast.Tick += delegate { PollFast(); };
        tSlow = new System.Windows.Forms.Timer { Interval = 2000 }; tSlow.Tick += delegate { PollState(); if (mainTab == "harness") PollHarness(); commitTick++; if ((mainTab == "codebase" && codeSub == "commits") || commitTick % 10 == 0) PollCommits(); };
        Shown += delegate
        {
            status.Text = "installing helper…";
            StartEventPipe(); PollHarness();   // listen for events from now on, and read the requests once so the first new one raises a toast
            Task.Factory.StartNew(() => { try { Wsl.Install(); Wsl.Call("ensure-daemon", null, 20000); Wsl.Call("exe-path", Application.ExecutablePath, 10000); } catch { } }).ContinueWith(t => BeginInvoke((Action)(() => { PollFast(); PollState(); tFast.Start(); tScr.Start(); tSlow.Start(); })));
        };
    }

    void ShowMain(string m)
    {
        mainTab = m; bool h = m == "harness", cb = m == "codebase", wk = m == "workers"; if (!h && drawer != null && drawerOpen) { drawerOpen = false; slideT.Stop(); drawer.Visible = false; hv.Active = ""; }
        headBar.Visible = !h && !cb && !wk; pHarness.Visible = h; pCode.Visible = cb; pWorkers.Visible = wk;
        if (h) { pChat.Visible = false; pStatsHost.Visible = false; PollHarness(); } else if (cb) { pChat.Visible = false; pStatsHost.Visible = false; ShowCodeSub(codeSub); } else if (wk) { pChat.Visible = false; pStatsHost.Visible = false; PollHarness(); } else ShowTab(curTab);
        mMon.BackColor = m == "monitor" ? T.Surface3 : T.Inset; mMon.ForeColor = m == "monitor" ? T.Text : T.Muted; mHar.BackColor = h ? T.Surface3 : T.Inset; mHar.ForeColor = h ? T.Text : T.Muted;
        mCode.BackColor = cb ? T.Surface3 : T.Inset; mCode.ForeColor = cb ? T.Text : T.Muted; mWork.BackColor = wk ? T.Surface3 : T.Inset; mWork.ForeColor = wk ? T.Text : T.Muted;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);   // development shots: DrawToBitmap draws nothing for a RichTextBox, PrintWindow draws the whole window as it is
    void CodePut(string text, Color c, bool bold, bool newline = true)
    {
        rtCode.SelectionStart = rtCode.TextLength; rtCode.SelectionLength = 0; rtCode.SelectionColor = c;
        rtCode.SelectionFont = new Font("Consolas", 11f, bold ? FontStyle.Bold : FontStyle.Regular); rtCode.AppendText(text + (newline ? "\n" : ""));
    }
    void PlaceCodeToggle()
    {
        if (codeSplit == null || codeToggle == null || !pCode.Visible) return;
        codeToggle.Top = codeSplit.Top + codeSplit.Height / 2 - codeToggle.Height / 2;
        if (codeSplit.Panel2Collapsed) { codeToggle.Text = "\u2039"; codeToggle.Left = codeSplit.Width - codeToggle.Width; }
        else { codeToggle.Text = "\u203A"; codeToggle.Left = codeSplit.SplitterDistance + (codeSplit.SplitterWidth - codeToggle.Width) / 2; }
        codeToggle.BringToFront();
    }
    void ShowCodeSel()
    {
        if (commitMode) { int vi = codeList.SelectedIndex; if (vi >= 0 && vi < viewPos.Count) { rtCode.SelectionStart = viewPos[vi]; rtCode.SelectionLength = 0; rtCode.ScrollToCaret(); } return; }
        int i = codeList.SelectedIndex; if (i < 0 || i >= codeMap.Count) return;
        var d = codeDocs[codeMap[i][0]]; int which = codeMap[i][1]; rtCode.Clear();
        if (which == -3)
        {
            CodePut("SYSTEM " + J.Str(d, "system"), T.Info, true); CodePut(J.Str(d, "folder"), T.Muted, false);
            CodePut(J.Bool(d, "always") ? "A permanent grant is active: its code citations are registered without your review." : "Every code citation of this system waits for your review.", J.Bool(d, "always") ? T.Warn : T.Good, false);
            return;
        }
        CodePut(J.Str(d, "path"), T.Text, true); CodePut("system " + J.Str(d, "system") + "   file " + (J.Str(d, "status") == "ok" ? "unchanged since it was cited" : J.Str(d, "status")), J.Str(d, "status") == "ok" ? T.Muted : T.Bad, false);
        var secs = J.A(J.G(d, "sections"));
        for (int k = 0; k < secs.Length; k++)
        {
            if (which >= 0 && which != k) continue;
            CodePut("\n\u25B8 lines " + J.Str(secs[k], "start") + "-" + J.Str(secs[k], "end") + "   " + J.Str(secs[k], "comment"), T.Warn, true);
            int n = (int)J.Num(secs[k], "start", 1); string text = J.Str(secs[k], "text");
            if (text == "") CodePut("    (the lines cannot be shown: the file changed or moved since it was cited)", T.Bad, false);
            else foreach (var ln in text.Split('\n')) { CodePut("  " + (n++).ToString().PadLeft(5) + "  ", T.Muted, false, false); CodePut(ln.TrimEnd('\r'), T.Text, false); }
        }
        rtCode.SelectionStart = 0; rtCode.ScrollToCaret();
    }
    // The View button: the commit's content in the Code citations tab, with the code extractions linked to it as sub-sections, each range with its comment.
    void ViewCommit(string alias, string repo, string sha)
    {
        commitMode = true; ShowCodeSub("cites", false); codeInfo.Text = "reading commit " + sha.Substring(0, Math.Min(7, sha.Length)) + "…"; rtCode.Clear(); codeList.Items.Clear(); viewPos.Clear();
        Task.Factory.StartNew(() => J.D(Wsl.Call("commit-view " + alias + " " + repo + " " + sha, null, 60000))).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            if (!commitMode) return; rtCode.Clear(); codeList.Items.Clear(); viewPos.Clear();
            if (t.IsFaulted || t.Result == null || !J.Bool(t.Result, "ok")) { codeInfo.Text = "could not read the commit"; CodePut(t.IsFaulted || t.Result == null ? "no answer from the WSL side (does the Relay helper have the commit-view command yet?)" : J.Str(t.Result, "error"), T.Bad, false); return; }
            var r = t.Result; string s7 = J.Str(r, "sha").Substring(0, 7); var secs = J.A(J.G(r, "sections"));
            Action<string> item = label => { codeList.Items.Add(label); viewPos.Add(rtCode.TextLength); };
            item("◆ commit " + s7);
            CodePut("COMMIT " + s7 + "   " + J.Str(r, "subject"), T.Text, true); CodePut(J.Str(r, "author") + "  ·  " + J.Str(r, "at") + "  ·  " + (J.Bool(r, "recorded") ? "recorded in this project" : "NOT recorded yet: waiting for your approval, or never asked"), T.Muted, false);
            if (J.Str(r, "body") != "") CodePut("\n" + J.Str(r, "body"), T.Muted, false);
            CodePut("\n══ SUB-SECTIONS  (" + secs.Length + ")  ══", T.Info, true);
            if (secs.Length == 0) CodePut("No code extraction is linked to this commit yet. Cite lines this commit wrote with qr_code_add; each range carries its own comment and shows here as a sub-section.", T.Muted, false);
            foreach (var sec in secs)
            {
                var sp = J.A(J.G(sec, "splits")); string spl = string.Join(", ", sp.Select(x => J.Str(x, "node") + "/" + J.Str(x, "diff") + "/" + J.Str(x, "split")).ToArray());
                CodePut("\n■ " + J.Str(sec, "file") + "   (" + J.Str(sec, "doc") + ")", T.Tool, true); if (spl != "") CodePut("  Code Diff splits: " + spl, T.Muted, false);
                foreach (var rg in J.A(J.G(sec, "ranges")))
                {
                    item("   " + J.Str(sec, "file") + ":" + J.Str(rg, "start") + "-" + J.Str(rg, "end") + "  " + (J.Str(rg, "comment").Length > 50 ? J.Str(rg, "comment").Substring(0, 50) + "…" : J.Str(rg, "comment")));
                    CodePut("\n▸ lines " + J.Str(rg, "start") + "-" + J.Str(rg, "end") + "   " + J.Str(rg, "comment"), T.Warn, true);
                    int n = (int)J.Num(rg, "start", 1); foreach (var ln in J.A(J.G(rg, "lines"))) { CodePut("  " + (n++).ToString().PadLeft(5) + "  ", T.Muted, false, false); CodePut(Convert.ToString(ln).TrimEnd('\r'), T.Text, false); }
                }
            }
            item("◆ files changed"); CodePut("\n══ FILES CHANGED  ══", T.Info, true); CodePut(J.Str(r, "stat"), T.Muted, false);
            item("◆ the diff"); CodePut("\n══ THE DIFF  ══", T.Info, true);
            foreach (var ln in J.Str(r, "diff").Split('\n'))
                CodePut(ln.TrimEnd('\r'), ln.StartsWith("+++") || ln.StartsWith("---") ? T.Muted : ln.StartsWith("+") ? T.Good : ln.StartsWith("-") ? T.Bad : ln.StartsWith("@@") ? T.Info : ln.StartsWith("diff --git") ? T.Warn : T.Text, ln.StartsWith("diff --git"));
            if (J.Bool(r, "truncated")) CodePut("\n(the diff is cut at 300,000 characters)", T.Warn, false);
            codeInfo.Text = "commit " + s7 + "  ·  " + secs.Length + " sub-section(s)  ·  " + J.Str(r, "subject");
            rtCode.SelectionStart = 0; rtCode.ScrollToCaret(); codeList.SelectedIndex = 0;
        })));
    }
    void PollCode()
    {
        commitMode = false;
        if (busyCode) return; busyCode = true; codeInfo.Text = "reading the code citations\u2026";
        Task.Factory.StartNew(() => J.D(Wsl.Call("codebase", null, 130000))).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            busyCode = false; rtCode.Clear(); codeList.Items.Clear(); codeMap.Clear();
            if (t.IsFaulted || t.Result == null || !J.Bool(t.Result, "ok")) { codeInfo.Text = "could not read the code citations"; CodePut(t.IsFaulted || t.Result == null ? "no answer from the WSL side" : J.Str(t.Result, "error"), T.Bad, false); return; }
            // only a file with at least one cited section is a code citation (a file registered without any cited lines is not shown)
            var all = J.A(J.G(t.Result, "docs")); var keep = new List<object>();
            foreach (var d in all) if (J.A(J.G(d, "sections")).Length > 0) keep.Add(d);
            codeDocs = keep.ToArray(); int sections = 0;
            foreach (var d in codeDocs) sections += J.A(J.G(d, "sections")).Length;
            string lastSys = "";
            for (int di = 0; di < codeDocs.Length; di++)
            {
                var d = codeDocs[di]; string sys = J.Str(d, "system");
                if (sys != lastSys) { codeList.Items.Add("\u258C system " + sys.Substring(0, Math.Min(8, sys.Length)) + (J.Bool(d, "always") ? "  [permanent grant]" : "  [reviewed]")); codeMap.Add(new[] { di, -3 }); lastSys = sys; }
                var secs = J.A(J.G(d, "sections"));
                codeList.Items.Add("\u25B8 " + System.IO.Path.GetFileName(J.Str(d, "path")) + (J.Str(d, "status") == "ok" ? "" : "  \u2715 " + J.Str(d, "status")) + "  (" + secs.Length + ")"); codeMap.Add(new[] { di, -1 });
                for (int k = 0; k < secs.Length; k++) { string cm = J.Str(secs[k], "comment"); codeList.Items.Add("      " + J.Str(secs[k], "start") + "-" + J.Str(secs[k], "end") + "  " + (cm.Length > 60 ? cm.Substring(0, 60) + "\u2026" : cm)); codeMap.Add(new[] { di, k }); }
            }
            codeInfo.Text = codeDocs.Length + " cited file(s) \u00B7 " + sections + " cited section(s)" + (all.Length > codeDocs.Length ? " \u00B7 " + (all.Length - codeDocs.Length) + " uncited file(s) hidden" : "");
            if (codeList.Items.Count == 0) CodePut("No code citation is registered yet. A held citation appears in the Claude harness tab first; after you grant it, it is listed here with its lines.", T.Muted, false);
            else { int first = codeMap.FindIndex(m => m[1] >= 0); codeList.SelectedIndex = first >= 0 ? first : 0; }
            PlaceCodeToggle();
        })));
    }
    CommitsView cv; CommView cm; Label subCommits, subCites; string codeSub = "commits"; int lastWaitingCommits = -1, commitTick; bool busyCommits, busyDecide, commitMode; List<int> viewPos = new List<int>();
    void ShowCodeSub(string sub, bool poll = true)
    {
        codeSub = sub; bool c = sub == "commits"; cv.Visible = c; codeSplit.Visible = !c; codeToggle.Visible = !c;
        subCommits.BackColor = c ? T.Surface3 : T.Inset; subCommits.ForeColor = c ? T.Text : T.Muted; subCites.BackColor = !c ? T.Surface3 : T.Inset; subCites.ForeColor = !c ? T.Text : T.Muted;
        if (c) PollCommits(); else { if (poll) PollCode(); PlaceCodeToggle(); }
    }
    void PollCommits()
    {
        if (busyCommits) return; busyCommits = true;
        Task.Factory.StartNew(() => J.D(Wsl.Call("commits", null, 20000))).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            busyCommits = false;
            if (t.IsFaulted || t.Result == null || !J.Bool(t.Result, "ok")) { if (mainTab == "codebase" && codeSub == "commits") codeInfo.Text = "could not read the held commits (the Relay helper may need its update)"; return; }
            var rows = new List<Approval>(); foreach (var o in J.A(J.G(t.Result, "approvals"))) rows.Add(Approval.From(o));
            cv.SetData(rows); int w = cv.WaitingCount;
            subCommits.Text = "Commits" + (w > 0 ? "  (" + w + " waiting)" : ""); mCode.Text = "‹/›  Claude codebase" + (w > 0 ? "  ● " + w : "");
            if (codeSub == "commits") codeInfo.Text = w + " commit request(s) waiting for you  ·  " + rows.Count + " in all";
            if (lastWaitingCommits >= 0 && w > lastWaitingCommits) { balloonIsRequest = false; ni.BalloonTipTitle = "A commit waits for your approval"; ni.BalloonTipText = w + " add_commits call(s) are held. Nothing runs until you approve: Claude codebase tab, Commits."; ni.ShowBalloonTip(8000); }
            lastWaitingCommits = w;
        })));
    }
    void CommitAct(string a)
    {
        if (a.StartsWith("view:")) { var v = a.Split(':'); if (v.Length == 4) ViewCommit(v[1], v[2], v[3]); return; }
        if (a.StartsWith("decide:")) { var p = a.Split(':'); DecideCommits(cv.All.Where(x => x.Uuid == p[1] && x.Waiting).ToList(), p[2]); return; }
        if (a == "bulk:approved" || a == "bulk:rejected") DecideCommits(cv.SelectedWaiting(), a.Substring(5));
    }
    void DecideCommits(List<Approval> list, string decision)
    {
        if (list.Count == 0 || busyDecide) return;
        int commits = list.Sum(x => x.Commits.Count);
        string what = list.Count == 1 ? "\"" + list[0].Container + "\"\nproject " + list[0].Project + ", session " + list[0].Session + ", " + commits + " commit(s), +" + list[0].Add + " -" + list[0].Del
                                      : list.Count + " requests with " + commits + " commits in all";
        string msg = decision == "approved" ? "APPROVE " + what + "?\n\nThe Workflow server will record these commits and run their gates (rules, overlap budget, git audit), then tell the session. This cannot be undone."
                                            : "REJECT " + what + "?\n\nThe commits are dropped and not recorded. The session is told and must ask again with a new add_commits call.";
        if (MessageBox.Show(this, msg, decision == "approved" ? "Approve commits" : "Reject commits", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        busyDecide = true; codeInfo.Text = "sending your decision…"; var ids = list.Select(x => x.Uuid).ToList();
        Task.Factory.StartNew(() =>
        {
            var errs = new List<string>();
            foreach (var id in ids)
            {
                var r = J.D(Wsl.Call("commit-decide " + id + " " + decision, null, 175000));
                if (r == null || !J.Bool(r, "ok")) errs.Add(id.Substring(0, 8) + ": " + (r == null ? "no answer" : J.Str(r, "error")));
                else if (J.Str(r, "status") == "failed") errs.Add(id.Substring(0, 8) + ": approved, but the recording failed: " + J.Str(r, "error"));
            }
            return errs;
        }).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            busyDecide = false; cv.ClearSelection();
            if (!t.IsFaulted && t.Result.Count > 0) MessageBox.Show(this, string.Join("\n", t.Result), "Claude Relay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            PollCommits();
        })));
    }
    void PollHarness()
    {
        if (busyHarness) return; busyHarness = true;
        Task.Factory.StartNew(() => J.D(Wsl.Call("harness", null, 20000))).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            busyHarness = false; if (t.IsFaulted || t.Result == null) return;
            hv.Data = t.Result; hv.Invalidate(); drawer.Data = t.Result; if (drawer.Visible) drawer.Invalidate();
            cm.Data = t.Result; if (pWorkers.Visible) cm.Invalidate();
            var pq = J.A(J.G(J.G(t.Result, "requests"), "pending"));
            if (lastPend >= 0 && pq.Length > lastPend)   // a NEW request: tell the human wherever they are
            {
                var r0 = pq[0]; balloonIsRequest = true; ni.BalloonTipTitle = J.Str(r0, "class") == "code" ? "\u26A0 CODE INJECTION waiting for you" : "An agent asks for a grant"; ni.BalloonTipText = T.Kind(J.Str(r0, "kind")) + ": " + J.Str(r0, "value") + (J.Str(r0, "reason") != "" ? "\n" + J.Str(r0, "reason") : "") + "\nClick to Grant or Reject."; ni.BalloonTipIcon = ToolTipIcon.Warning; ni.ShowBalloonTip(15000);
            }
            lastPend = pq.Length; if (!gridBuilt) BuildGrid(J.G(t.Result, "tree")); UpdateChips(pq);
        })));
    }
    static readonly Dictionary<string, Color> Dom = new Dictionary<string, Color> { { "grants", ColorTranslator.FromHtml("#c9b3f5") }, { "quick-read", ColorTranslator.FromHtml("#7fd1c7") }, { "research", ColorTranslator.FromHtml("#9cc4f5") }, { "sessions", ColorTranslator.FromHtml("#8fd3a6") }, { "network", ColorTranslator.FromHtml("#e8c77f") }, { "logs", ColorTranslator.FromHtml("#a4a197") } };
    static readonly HashSet<string> Interactive = new HashSet<string> { "gateway start", "gateway stop", "gateway test", "gateway-ops sync", "gateway-ops login", "tunnels restart", "session copy", "mcp restart", "terminal type", "session rename" };
    // ---- the shared sub-command pop-up: opens on a short rest over a main command, swaps at once when the pointer moves to another one, closes after the pointer has left both
    HoverPop pop; Control popOwner; System.Windows.Forms.Timer popDwell, popWatch; int popAway; Dictionary<Control, Action> popFill = new Dictionary<Control, Action>();
    void ShowPopFor(Control b)
    {
        if (pop == null) return;
        Action fill; if (!popFill.TryGetValue(b, out fill)) return;
        bool swapping = pop.Visible; fill();
        var scr = System.Windows.Forms.Screen.FromControl(b).WorkingArea; int w = Math.Max(560, Math.Min(760, scr.Width - 80));
        // The command row sits at the bottom of the window, so the pop-up opens UPWARD whenever it fits (or when there is more room above than below).
        pop.MaxHeight = 4000; pop.Fit(w); int natural = pop.Height;
        int top = b.PointToScreen(Point.Empty).Y, spaceAbove = top - scr.Y - 8, spaceBelow = scr.Bottom - (top + b.Height) - 8;
        bool up = spaceAbove >= natural || spaceAbove >= spaceBelow;
        int room = Math.Max(240, up ? spaceAbove : spaceBelow); if (natural > room) { pop.MaxHeight = room; pop.Fit(w); }
        var at = b.PointToScreen(new Point(0, 0)); int x = Math.Max(scr.X + 8, Math.Min(at.X, scr.Right - w - 8));
        int y = up ? top - pop.Height + 2 : top + b.Height - 2;
        pop.Location = new Point(x, y); popOwner = b; popAway = 0;
        if (!pop.Visible) { pop.Opacity = 0; pop.Show(this); pop.FadeTo(1); } else if (swapping) pop.Pulse();
        popWatch.Start();
    }
    // The pipe server blocks until an event arrives (no timer, no polling); an event is one line: "requests" = a grant request was written, look now.
    void StartEventPipe()
    {
        if (Wsl.DemoDir != null) return;   // a demo instance never listens on the live app's pipe
        var t = new Thread(() =>
        {
            while (!IsDisposed)
            {
                try
                {
                    using (var srv = new NamedPipeServerStream("ClaudeRelay.events", PipeDirection.In, 1, PipeTransmissionMode.Byte))
                    {
                        srv.WaitForConnection();
                        using (var r = new StreamReader(srv)) { var line = r.ReadLine(); if (line != null && !IsDisposed) BeginInvoke((Action)(() => { try { File.AppendAllText(@"C:\ClaudeRelay\events.log", DateTime.Now.ToString("HH:mm:ss") + " event " + line.Trim() + "\r\n"); } catch { } if (line.Trim() == "requests") PollHarness(); else if (line.StartsWith("autogrant")) { PollHarness(); balloonIsRequest = false; ni.BalloonTipTitle = "\u26A1 Auto-grant"; ni.BalloonTipText = line.Substring(9).Trim(); ni.ShowBalloonTip(10000); } })); }
                    }
                }
                catch { if (IsDisposed) return; Thread.Sleep(2000); }   // only after an error (another instance owns the pipe)
            }
        }) { IsBackground = true, Name = "relay-events" };
        t.Start();
    }
    int lastPend = -1; bool balloonIsRequest; Drawer drawer; Panel pWorkers; Label mWork; System.Windows.Forms.Timer slideT; int slideTarget; bool drawerOpen;
    int DrawerW() { return Math.Max(420, Math.Min(700, pHarness.ClientSize.Width * 6 / 10)); }
    void LayoutDrawer()
    {
        if (drawer == null) return; drawer.Top = 0; drawer.Height = Math.Max(100, pHarness.ClientSize.Height - cmdGrid.Height); drawer.Width = DrawerW();
        if (!slideT.Enabled) drawer.Left = drawerOpen ? pHarness.ClientSize.Width - drawer.Width : pHarness.ClientSize.Width;
    }
    void OpenDrawer(string key)
    {
        HidePop();
        if (key == "") { if (!drawerOpen) return; drawerOpen = false; hv.Active = ""; hv.Invalidate(); slideTarget = pHarness.ClientSize.Width; slideT.Start(); return; }
        drawer.Open(key); drawer.Data = hv.Data; hv.Active = key; hv.Invalidate();
        if (!drawerOpen) { drawerOpen = true; drawer.Width = DrawerW(); drawer.Left = pHarness.ClientSize.Width; drawer.Visible = true; }
        drawer.Height = Math.Max(100, pHarness.ClientSize.Height - cmdGrid.Height); drawer.BringToFront();
        slideTarget = pHarness.ClientSize.Width - drawer.Width; slideT.Start();
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) { if (keyData == Keys.Escape && drawerOpen) { if (!drawer.CollapseReason()) OpenDrawer(""); return true; } return base.ProcessCmdKey(ref msg, keyData); }
    void HidePop() { if (popDwell != null) popDwell.Stop(); if (popWatch != null) popWatch.Stop(); if (pop != null && pop.Visible) pop.FadeTo(0); popOwner = null; }
    // class, title, help, claude-manage command (read-only: every row is a list)
    static readonly string[][] ClassRows = {
        new[] { "ACCESS", "queue", "everything waiting for you", "grants list" },
        new[] { "ACCESS", "web hosts", "the allowed web domains", "hosts list" },
        new[] { "ACCESS", "source kinds", "kinds of original source agents may register", "kinds list" },
        new[] { "ACCESS", "terminal typing", "who may type into a terminal, and until when", "tty list" },
        new[] { "CODE", "code injections waiting", "patches queued for your decision", "grants list" },
        new[] { "CODE", "listeners", "event scripts waiting for your review", "listeners list" },
        new[] { "CODE", "seal", "are the sealed files intact", "signing verify" },
        new[] { "BLOCKS", "search", "find a Block by its ID or by words in the tool, its input or the refusal; the newest first", "blocks search" },
        new[] { "BLOCKS", "unblock", "lift a Block by its ID for every session that raised it (your sudo password, in a terminal)", "blocks lift" },
    };
    /// <summary>The number of requests waiting in each class, on its chip; the CODE chip is red and says so as soon as one is queued.</summary>
    void UpdateChips(object[] pending)
    {
        int nCode = pending.Count(x => J.Str(x, "class") == "code"), nAcc = pending.Length - nCode;
        foreach (Control c in cmdGrid.Controls)
        {
            var t = c.Tag as string; if (t == null || t == "BLOCKS") continue;
            int n = t == "CODE" ? nCode : nAcc; c.Text = t + (n > 0 ? "  \u2022 " + n : "") + "  \u25BE";
        }
    }
    void BuildGrid(object tree)
    {
        // the main UI shows only the MAIN commands; their sub-commands open in a pop-up on hover (or click), to choose from.
        var d = J.D(tree); if (d == null) return; gridBuilt = true; cmdGrid.Controls.Clear(); popFill.Clear();
        if (pop == null)
        {
            pop = new HoverPop();
            popDwell = new System.Windows.Forms.Timer { Interval = 220 };
            popDwell.Tick += delegate { popDwell.Stop(); var c = popPending; if (c != null && c.ClientRectangle.Contains(c.PointToClient(Cursor.Position))) ShowPopFor(c); };
            popWatch = new System.Windows.Forms.Timer { Interval = 50 };
            popWatch.Tick += delegate
            {
                if (popOwner == null || !pop.Visible) { popWatch.Stop(); return; }
                var pt = Cursor.Position; var ob = new Rectangle(popOwner.PointToScreen(Point.Empty), popOwner.Size);
                var bridge = Rectangle.Union(ob, pop.Bounds); bridge.Inflate(0, 0);
                bool inside = ob.Contains(pt) || pop.Bounds.Contains(pt) || (Math.Abs(pt.X - Math.Max(ob.X, Math.Min(pt.X, pop.Bounds.Right))) < 1 && pt.Y >= Math.Min(ob.Bottom, pop.Bounds.Y) - 4 && pt.Y <= Math.Max(ob.Bottom, pop.Bounds.Y) + 4 && pt.X >= Math.Min(ob.X, pop.Bounds.X) && pt.X <= Math.Max(ob.Right, pop.Bounds.Right));
                popAway = inside ? 0 : popAway + 50; if (popAway >= 350) HidePop();
            };
            Deactivate += delegate { if (pop.Visible && !pop.Bounds.Contains(Cursor.Position)) HidePop(); };
            Move += delegate { HidePop(); };
        }
        // the eight domain buttons are gone. Two classification labels only; each opens, on hover, the LIST features and nothing else (every change is a queued request,
        // decided with Grant or Reject). The chip carries the number of requests waiting in its class: CODE turns red the moment one is queued.
        foreach (var cls in new[] { "ACCESS", "CODE", "BLOCKS" })
        {
            bool isCode = cls == "CODE", isBlocks = cls == "BLOCKS"; Color col = isCode ? T.Bad : isBlocks ? T.Warn : T.Info;
            var b = Btn(cls + "  \u25BE", null, col); b.Margin = new Padding(0, 0, 10, 10); b.Font = T.Bold; b.Padding = new Padding(16, 8, 16, 8); b.Tag = cls;
            var rows = new List<PopRow>();
            foreach (var row in ClassRows.Where(x => x[0] == cls))
            {
                string cmd = row[3];
                if (isBlocks)   // Blocks: search asks for words and shows the list; unblock asks for an ID and runs in a terminal (the sudo password)
                {
                    bool lift = cmd.EndsWith("lift"); string spec = lift ? "ID [--hours H]" : "[WORDS...] [--all] [--limit N]";
                    rows.Add(new PopRow { Title = row[1], Args = spec, Help = row[2], Sudo = lift, Run = delegate { var w = AskArgs("blocks", lift ? "lift" : "search", spec, row[2]); if (w != null) HarnessAct((lift ? "terminal:" : "popup:") + string.Join(" ", w)); } });
                    continue;
                }
                rows.Add(new PopRow { Title = row[1], Args = "", Help = row[2], Sudo = false, Run = delegate { HarnessAct("popup:" + cmd); } });
            }
            var colc = col; var bb = b; string about = isCode ? "a script or code is changed: dangerous, always asks your password" : isBlocks ? "a hook refused an agent: search it, lift it" : "an agent may reach or use something";
            popFill[b] = delegate { pop.Rows = rows; pop.Head = cls + "  \u2014  " + about; pop.Accent = colc; };
            b.MouseEnter += delegate { popPending = bb; if (pop.Visible) ShowPopFor(bb); else { popDwell.Stop(); popDwell.Start(); } };
            b.MouseLeave += delegate { if (!pop.Visible) popDwell.Stop(); };
            b.Click += delegate { ShowPopFor(bb); };
            cmdGrid.Controls.Add(b);
        }
        cmdGrid.Height = 96; LayoutDrawer();
    }
    Control popPending;
    /// <summary>One labelled field per argument of the command ("you miss the field for Hours"). Returns the full word list (main, sub, arguments) or null when cancelled.</summary>
    string[] AskArgs(string main, string sub, string spec, string help)
    {
        var fields = ArgField.Parse(spec); var locals = sessions.Where(x => x.Where == "local").ToList();
        using (var f = new Form { Text = "claude-manage " + main + " " + sub, Width = 820, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, BackColor = T.Bg, ShowInTaskbar = false })
        {
            int y = 14; var intro = new Label { Text = help, Left = 20, Top = y, Width = 760, Height = 34, ForeColor = T.Muted, Font = T.Body }; f.Controls.Add(intro); y += 44;
            foreach (var fl in fields)
            {
                var lb = new Label { Text = fl.Label + (fl.Optional ? "  (optional)" : "") + (fl.Hint != "" ? "  \u00B7  " + fl.Hint : ""), Left = 20, Top = y, Width = 760, Height = 26, ForeColor = T.Text, Font = T.Small };
                if (fl.Flag) { var cb = new CheckBox { Text = fl.FlagName, Left = 20, Top = y + 4, Width = 740, Height = 34, ForeColor = T.Text, Font = T.Body }; fl.Ctl = cb; f.Controls.Add(cb); y += 52; continue; }
                f.Controls.Add(lb); Control c;
                if (fl.Choices != null) { var co = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = T.Inset, ForeColor = T.Text, Font = T.Body, Left = 20, Top = y + 28, Width = 760 }; co.Items.AddRange(fl.Choices); co.SelectedIndex = 0; c = co; }
                else if (fl.Session) { var co = new ComboBox { DropDownStyle = locals.Count > 0 ? ComboBoxStyle.DropDownList : ComboBoxStyle.DropDown, FlatStyle = FlatStyle.Flat, BackColor = T.Inset, ForeColor = T.Text, Font = T.Mono, Left = 20, Top = y + 28, Width = 760 }; foreach (var x in locals) co.Items.Add(x.Id + "  " + x.Name); if (co.Items.Count > 0) co.SelectedIndex = 0; c = co; }
                else c = new TextBox { Left = 20, Top = y + 28, Width = 760, Font = T.Mono, BackColor = T.Inset, ForeColor = T.Text, BorderStyle = BorderStyle.FixedSingle, Text = fl.Default };
                fl.Ctl = c; f.Controls.Add(c); y += 84;
            }
            var ok = new Button { Text = "Run", Left = 520, Top = y + 8, Width = 124, Height = 44, DialogResult = DialogResult.None }; var no = new Button { Text = "Cancel", Left = 656, Top = y + 8, Width = 124, Height = 44, DialogResult = DialogResult.Cancel };
            T.Flat(ok, T.Good); T.Flat(no, T.Muted); f.Controls.AddRange(new Control[] { ok, no }); f.AcceptButton = ok; f.CancelButton = no; T.DarkTitle(f);
            f.ClientSize = new Size(800, y + 68);
            string[] result = null;
            ok.Click += delegate
            {
                var words = new List<string> { main, sub };
                foreach (var fl in fields)
                {
                    var w = fl.Words();
                    if (w == null) { MessageBox.Show(f, "\u201C" + fl.Label + "\u201D is required.", "claude-manage " + main + " " + sub); fl.Ctl.Focus(); return; }
                    words.AddRange(w);
                }
                result = words.ToArray(); f.DialogResult = DialogResult.OK;
            };
            if (fields.Count == 0) return new[] { main, sub };   // nothing to ask
            f.Shown += delegate { var first = fields.FirstOrDefault(x => !(x.Ctl is CheckBox)); if (first != null) first.Ctl.Focus(); };
            return f.ShowDialog(this) == DialogResult.OK ? result : null;
        }
    }
    static string Sq(string a) { return "'" + a.Replace("'", "'\\''") + "'"; }
    /// <summary>Runs claude-manage in a real terminal window: the human types the sudo password or the YES there; the app never sees it. The command goes in as a small script
    /// (base64, so no quoting survives wrongly): Windows Terminal reads an unquoted semicolon as ITS OWN command separator, which cut the old one-line command apart.</summary>
    void RunTerminal(string[] argv)
    {
        string sh = "claude-manage " + string.Join(" ", argv.Select(Sq).ToArray()) + "\necho\nread -rp 'Press Enter to close this window ' _\nrm -f \"$0\"\n";
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sh)), tmp = "/tmp/relay-run-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".sh";
        string inner = "echo " + b64 + " | base64 -d >" + tmp + " && bash " + tmp;
        try { Process.Start(new ProcessStartInfo("wt.exe", "-w new wsl.exe -e bash -lc \"" + inner + "\"") { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("wsl.exe", "-e bash -lc \"" + inner + "\"") { UseShellExecute = true }); }
    }
    void HarnessAct(string action)
    {
        int c = action.IndexOf(':'); string how = action.Substring(0, c), args = action.Substring(c + 1).Trim();
        if (how == "terminal") { RunTerminal(args.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)); return; }
        if (how == "quiet") { Task.Factory.StartNew(() => Wsl.Call("manage " + args, null, 30000)).ContinueWith(t => BeginInvoke((Action)(() => PollHarness()))); return; }   // no window, no password (a Reject)
        if (!Regex.IsMatch(args, @"^[A-Za-z0-9_.@:/=+\- ]{1,300}$")) { MessageBox.Show(this, "Only letters, digits and . _ @ : / = + - are accepted.", "Claude harness"); return; }
        Task.Factory.StartNew(() => J.D(Wsl.Call("manage " + args, null, args.StartsWith("start-workflow") ? 150000 : 60000))).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            var r = t.IsFaulted ? null : t.Result; string text = r == null ? "no answer" : J.Str(r, "text") != "" ? J.Str(r, "text") : J.Str(r, "error");
            using (var f = new Form { Text = "claude-manage " + args, Width = 980, Height = 560, StartPosition = FormStartPosition.CenterParent, BackColor = T.Bg })
            {
                T.DarkTitle(f); var tb = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = T.Mono, BackColor = T.Inset, ForeColor = T.Text, Text = text.Replace("\n", "\r\n") };
                f.Controls.Add(tb); f.ShowDialog(this);
            }
            PollHarness();
        })));
    }
    void PlaceStatus() { int tabsRight = tabs.Count == 0 ? 0 : tabs.Max(t => t.Right); status.Left = combo.Left - status.Width - 16; status.Visible = status.Left > tabsRight + 12 && combo.Visible; }
    Label Tab(string t, int left)
    {
        var l = new Label { Text = t, Left = left, Top = 12, Height = 42, TextAlign = ContentAlignment.MiddleCenter, Font = T.Bold, Cursor = Cursors.Hand };
        l.Width = TextRenderer.MeasureText(t + " (99)", T.Bold).Width + 8; return l;
    }
    Button Btn(string t, EventHandler h, Color c)
    {
        var b = new Button { Text = t, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = T.Surface, ForeColor = c, Font = T.Body, Padding = new Padding(14, 8, 14, 8), Margin = new Padding(0, 0, 10, 10), MinimumSize = new Size(0, 46), Cursor = Cursors.Hand };
        b.FlatAppearance.BorderColor = T.Surface3; if (h != null) b.Click += h; return b;
    }
    void ShowTab(string name)
    {
        curTab = name;
        if ((mainTab == "harness" || mainTab == "codebase") && pHarness != null) { pChat.Visible = false; pStatsHost.Visible = false; return; }   // a monitoring tab never shows over the harness
        bool chat = name == "Chat";
        pChat.Visible = chat; pStatsHost.Visible = !chat; stats.Mode = name; combo.Visible = chat;   // the session picker belongs to Chat only
        foreach (var t in tabs) { bool on = (string)t.Tag == name; t.ForeColor = on ? T.Text : T.Muted; t.BackColor = on ? T.Surface3 : T.Surface2; }
        if (name == "Incidents") { lastViewed = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; RefreshBadge(); }
        ApplyUsageControls(); stats.AutoScrollPosition = new Point(0, 0); stats.Invalidate();
        if (IsHandleCreated) { PollFast(); PollState(); }
    }
    void ApplyUsageControls()
    {
        bool u = curTab == "Usage";
        decisionPanel.Visible = u && needDecision; decisionPanel.Height = decisionPanel.Visible ? 96 : 0; autoSwitch.Visible = u; syncBtn.Visible = u; acctBar.Visible = u;
    }
    void RefreshBadge()
    {
        var a = stats.Acct; int n = 0;
        foreach (var r in J.A(J.G(a, "incidents"))) if (J.Str(r, "sev") != "info" && J.Num(r, "last_t", 0) > lastViewed) n++;
        foreach (var t in tabs) if ((string)t.Tag == "Incidents") { t.Text = n > 0 ? "Incidents (" + n + ")" : "Incidents"; t.ForeColor = n > 0 && curTab != "Incidents" ? T.Warn : t.ForeColor; }
    }
    void Toasts(Dictionary<string, object> a)
    {
        var inc = J.A(J.G(a, "incidents")); double now = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
        if (!seenInit) { foreach (var r in inc) toasted.Add((int)J.Num(r, "id", 0)); seenInit = true; lastViewed = Math.Max(lastViewed, now - 1); return; }   // never push what was already there when the app opened
        foreach (var r in inc)
        {
            int id = (int)J.Num(r, "id", 0); if (toasted.Contains(id)) continue; toasted.Add(id);
            if (J.Bool(r, "notify") && now - J.Num(r, "last_t", 0) < 600)
                ni.ShowBalloonTip(10000, J.Str(r, "title"), J.Str(r, "detail") == "" ? "Open the Incidents tab" : J.Str(r, "detail"), J.Str(r, "sev") == "critical" ? ToolTipIcon.Error : ToolTipIcon.Warning);
        }
        RefreshBadge();
    }

    void DrawSess(object o, DrawItemEventArgs e)
    {
        if (e.Index < 0) return; var s = (Sess)combo.Items[e.Index];
        using (var b = new SolidBrush((e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0 ? T.Surface3 : T.Surface)) e.Graphics.FillRectangle(b, e.Bounds);
        var dot = s.Status == "busy" ? T.Warn : s.Status == "idle" ? T.Good : T.Muted;
        using (var b = new SolidBrush(dot)) e.Graphics.FillEllipse(b, e.Bounds.X + 8, e.Bounds.Y + 9, 8, 8);
        TextRenderer.DrawText(e.Graphics, s.Name == "" ? s.Id : s.Name, T.Body, new Point(e.Bounds.X + 22, e.Bounds.Y + 3), T.Text);
        var tag = s.Where == "cloud" ? "☁ cloud" : "local"; var sz = TextRenderer.MeasureText(tag, T.Small);
        TextRenderer.DrawText(e.Graphics, tag, T.Small, new Point(e.Bounds.Right - sz.Width - 8, e.Bounds.Y + 5), T.Muted);
    }
    void PickSession()
    {
        cur = combo.SelectedItem as Sess; stats.Selected = cur; stats.Invalidate(); sig = ""; mcpMode = false;
        bool cloud = cur != null && cur.Where == "cloud";
        cloudMsg.Visible = cloud; cards.Visible = !cloud && cur != null;
        input.Enabled = !cloud && cur != null; foreach (Control c in input.Parent.Controls) c.Enabled = !cloud && cur != null;
        stats.Packets = null; stats.Insights = null;
        object cq; if (cur != null && !cloud && qCache.TryGetValue(cur.Key, out cq)) BuildCards(cq); else if (cur != null) { cards.Controls.Clear(); info.Text = "loading " + (cur.Name != "" ? cur.Name : cur.Key) + "\u2026"; }
        PollFast(); PollScreens();
    }

    // ---------------------------------------------------------------- polling
    void PollFast()
    {
        if (busyFast) { pendingFast = true; return; }   // a request made while one is running is kept and runs right after it (switching a session must not wait for the next tick)
        busyFast = true; var want = cur; var tab = curTab;
        Task.Factory.StartNew(() =>
        {
            // the session list and the queue are asked at the same time; the (slow) screen read is its own timer, so the Chat tab never waits for it
            Task<object> tq = null;
            if (want != null && want.Where == "local" && tab == "Chat") tq = Task.Factory.StartNew(() => Wsl.Call("queue " + want.Pid, null, 12000));
            Task<object> tk = null;
            if (want != null && want.Where == "local" && tab == "Tokens") tk = Task.Factory.StartNew(() => Wsl.Call("tokens " + want.Pid, null, 15000));
            if (want != null && want.Where == "local" && tab == "Session") tk = Task.Factory.StartNew(() => Wsl.Call("insights " + want.Pid, null, 15000));
            var list = J.A(Wsl.Call("sessions", null, 12000)); object q = tq == null ? null : tq.Result;
            if (tk != null) { var pk = J.D(tk.Result); bool tokens = tab == "Tokens"; BeginInvoke((Action)(() => { if (tokens) stats.Packets = pk; else stats.Insights = pk; stats.Invalidate(); })); }
            BeginInvoke((Action)(() => { busyFast = false; Apply(list, want != null && cur != null && want.Key == cur.Key ? q : null, null); if (pendingFast) { pendingFast = false; PollFast(); } }));
        }).ContinueWith(t => { if (t.IsFaulted) BeginInvoke((Action)(() => { busyFast = false; status.Text = "helper not reachable"; })); });
    }
    void PollScreens()   // the Windows Terminal text (UI Automation) is slow: read on its own timer and only while the Chat tab shows
    {
        if (busyScreen || curTab != "Chat" || mainTab != "monitor") return; busyScreen = true;
        Task.Factory.StartNew(() => Screen.ReadAll()).ContinueWith(t => BeginInvoke((Action)(() =>
        {
            busyScreen = false; if (t.IsFaulted) return; screens = t.Result; if (cur != null && cur.Where == "local" && qCache.ContainsKey(cur.Key)) BuildCards(qCache[cur.Key]);
        })));
    }
    void Apply(object[] list, object q, List<string> scr)
    {
        var all = new List<Sess>();
        foreach (var o in list)
            all.Add(new Sess { Pid = (int)J.Num(o, "pid", 0), Id = J.Str(o, "sessionId"), Name = J.Str(o, "name"), Cwd = J.Str(o, "cwd"), Status = J.Str(o, "status"), Where = J.Str(o, "where"), Model = J.Str(o, "model"),
                Alert = J.Str(o, "alert"), Tty = J.Str(o, "tty"), Version = J.Str(o, "version"), Queued = (int)J.Num(o, "queued", 0), Injectable = J.Bool(o, "injectable"), Last = J.Str(o, "lastActivity") });
        var keyBefore = cur == null ? "" : cur.Key;
        bool changed = all.Count != sessions.Count || all.Select(s => s.Key + s.Status).SequenceEqual(sessions.Select(s => s.Key + s.Status)) == false;
        sessions = all; stats.All = all;
        if (changed)
        {
            combo.BeginUpdate(); combo.Items.Clear(); foreach (var s in all) if (s.Where == "local") combo.Items.Add(s);   // the picker is for Chat: only terminal sessions can be typed into
            var loc = all.Where(s => s.Where == "local").ToList(); int idx = loc.FindIndex(s => s.Key == keyBefore); if (idx < 0 && loc.Count > 0) idx = 0;
            combo.EndUpdate(); if (idx >= 0 && idx != combo.SelectedIndex) combo.SelectedIndex = idx;
        }
        if (cur != null && !autoMcpDone && Environment.GetCommandLineArgs().Contains("--mcp") && cur.Where == "local") { autoMcpDone = true; ToggleMcp(); }
        if (cur != null) { var fresh = all.FirstOrDefault(s => s.Key == cur.Key); if (fresh != null) { cur = fresh; stats.Selected = fresh; } }
        status.Text = all.Count(x => x.Where == "local") + " live  ·  " + DateTime.Now.ToString("h:mm:ss tt"); PlaceStatus();
        if (scr != null) screens = scr; if (curTab == "Session") stats.Invalidate();
        if (cur != null && cur.Where == "local" && q != null) { qCache[cur.Key] = q; BuildCards(q); }
    }

    void BuildCards(object q)
    {
        bool readable = screens.Any(s => s.Length > 20); bool all = showAll.Checked;
        var items = new List<string[]>(); // title, time, body, accent hex
        var turn = J.A(J.G(q, "turn")); int hidden = 0;
        foreach (var t in turn)
        {
            string kind = J.Str(t, "kind"), text = J.Str(t, "text"); bool seen = readable && Screen.Seen(screens, text);
            if (seen && !all) { hidden++; continue; }
            var at = T.When(J.Str(t, "at"));
            items.Add(new[] { kind == "tool" ? "Tool call  " + J.Str(t, "name") : "Claude", at.HasValue ? at.Value.ToString("h:mm:ss tt") : "", text, kind == "tool" ? "t" : "c" });
        }
        var queue = J.A(J.G(q, "queue")); var queueTexts = new List<string>();
        foreach (var it in queue)
        {
            string text = J.Str(it, "text"); queueTexts.Add(text);
            if (readable && Screen.Seen(screens, text) && !all) { hidden++; continue; }
            if (sent.Any(s => s.Text.Trim() == text.Trim())) continue; // shown as a sent card below
            var at = T.When(J.Str(it, "at")); items.Add(new[] { "Queued in the back end", at.HasValue ? at.Value.ToString("h:mm:ss tt") : "", text, "w" });
        }
        foreach (var s in sent.ToArray())
        {
            bool inQ = queueTexts.Any(x => x.Trim() == s.Text.Trim());
            if (s.Err == "" && readable && Screen.Seen(screens, s.Text) && !all && (DateTime.Now - s.At).TotalSeconds > 2) { sent.Remove(s); hidden++; continue; }
            if (inQ) s.State = "Queued in the back end"; else if (s.State.StartsWith("Queued")) s.State = "Delivered";
            if (s.State == "Delivered" && (DateTime.Now - s.At).TotalSeconds > 60) { sent.Remove(s); continue; }
            if (s.Err != "") items.Add(new[] { "Not sent", s.At.ToString("h:mm:ss tt"), s.Text + "\n" + s.Err, "b" });
            else items.Add(new[] { "From this app: " + s.State, s.At.ToString("h:mm:ss tt"), s.Text, s.State.StartsWith("Delivered") ? "g" : "w" });
        }
        if (mcpMode)
        {
            items.Clear();
            items.Add(new[] { "MCP servers, read from your Claude files", "", "Tools cannot be listed without connecting. To reconnect or authenticate, press /mcp and use the arrow buttons and Enter.", "i" });
            foreach (var m in J.A(mcpData))
            {
                var lg = J.G(m, "login"); bool needs = J.Bool(m, "needsAuth"); bool exp = lg != null && J.Bool(lg, "expired"); bool rf = lg != null && J.Bool(lg, "refreshable");
                string st = needs ? "\u25B2 needs authentication" : exp && !rf ? "\u2715 login expired, sign in again" : exp ? "\u25CB token expired, refreshes on use" : lg != null ? "\u2713 signed in" : "\u2713 no login needed";
                items.Add(new[] { J.Str(m, "name"), J.Str(m, "scope") + " \u00B7 " + J.Str(m, "type"), J.Str(m, "target") + "\n" + st, needs ? "w" : exp && !rf ? "b" : "g" });
            }
        }
        foreach (var sc in side.ToArray()) items.Add(sc);
        info.Text = (cur.Status == "busy" ? "● busy" : "○ " + cur.Status) + "   ·   " + queue.Length + " queued in back end   ·   screen: " +
            (readable ? screens.Count + " terminal(s) readable, " + hidden + " item(s) already shown" : "not readable (nothing hidden)");
        var nsig = string.Join("\u0001", items.Select(i => string.Join("\u0002", i)).ToArray()) + cards.Width;
        if (nsig == sig) return; sig = nsig;
        int keep = cards.VerticalScroll.Value; bool atBottom = cards.VerticalScroll.Value + cards.ClientSize.Height >= cards.VerticalScroll.Maximum - 8 || !cards.VerticalScroll.Visible;
        cards.SuspendLayout(); foreach (Control c in cards.Controls.OfType<Card>().ToArray()) { cards.Controls.Remove(c); c.Dispose(); }
        foreach (var i in items)
        {
            var col = i[3] == "t" ? T.Tool : i[3] == "c" ? T.Good : i[3] == "g" ? T.Good : i[3] == "p" ? T.Peer : i[3] == "w" ? T.Warn : i[3] == "b" ? T.Bad : T.Info;
            var card = new Card { Title = i[0], Time = i[1], Body = i[2], Accent = col, Margin = new Padding(0, 0, 0, 8) };
            card.Fit(Math.Max(300, cards.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8)); cards.Controls.Add(card);
        }
        if (items.Count == 0) { var e = new Card { Title = "Nothing waiting", Body = "Everything the session did is already on screen, or the session is idle.", Accent = T.Muted, Margin = new Padding(0) }; e.Fit(Math.Max(300, cards.ClientSize.Width - 30)); cards.Controls.Add(e); }
        cards.ResumeLayout(true);
        if (atBottom) { if (cards.Controls.Count > 0) cards.ScrollControlIntoView(cards.Controls[cards.Controls.Count - 1]); }
        else cards.AutoScrollPosition = new Point(0, keep);   // the user scrolled up to read: do not yank them back down
    }
    void RefitCards() { foreach (var c in cards.Controls.OfType<Card>()) c.Fit(Math.Max(300, cards.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8)); }

    // ---------------------------------------------------------------- the background process: this app only observes it and sends it requests
    volatile bool focusedNow;   // the window is in front, so the daemon reads usage live
    void PollState()
    {
        focusedNow = Form.ActiveForm == this && WindowState != FormWindowState.Minimized;
        if (busyAcct) return; busyAcct = true;
        Task.Factory.StartNew(() =>
        {
            var a = J.D(Wsl.Call(focusedNow ? "state --focused" : "state", null, 15000)); var key = a == null ? "" : new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(a);
            BeginInvoke((Action)(() => { busyAcct = false; if (key != lastState) { lastState = key; stats.Acct = a; if (curTab != "Chat") stats.Invalidate(); Show(a); } Toasts(a); var sc = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--scroll=")); if (sc != null && scrollTries < 8 && a != null) { scrollTries++; stats.AutoScrollPosition = new Point(0, int.Parse(sc.Substring(9))); } }));
        }).ContinueWith(t => { if (t.IsFaulted) BeginInvoke((Action)(() => busyAcct = false)); });
    }
    void Send(string request, string note)
    {
        Task.Factory.StartNew(() => Wsl.Call("request " + request, null, 15000)).ContinueWith(t => BeginInvoke((Action)(() => { stats.Note = note; PollState(); })));
    }
    void Show(Dictionary<string, object> a)
    {
        var dm = J.G(a, "daemon"); bool auto = dm == null || J.Bool(dm, "auto_switch");
        suppress = true; autoSwitch.Checked = auto; suppress = false;
        var d = J.G(a, "decision"); string act = J.Str(d, "action"); string to = J.Str(d, "to"), use = J.Str(d, "use");
        bool signing = false;   // sign-ins were removed
        bool manual = act == "wait_or_switch" || (act == "switch" && !auto) || act == "wait" || signing;
        needDecision = manual;
        b1.Visible = act == "wait_or_switch"; b2.Visible = (act == "wait_or_switch" && use != "") || (act == "switch" && !auto);
        b1.Click -= OnWait; b2.Click -= OnUse;
        if (act == "wait_or_switch")
        {
            var w = J.G(d, "wait"); var until = T.When(J.Str(w, "until"));
            decText.Text = "\u25B2 " + J.Str(d, "reason") + ". Decide:"; decText.ForeColor = T.Warn;
            b1.Text = "Wait until " + (until.HasValue ? until.Value.ToString("ddd h:mm tt") : "reset") + " for " + J.Str(w, "label"); b1.Click += OnWait;
            b2.Text = "Use " + use; b2.Tag = use; b2.Click += OnUse;
        }
        else if (act == "switch") { decText.ForeColor = T.Info; decText.Text = "Switch to " + to + " is recommended (" + J.Str(d, "reason") + "). Automatic swapping is off."; b2.Text = "Use " + to; b2.Tag = to; b2.Click += OnUse; }
        else if (act == "wait") { var u = T.When(J.Str(d, "until")); decText.ForeColor = T.Bad; decText.Text = "\u25B2 Every stored account is at or above 97%. Wait" + (u.HasValue ? " until " + u.Value.ToString("ddd h:mm tt") : "") + "."; }
        FillAccounts(a);
        ApplyUsageControls();
    }
    static double NowUnix() { return (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }
    void FillAccounts(Dictionary<string, object> a)
    {
        var names = J.A(J.G(a, "pool")).Select(o => J.Str(o, "email")).Where(x => x != "").Distinct().ToList();
        var cur = acctPick.SelectedItem;
        if (!names.SequenceEqual(acctPick.Items)) { acctPick.Items.Clear(); foreach (var n in names) acctPick.Items.Add(n); if (cur != null && names.Contains(cur)) acctPick.SelectedItem = cur; else if (names.Count > 0) acctPick.SelectedIndex = 0; }
        double age = J.Num(a, "stale_age", -1);
        acctAge.Text = age >= 0 ? "\u25B2 active numbers are " + T.Span(TimeSpan.FromSeconds(age)) + " old (that account is rate limited; the others still read)" : (focusedNow ? "\u25CF live (45 s)" : "every 2 min");
        acctAge.ForeColor = age >= 0 ? T.Warn : T.Muted;
        // Sync account on an account without a usable saved login: the daemon says so; ask the person, once, whether to open the automated sign-in
        if (askedSync != "" && offeredFor != askedSync)
            foreach (var e in J.A(J.G(a, "events")))
                if (J.Str(e, "kind") == "login_needs_permission" && J.Str(e, "detail").StartsWith(askedSync) && J.Num(e, "t", 0) >= askedSyncAt - 5)
                {
                    offeredFor = askedSync; var who = askedSync;
                    BeginInvoke((Action)(() => { if (Permit(who)) Send("add_account " + who + " confirmed", "Automated sign-in started for " + who + ": approve it in Chrome when asked."); }));
                    break;
                }
    }
    bool Permit(string email)
    {
        return MessageBox.Show(this, email == "" ? "Store the account Claude Code is signed in with now?" : "Open the automated browser sign-in for " + email + "?\n\nChrome opens and signs in; you approve it there (and solve a CAPTCHA if one appears). Nothing opens unless you press Yes.",
            "Claude Relay: allow sign-in", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }
    void UseOne()   // manual switch: the chosen account becomes the active one now, without the automatic switching logic
    {
        var em = acctPick.SelectedItem; if (string.IsNullOrEmpty(em)) return;
        Send("use " + em, "Asked the background process to use " + em + " now (a manual switch).");
    }
    void SyncOne()
    {
        var em = acctPick.SelectedItem; if (string.IsNullOrEmpty(em)) return;
        askedSync = em; askedSyncAt = NowUnix(); offeredFor = "";
        Send("resync " + em, "Reading " + em + " again now. If it has no usable saved login you will be asked before any sign-in opens.");
    }
    void AddAccount()
    {
        using (var f = new Form { Text = "Add account", Width = 640, Height = 230, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, BackColor = T.Bg })
        {
            var l = new Label { Text = "Email to add (leave empty to store the account Claude Code is signed in with):", Left = 16, Top = 12, Width = 590, Height = 56, ForeColor = T.Text, Font = T.Body };
            var tb = new TextBox { Left = 16, Top = 74, Width = 590, Font = T.Body, BackColor = T.Inset, ForeColor = T.Text, BorderStyle = BorderStyle.FixedSingle };
            var ok = new Button { Text = "Next", Left = 346, Top = 126, Width = 120, Height = 40, DialogResult = DialogResult.OK }; var no = new Button { Text = "Cancel", Left = 480, Top = 126, Width = 120, Height = 40, DialogResult = DialogResult.Cancel };
            T.Flat(ok, T.Good); T.Flat(no, T.Muted); T.DarkTitle(f); f.Controls.AddRange(new Control[] { l, tb, ok, no }); f.AcceptButton = ok; f.CancelButton = no;
            if (f.ShowDialog(this) != DialogResult.OK) return;
            var em = tb.Text.Trim();
            if (em != "" && !System.Text.RegularExpressions.Regex.IsMatch(em, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) { MessageBox.Show(this, "That is not an email address.", "Add account"); return; }
            if (!Permit(em)) return;
            Send("add_account " + (em == "" ? "" : em + " ") + "confirmed", em == "" ? "Storing the signed-in account." : "Adding " + em + ": a saved login is used if there is one; otherwise the automated sign-in opens in Chrome.");
        }
    }
    void RemoveAccount()
    {
        var em = acctPick.SelectedItem; if (string.IsNullOrEmpty(em)) return;
        if (MessageBox.Show(this, "Remove " + em + " from the stored accounts?\n\nIt is moved aside (vault/.removed), not deleted. The signed-in account cannot be removed.", "Claude Relay: remove account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Send("remove_account " + em, "Removing " + em + ".");
    }
    void OnWait(object s, EventArgs e) { Send("hold", "Waiting chosen; the background process will not swap for this situation."); }
    void OnUse(object s, EventArgs e) { Send("use " + (string)((Button)s).Tag, "Asked the background process to use " + (string)((Button)s).Tag + "."); }

    // ---------------------------------------------------------------- typing into the session
    void InputKey(object s, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; e.Handled = true; SendNow(); }
    }
    void SendNow() { var t = input.Text.TrimEnd('\r', '\n'); input.Clear(); if (t == "") Key("Enter"); else Fire(t, true); }
    void Fire(string text, bool enter)
    {
        var s = cur; if (s == null || s.Where != "local") return;
        if (btwCard.Checked && text.StartsWith("/btw ", StringComparison.OrdinalIgnoreCase)) { AskSide(s, text.Substring(5).Trim()); return; }
        var item = new Sent { Text = text, At = DateTime.Now }; sent.Add(item); sig = "";
        Task.Factory.StartNew(() =>
        {
            var r = Wsl.Call("inject " + s.Pid + (enter ? "" : " --no-enter"), text, 70000);
            BeginInvoke((Action)(() => { if (!J.Bool(r, "ok")) item.Err = J.Str(r, "error"); sig = ""; PollFast(); }));
        });
    }
    void AskSide(Sess s, string q)
    {
        if (q == "") return;
        var card = new[] { "Side question: asking a fork of the live session\u2026", DateTime.Now.ToString("h:mm:ss tt"), q, "w" }; side.Add(card); sig = "";
        Task.Factory.StartNew(() =>
        {
            var r = Wsl.Call("btw " + s.Pid, q, 190000);
            BeginInvoke((Action)(() =>
            {
                bool ok = J.Bool(r, "ok");
                card[0] = ok ? "Side answer  \u00B7  " + J.Str(r, "seconds") + " s" + (J.Str(r, "cost") != "" ? "  \u00B7  $" + J.Num(r, "cost", 0).ToString("0.00") : "") : "Side question failed";
                card[2] = q + "\n\n" + (ok ? J.Str(r, "answer") : J.Str(r, "error")); card[3] = ok ? "p" : "b"; sig = ""; PollFast();
            }));
        });
    }
    void ToggleMcp()
    {
        var s = cur; if (s == null || s.Where != "local") return;
        mcpMode = !mcpMode; sig = "";
        if (mcpMode) Task.Factory.StartNew(() => { var d = Wsl.Call("mcp " + s.Pid, null, 15000); BeginInvoke((Action)(() => { mcpData = d; sig = ""; PollFast(); })); });
        else PollFast();
    }
    void Key(string k)
    {
        var s = cur; if (s == null || s.Where != "local") return;
        string name = k == "Esc" ? "esc" : k == "↑" ? "up" : k == "↓" ? "down" : k == "←" ? "left" : k == "→" ? "right" : k.ToLowerInvariant();
        Task.Factory.StartNew(() => Wsl.Call("key " + s.Pid + " " + name, null, 20000));
    }

    public static string SelfTest()
    {
        var sb = new StringBuilder();
        Wsl.Install(); sb.AppendLine("installed");
        var l = J.A(Wsl.Call("sessions", null, 20000)); sb.AppendLine("sessions: " + l.Length + " local=" + l.Count(o => J.Str(o, "where") == "local") + " cloud=" + l.Count(o => J.Str(o, "where") == "cloud"));
        var a = J.D(Wsl.Call("state", null, 20000)); sb.AppendLine("state: daemon alive=" + J.Bool(J.G(a, "daemon"), "alive") + " age=" + J.Str(J.G(a, "daemon"), "age") + " five=" + J.Str(J.G(J.G(a, "usage"), "five_hour"), "pct") + " week=" + J.Str(J.G(J.G(a, "usage"), "weekly"), "pct") + " action=" + J.Str(J.G(a, "decision"), "action") + " traj=" + J.A(J.G(a, "trajectory")).Length + " samples=" + J.A(J.G(a, "samples")).Length + " missing=" + J.A(J.G(a, "missing")).Length);
        var sw = System.Diagnostics.Stopwatch.StartNew(); var scr = Screen.ReadAll(); sb.AppendLine("screens: " + scr.Count + " chars=" + string.Join(",", scr.Select(x => x.Length.ToString()).ToArray()) + " in " + sw.ElapsedMilliseconds + " ms");
        var me = l.FirstOrDefault(o => J.Str(o, "where") == "local");
        if (me != null) { var tk = Wsl.Call("tokens " + J.Str(me, "pid"), null, 20000); sb.AppendLine("packets: " + J.A(J.G(tk, "packets")).Length); }
        if (me != null) { var q = Wsl.Call("queue " + J.Str(me, "pid"), null, 20000); sb.AppendLine("queue: pending=" + J.A(J.G(q, "queue")).Length + " turn=" + J.A(J.G(q, "turn")).Length); }
        return sb.ToString();
    }
}

// ---------------------------------------------------------------- the commit gate screen
// Every add_commits call of every Workflow project stops here first. Nothing is recorded, judged or audited until you press Approve. The list comes from `relay.py commits` (one JSON file per held call).
class CmFile { public string Path = ""; public int Add, Del; }
class CmRow { public string Sha = "", Subject = "", Author = ""; public int Add, Del, Files; public List<CmFile> FileList = new List<CmFile>(); }
class Approval
{
    public string Uuid = "", Project = "", Session = "", Repo = "", Container = "", Desc = "", Status = "", By = "", Error = "";
    public DateTime? Created, Decided; public List<CmRow> Commits = new List<CmRow>(); public int Add, Del, Files;
    public bool Waiting { get { return Status == "pending"; } }
    public int Lines { get { return Add + Del; } }
    public static Approval From(object o)
    {
        var a = new Approval { Uuid = J.Str(o, "uuid"), Project = J.Str(J.G(o, "project"), "alias"), Repo = J.Str(o, "repo"), Container = J.Str(o, "container"), Desc = J.Str(o, "description"), Status = J.Str(o, "status"), By = J.Str(o, "decided_by") };
        a.Session = J.Str(o, "author_session") != "" ? J.Str(o, "author_session") : J.Str(o, "requested_by");
        a.Created = T.When(J.Str(o, "created_at")); a.Decided = T.When(J.Str(o, "decided_at")); a.Error = J.Str(J.G(o, "result"), "error");
        foreach (var c in J.A(J.G(o, "summary")))
        {
            var r = new CmRow { Sha = J.Str(c, "sha"), Subject = J.Str(c, "subject"), Author = J.Str(c, "author"), Add = (int)J.Num(c, "additions", 0), Del = (int)J.Num(c, "deletions", 0), Files = (int)J.Num(c, "files_total", 0) };
            foreach (var f in J.A(J.G(c, "files"))) r.FileList.Add(new CmFile { Path = J.Str(f, "path"), Add = (int)J.Num(f, "add", 0), Del = (int)J.Num(f, "del", 0) });
            a.Commits.Add(r); a.Add += r.Add; a.Del += r.Del; a.Files += r.Files;
        }
        return a;
    }
}

class CommitsView : Panel
{
    public Action<string> Act; public List<Approval> All = new List<Approval>();
    readonly List<KeyValuePair<Rectangle, string>> hits = new List<KeyValuePair<Rectangle, string>>(), fixedHits = new List<KeyValuePair<Rectangle, string>>();
    readonly HashSet<string> fStatus = new HashSet<string> { "pending" }, fProj = new HashSet<string>(), fSess = new HashSet<string>(), fRepo = new HashSet<string>(), sel = new HashSet<string>(), exp = new HashSet<string>(), filesOpen = new HashSet<string>();
    string fTime = "all", fSize = "any", sort = "new", q = ""; bool filtersOpen = true; readonly TextBox tb;
    int scroll, contentH, headH = 120; Point hp = new Point(-1, -1); const int Pad = 20;
    public CommitsView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = T.Surface2; DoubleBuffered = true;
        tb = new TextBox { Font = T.Body, BackColor = T.Inset, ForeColor = T.Text, BorderStyle = BorderStyle.FixedSingle, Width = 360 };
        tb.TextChanged += delegate { q = tb.Text.Trim().ToLowerInvariant(); scroll = 0; Invalidate(); };
        Controls.Add(tb); tb.HandleCreated += delegate { SendMessage(tb.Handle, 0x1501, new IntPtr(1), "Search subject, sha, file, session\u2026"); SendMessage(tb.Handle, 0xD3, new IntPtr(3), new IntPtr(14 | (14 << 16))); };   // 0xD3 EM_SETMARGINS: 14 px left and right, so the text starts away from the edge
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, string l);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessage")] static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    public int WaitingCount { get { return All.Count(a => a.Waiting); } }
    public void SetData(List<Approval> rows)
    {
        All = rows; sel.RemoveWhere(id => !All.Any(a => a.Uuid == id && a.Waiting)); Invalidate();
    }
    public List<Approval> SelectedWaiting() { return All.Where(a => a.Waiting && sel.Contains(a.Uuid)).ToList(); }
    public void ClearSelection() { sel.Clear(); Invalidate(); }

    // ---- filtering
    bool Keep(Approval a)
    {
        if (fStatus.Count > 0 && !fStatus.Contains(a.Status)) return false;
        if (fProj.Count > 0 && !fProj.Contains(a.Project)) return false;
        if (fSess.Count > 0 && !fSess.Contains(a.Session)) return false;
        if (fRepo.Count > 0 && !fRepo.Contains(a.Repo)) return false;
        if (fTime != "all" && a.Created.HasValue)
        {
            var age = DateTime.Now - a.Created.Value;
            if (fTime == "1h" && age.TotalHours > 1) return false;
            if (fTime == "today" && a.Created.Value.Date != DateTime.Now.Date) return false;
            if (fTime == "7d" && age.TotalDays > 7) return false;
        }
        if (fSize == "s" && a.Lines >= 50) return false;
        if (fSize == "m" && (a.Lines < 50 || a.Lines >= 500)) return false;
        if (fSize == "l" && a.Lines < 500) return false;
        if (q != "")
        {
            string hay = (a.Container + " " + a.Desc + " " + a.Project + " " + a.Session + " " + a.Repo + " " + a.Uuid).ToLowerInvariant();
            foreach (var c in a.Commits) { hay += " " + c.Sha + " " + c.Subject.ToLowerInvariant() + " " + c.Author.ToLowerInvariant(); foreach (var f in c.FileList) hay += " " + f.Path.ToLowerInvariant(); }
            foreach (var w in q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) if (!hay.Contains(w)) return false;
        }
        return true;
    }
    List<Approval> Filtered()
    {
        var l = All.Where(Keep).ToList();
        if (sort == "old") l.Sort((x, y) => Nz(x.Created).CompareTo(Nz(y.Created)));
        else if (sort == "big") l.Sort((x, y) => y.Lines.CompareTo(x.Lines));
        else l.Sort((x, y) => Nz(y.Created).CompareTo(Nz(x.Created)));
        return l;
    }
    static DateTime Nz(DateTime? d) { return d.HasValue ? d.Value : DateTime.MinValue; }
    static string Ago(DateTime? d)
    {
        if (!d.HasValue) return "";
        var s = DateTime.Now - d.Value; if (s.TotalMinutes < 1) return "just now"; if (s.TotalHours < 1) return (int)s.TotalMinutes + " min ago"; if (s.TotalDays < 1) return (int)s.TotalHours + " h ago"; return (int)s.TotalDays + " d ago";
    }
    static Color StatusColor(string s) { return s == "pending" ? T.Warn : s == "approved" ? T.Good : s == "rejected" ? T.Bad : T.Tool; }
    static string StatusWord(string s) { return s == "pending" ? "WAITING FOR YOU" : s == "approved" ? "APPROVED" : s == "rejected" ? "REJECTED" : "APPROVED, NOT RECORDED"; }
    static Color Hue(string key)
    {
        Color[] pal = { T.Info, T.Peer, T.Good, T.Tool, T.Warn, ColorTranslator.FromHtml("#7fd1c7") };
        int h = 0; foreach (char ch in key) h = (h * 31 + ch) & 0x7fffffff; return pal[h % pal.Length];
    }

    // ---- drawing helpers (content coordinates; the body scrolls under the header)
    int OY { get { return headH - scroll; } }
    Rectangle B(Rectangle r) { r.Offset(0, OY); return r; }
    void TxtB(Graphics g, string t, Font f, Rectangle r, Color c, TextFormatFlags fl) { TextRenderer.DrawText(g, t, f, B(r), c, fl | TextFormatFlags.NoPrefix); }
    void TxtH(Graphics g, string t, Font f, Rectangle r, Color c, TextFormatFlags fl) { TextRenderer.DrawText(g, t, f, r, c, fl | TextFormatFlags.NoPrefix); }
    bool Hot(Rectangle screen) { return screen.Contains(hp); }
    void Chip(Graphics g, Rectangle r, string text, bool on, Color c, string action, bool header)
    {
        bool hot = Hot(r);
        using (var path = T.Round(r, 14))
        {
            using (var b = new SolidBrush(on ? Color.FromArgb(70, c) : hot ? T.Border : T.Surface3)) g.FillPath(b, path);
            using (var pn = new Pen(on ? c : T.Border, on ? 1.6f : 1f)) g.DrawPath(pn, path);
        }
        TextRenderer.DrawText(g, text, T.Small, r, on ? T.Text : T.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        fixedHits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    /// <summary>One wrapped row of chips (label, then chips); an item with an empty action is a plain group label. Returns the y under the row.</summary>
    int ChipRow(Graphics g, bool draw, string label, List<string[]> items, int y)
    {
        int labelW = 96, x = Pad + labelW, right = Width - Pad;
        if (draw) TxtH(g, label, T.Small, new Rectangle(Pad, y, labelW, 30), T.Muted, TextFormatFlags.VerticalCenter);
        foreach (var it in items)
        {
            int w = TextRenderer.MeasureText(g, it[0], T.Small).Width + (it[1] == "" ? 12 : 30);
            if (x + w > right && x > Pad + labelW) { x = Pad + labelW; y += 36; }
            var r = new Rectangle(x, y, w, 30);
            if (draw)
            {
                if (it[1] == "") TxtH(g, it[0], T.Small, r, T.Peer, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                else Chip(g, r, it[0], it[2] == "1", it.Length > 3 ? Hue(it[3]) : T.Info, it[1], true);
            }
            x += w + 8;
        }
        return y + 38;
    }
    static string[] C(string text, string action, bool on, string hueKey) { return new[] { text, action, on ? "1" : "0", hueKey }; }
    List<string[]> Group(Func<Approval, string> key, string prefix, HashSet<string> set, string allText)
    {
        var counts = new Dictionary<string, int>(); foreach (var a in All) { string k = key(a); if (k == "") continue; int n; counts[k] = counts.TryGetValue(k, out n) ? n + 1 : 1; }
        var items = new List<string[]> { C(allText, prefix + ":*", set.Count == 0, "") };
        foreach (var kv in counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(24)) items.Add(C(kv.Key + " (" + kv.Value + ")", prefix + ":" + kv.Key, set.Contains(kv.Key), kv.Key));
        return items;
    }
    int Header(Graphics g, bool draw, int shown)
    {
        int y = 14, waiting = WaitingCount;
        if (draw) { using (var b = new SolidBrush(T.Surface2)) g.FillRectangle(b, 0, 0, Width, headH); using (var pn = new Pen(T.Border)) g.DrawLine(pn, 0, headH - 1, Width, headH - 1); }
        if (draw)
        {
            TxtH(g, "Commits", T.Lead, new Rectangle(Pad, y - 2, 180, 36), T.Text, TextFormatFlags.VerticalCenter);
            TxtH(g, waiting + " waiting for you  ·  " + shown + " shown of " + All.Count, T.Body, new Rectangle(Pad + 150, y - 2, 520, 36), waiting > 0 ? T.Warn : T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            int tbRight = Width - Pad - 130 - 18, tbW = Math.Min(380, tbRight - (Pad + 700)); tb.Width = Math.Max(160, tbW); tb.Location = new Point(tbRight - tb.Width, y); tb.Visible = tbW >= 160;
            var fb = new Rectangle(Width - Pad - 130, y, 130, 30); Chip(g, fb, filtersOpen ? "Filters ▴" : "Filters ▾", false, T.Info, "toggle:filters", true);
        }
        y += 44;
        var sels = SelectedWaiting();
        if (sels.Count > 0)
        {
            if (draw)
            {
                TxtH(g, sels.Count + " selected", T.Bold, new Rectangle(Pad, y, 150, 36), T.Text, TextFormatFlags.VerticalCenter);
                BtnH(g, new Rectangle(Pad + 150, y, 210, 36), "Approve selected ✔", T.Good, "bulk:approved"); BtnH(g, new Rectangle(Pad + 372, y, 200, 36), "Reject selected ✖", T.Bad, "bulk:rejected"); BtnH(g, new Rectangle(Pad + 584, y, 120, 36), "Clear", T.Muted, "sel:clear");
            }
            y += 46;
        }
        var statuses = new List<string[]> { C("Waiting (" + All.Count(a => a.Status == "pending") + ")", "st:pending", fStatus.Contains("pending"), "w"), C("Approved (" + All.Count(a => a.Status == "approved") + ")", "st:approved", fStatus.Contains("approved"), "a"), C("Rejected (" + All.Count(a => a.Status == "rejected") + ")", "st:rejected", fStatus.Contains("rejected"), "r"), C("Failed (" + All.Count(a => a.Status == "failed") + ")", "st:failed", fStatus.Contains("failed"), "f"), C("All", "st:*", fStatus.Count == 0, "") };
        y = ChipRow(g, draw, "Status", statuses, y);
        if (filtersOpen)
        {
            y = ChipRow(g, draw, "Project", Group(a => a.Project, "pr", fProj, "All projects"), y);
            y = ChipRow(g, draw, "Session", Group(a => a.Session, "se", fSess, "All sessions"), y);
            if (All.Select(a => a.Repo).Distinct().Count() > 1) y = ChipRow(g, draw, "Repository", Group(a => a.Repo, "rp", fRepo, "All repositories"), y);
            var more = new List<string[]> { C("When", "", false, ""), C("Any time", "tm:all", fTime == "all", ""), C("Last hour", "tm:1h", fTime == "1h", ""), C("Today", "tm:today", fTime == "today", ""), C("7 days", "tm:7d", fTime == "7d", ""),
                C("Size", "", false, ""), C("Any", "sz:any", fSize == "any", ""), C("Small <50", "sz:s", fSize == "s", ""), C("Medium", "sz:m", fSize == "m", ""), C("Large 500+", "sz:l", fSize == "l", ""),
                C("Sort", "", false, ""), C("Newest", "so:new", sort == "new", ""), C("Oldest", "so:old", sort == "old", ""), C("Largest", "so:big", sort == "big", "") };
            y = ChipRow(g, draw, "Refine", more, y);
        }
        return y + 4;
    }
    void BtnH(Graphics g, Rectangle r, string text, Color c, string action)
    {
        bool hot = Hot(r);
        using (var path = T.Round(r, 8)) { using (var b = new SolidBrush(hot ? T.Border : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(c, hot ? 2f : 1.2f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, text, T.Body, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        fixedHits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    void BtnB(Graphics g, Rectangle r, string text, Color c, string action)
    {
        var rs = B(r); bool hot = Hot(rs);
        using (var path = T.Round(rs, 8)) { using (var b = new SolidBrush(hot ? T.Border : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(c, hot ? 2f : 1.2f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, text, T.Body, rs, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        hits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    // ---- one card; draw=false only measures (the same arithmetic), so the scroll length and the paint never disagree
    int Card(Graphics g, bool draw, Approval a, int y)
    {
        int W = Width - Pad * 2, x = Pad, top = y; Color sc = StatusColor(a.Status);
        bool open = exp.Contains(a.Uuid), showFiles = filesOpen.Contains(a.Uuid); int maxRows = open ? a.Commits.Count : Math.Min(a.Commits.Count, 5);
        int h = 14 + 34 + 28 + (a.Desc != "" ? 26 : 0) + maxRows * 30 + (a.Commits.Count > maxRows ? 26 : 0);
        if (showFiles) { for (int i = 0; i < maxRows; i++) h += 26 + Math.Min(a.Commits[i].FileList.Count, 12) * 22 + (a.Commits[i].Files > 12 ? 22 : 0); }
        h += 10 + (a.Waiting ? 58 : 40) + 14;
        if (!draw) return h;
        var cr = new Rectangle(x, y, W, h - 8); var crs = B(cr);
        using (var path = T.Round(crs, 10)) using (var b = new SolidBrush(T.Surface)) g.FillPath(b, path);
        using (var pn = new Pen(sc, 4)) g.DrawLine(pn, crs.X + 2, crs.Y + 12, crs.X + 2, crs.Bottom - 12);
        int cy = y + 12, ix = x + 20;
        if (a.Waiting)
        {
            var cb = new Rectangle(ix, cy + 4, 24, 24); var cbs = B(cb); bool on = sel.Contains(a.Uuid);
            using (var path = T.Round(cbs, 5)) { using (var b = new SolidBrush(T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(on ? T.Good : T.Muted, 2)) g.DrawPath(pn, path); }
            if (on) using (var pn = new Pen(T.Good, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(pn, new[] { new PointF(cbs.X + 5, cbs.Y + 12), new PointF(cbs.X + 10, cbs.Y + 17), new PointF(cbs.X + 19, cbs.Y + 7) });
            hits.Add(new KeyValuePair<Rectangle, string>(cb, "ck:" + a.Uuid)); ix += 36;
        }
        TxtB(g, a.Container, T.Bold, new Rectangle(ix, cy, W - (ix - x) - 250, 32), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TxtB(g, StatusWord(a.Status), T.Small, new Rectangle(x + W - 250, cy, 234, 32), sc, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        cy += 34;
        TxtB(g, a.Project, T.Small, new Rectangle(ix, cy, 240, 26), Hue(a.Project), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TxtB(g, a.Session + "  ·  " + a.Repo + "  ·  " + Ago(a.Created) + (a.Created.HasValue ? "  (" + a.Created.Value.ToString("MMM d, h:mm tt") + ")" : "") + "  ·  " + a.Commits.Count + " commit" + (a.Commits.Count == 1 ? "" : "s") + "  ·  +" + a.Add + " −" + a.Del + "  ·  " + a.Files + " file" + (a.Files == 1 ? "" : "s"),
            T.Small, new Rectangle(ix + 250, cy, W - (ix - x) - 266, 26), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        cy += 28;
        if (a.Desc != "") { TxtB(g, a.Desc, T.Small, new Rectangle(ix, cy, W - (ix - x) - 20, 24), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis); cy += 26; }
        for (int i = 0; i < maxRows; i++)
        {
            var c = a.Commits[i]; int bw = 90; double tot = Math.Max(1, c.Add + c.Del);
            TxtB(g, c.Sha.Substring(0, Math.Min(7, c.Sha.Length)), T.Mono, new Rectangle(ix, cy, 90, 28), T.Info, TextFormatFlags.VerticalCenter);
            var vb = new Rectangle(ix + 92, cy + 2, 58, 24); var vbs = B(vb); bool vhot = Hot(vbs);
            using (var path = T.Round(vbs, 12)) { using (var b = new SolidBrush(vhot ? Color.FromArgb(70, T.Info) : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(T.Info, vhot ? 1.8f : 1f)) g.DrawPath(pn, path); }
            TextRenderer.DrawText(g, "View", T.Small, vbs, T.Info, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            hits.Add(new KeyValuePair<Rectangle, string>(vb, "view:" + a.Project + ":" + a.Repo + ":" + c.Sha));
            TxtB(g, c.Subject == "" ? "(no message)" : c.Subject, T.Body, new Rectangle(ix + 158, cy, W - (ix - x) - 158 - 330, 28), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TxtB(g, c.Author, T.Small, new Rectangle(x + W - 330, cy, 110, 28), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            var bar = B(new Rectangle(x + W - 214, cy + 10, bw, 8)); int aw = (int)(bw * (c.Add / tot));
            using (var b = new SolidBrush(T.Bad)) g.FillRectangle(b, bar); using (var b = new SolidBrush(T.Good)) g.FillRectangle(b, bar.X, bar.Y, aw, bar.Height);
            TxtB(g, "+" + c.Add + " −" + c.Del, T.Small, new Rectangle(x + W - 116, cy, 100, 28), T.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            cy += 30;
            if (showFiles)
            {
                TxtB(g, c.Files + " file" + (c.Files == 1 ? "" : "s") + " of " + c.Sha.Substring(0, Math.Min(7, c.Sha.Length)), T.Small, new Rectangle(ix + 96, cy, W, 24), T.Peer, TextFormatFlags.VerticalCenter); cy += 26;
                foreach (var f in c.FileList.Take(12))
                {
                    TxtB(g, f.Path, T.Mono, new Rectangle(ix + 110, cy, W - (ix - x) - 300, 22), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    TxtB(g, "+" + f.Add + " −" + f.Del, T.Small, new Rectangle(x + W - 200, cy, 184, 22), T.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter); cy += 22;
                }
                if (c.Files > 12) { TxtB(g, "+" + (c.Files - 12) + " more files", T.Small, new Rectangle(ix + 110, cy, 400, 22), T.Muted, TextFormatFlags.VerticalCenter); cy += 22; }
            }
        }
        if (a.Commits.Count > maxRows) { var mr = new Rectangle(ix + 96, cy, 400, 24); TxtB(g, "+" + (a.Commits.Count - maxRows) + " more commits ▾", T.Small, mr, T.Info, TextFormatFlags.VerticalCenter); hits.Add(new KeyValuePair<Rectangle, string>(mr, "ex:" + a.Uuid)); cy += 26; }
        cy += 10;
        var fr = new Rectangle(ix, cy + 6, 140, 34); TxtB(g, showFiles ? "Files ▴" : "Files ▾", T.Body, fr, T.Info, TextFormatFlags.VerticalCenter); hits.Add(new KeyValuePair<Rectangle, string>(fr, "fl:" + a.Uuid));
        if (a.Waiting)
        {
            BtnB(g, new Rectangle(x + W - 16 - 170 - 16 - 190, cy, 190, 42), "Approve ✔", T.Good, "decide:" + a.Uuid + ":approved");
            BtnB(g, new Rectangle(x + W - 16 - 170, cy, 170, 42), "Reject ✖", T.Bad, "decide:" + a.Uuid + ":rejected");
        }
        else
        {
            string note = (a.By != "" ? a.By : "the human") + "  ·  " + Ago(a.Decided) + (a.Status == "approved" ? "  ·  recorded and gated by the server" : a.Status == "rejected" ? "  ·  dropped; the session was told" : "  ·  " + (a.Error != "" ? a.Error : "the recording failed"));
            TxtB(g, note, T.Small, new Rectangle(ix + 150, cy + 4, W - (ix - x) - 170, 32), a.Status == "failed" ? T.Tool : T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        return h;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Surface2); hits.Clear(); fixedHits.Clear();
        var list = Filtered(); headH = Header(g, false, list.Count);
        int y = Pad;
        if (list.Count == 0)
        {
            TxtB(g, All.Count == 0 ? "No commit has been held yet." : "No commit matches these filters.", T.Lead, new Rectangle(Pad, y + 20, Width - Pad * 2, 36), T.Text, TextFormatFlags.Left);
            TxtB(g, All.Count == 0 ? "Every add_commits call of every Workflow project now stops here first. Nothing is recorded, judged or audited until you press Approve; Reject drops it and the session is told." : "Clear a filter chip above, or press All under Status.", T.Body, new Rectangle(Pad, y + 64, Math.Min(900, Width - Pad * 2), 90), T.Muted, TextFormatFlags.WordBreak);
            y += 170;
        }
        foreach (var a in list) y += Card(g, true, a, y);
        contentH = y + Pad; if (scroll > Math.Max(0, contentH - (Height - headH))) scroll = Math.Max(0, contentH - (Height - headH));
        Header(g, true, list.Count);
    }
    protected override void OnMouseWheel(MouseEventArgs e) { SetScroll(scroll - Math.Sign(e.Delta) * 90); }
    void SetScroll(int v) { int max = Math.Max(0, contentH - (Height - headH)); v = Math.Max(0, Math.Min(max, v)); if (v != scroll) { scroll = v; Invalidate(); } }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); hp = e.Location; var c = new Point(e.X, e.Y - headH + scroll);
        Cursor = (e.Y < headH ? fixedHits.Any(h => h.Key.Contains(e.Location)) : hits.Any(h => h.Key.Contains(c))) ? Cursors.Hand : Cursors.Default; Invalidate();
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hp = new Point(-1, -1); Invalidate(); }
    static void Toggle(HashSet<string> set, string v) { if (v == "*") { set.Clear(); return; } if (!set.Remove(v)) set.Add(v); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e); string a = null;
        if (e.Y < headH) { for (int i = fixedHits.Count - 1; i >= 0; i--) if (fixedHits[i].Key.Contains(e.Location)) { a = fixedHits[i].Value; break; } }
        else { var c = new Point(e.X, e.Y - headH + scroll); for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(c)) { a = hits[i].Value; break; } }
        if (a == null) return;
        int k = a.IndexOf(':'); string how = k < 0 ? a : a.Substring(0, k), v = k < 0 ? "" : a.Substring(k + 1);
        switch (how)
        {
            case "st": Toggle(fStatus, v); break; case "pr": Toggle(fProj, v); break; case "se": Toggle(fSess, v); break; case "rp": Toggle(fRepo, v); break;
            case "tm": fTime = v; break; case "sz": fSize = v; break; case "so": sort = v; break; case "toggle": filtersOpen = !filtersOpen; break;
            case "ck": if (!sel.Remove(v)) sel.Add(v); break; case "ex": if (!exp.Remove(v)) exp.Add(v); break; case "fl": if (!filesOpen.Remove(v)) filesOpen.Add(v); break; case "sel": sel.Clear(); break;
            default: if (Act != null) Act(a); return;
        }
        if (how != "ck" && how != "ex" && how != "fl") scroll = 0; Invalidate();
    }
}

// ---------------------------------------------------------------- Claude communication, redrawn
// A constellation of the running Claude sessions around YOU: a green ring is auto-accept, an amber ring is HELD (each message it sends waits for you). A waiting message travels as a small
// envelope from its sender towards YOU and stops at the gate. Click a session to flip its tick. Below: the waiting messages, a switch per session, and the Worker permissions.
class CommView : Panel
{
    public Dictionary<string, object> Data; public Action<string> Act;
    readonly List<KeyValuePair<Rectangle, string>> hits = new List<KeyValuePair<Rectangle, string>>(), tips = new List<KeyValuePair<Rectangle, string>>();
    readonly ToolTip tip = new ToolTip { InitialDelay = 200, ReshowDelay = 100 }; readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 45 };
    int scroll, contentH; Point hp = new Point(-1, -1); string lastTip = ""; double phase; bool animating; Rectangle consRect = Rectangle.Empty; const int Pad = 24;
    public CommView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = T.Bg; DoubleBuffered = true;
        anim.Tick += delegate { if (!Visible || !animating) return; phase = (phase + 0.014) % 1.0; if (!consRect.IsEmpty) { var r = consRect; r.Offset(0, -scroll); Invalidate(r); } };
        anim.Start();
    }
    protected override void Dispose(bool disposing) { if (disposing) anim.Dispose(); base.Dispose(disposing); }
    static string Sid(string s) { return s.Substring(0, Math.Min(8, s.Length)); }
    static string Base(string n) { return Regex.Replace(n ?? "", @" \(\d+\)$", "").Trim().ToLowerInvariant(); }
    Rectangle S(Rectangle r) { r.Offset(0, -scroll); return r; }
    void Txt(Graphics g, string t, Font f, Rectangle r, Color c, TextFormatFlags fl) { TextRenderer.DrawText(g, t, f, S(r), c, fl | TextFormatFlags.NoPrefix); }
    void Btn(Graphics g, Rectangle r, string text, Color c, string action)
    {
        var rs = S(r); bool hot = rs.Contains(hp);
        using (var path = T.Round(rs, 10)) { using (var b = new SolidBrush(hot ? Color.FromArgb(60, c) : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(c, hot ? 2f : 1.2f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, text, T.Body, rs, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        hits.Add(new KeyValuePair<Rectangle, string>(r, action));
    }
    void Card(Graphics g, Rectangle r, Color accent)
    {
        var rs = S(r); using (var path = T.Round(rs, 12)) { using (var b = new LinearGradientBrush(rs, T.Surface, T.Surface2, 90f)) g.FillPath(b, path); using (var pn = new Pen(T.Border)) g.DrawPath(pn, path); }
        using (var pn = new Pen(accent, 4)) g.DrawLine(pn, rs.X + 3, rs.Y + 14, rs.X + 3, rs.Bottom - 14);
    }
    void Tile(Graphics g, Rectangle r, string label, string value, Color c, string sub)
    {
        var rs = S(r); using (var path = T.Round(rs, 12)) { using (var b = new LinearGradientBrush(rs, Color.FromArgb(46, c), T.Surface, 90f)) g.FillPath(b, path); using (var pn = new Pen(Color.FromArgb(120, c), 1.2f)) g.DrawPath(pn, path); }
        TextRenderer.DrawText(g, value, T.Big, new Rectangle(rs.X + 16, rs.Y + 6, rs.Width - 24, 56), c, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, label, T.Bold, new Rectangle(rs.X + 18, rs.Y + 62, rs.Width - 24, 24), T.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, sub, T.Small, new Rectangle(rs.X + 18, rs.Y + 86, rs.Width - 24, 22), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
    void Switch(Graphics g, Rectangle r, bool on, Color c)
    {
        var rs = S(r); using (var path = T.Round(rs, rs.Height / 2)) { using (var b = new SolidBrush(on ? Color.FromArgb(120, c) : T.Surface3)) g.FillPath(b, path); using (var pn = new Pen(on ? c : T.Muted, 1.5f)) g.DrawPath(pn, path); }
        int d = rs.Height - 8, kx = on ? rs.Right - d - 4 : rs.X + 4; using (var b = new SolidBrush(on ? c : T.Muted)) g.FillEllipse(b, kx, rs.Y + 4, d, d);
    }
    static PointF Lerp(PointF a, PointF b, double t) { return new PointF((float)(a.X + (b.X - a.X) * t), (float)(a.Y + (b.Y - a.Y) * t)); }
    protected override void OnMouseWheel(MouseEventArgs e) { SetScroll(scroll - Math.Sign(e.Delta) * 90); }
    void SetScroll(int v) { int max = Math.Max(0, contentH - Height); v = Math.Max(0, Math.Min(max, v)); if (v != scroll) { scroll = v; Invalidate(); } }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); hp = e.Location; var c = new Point(e.X, e.Y + scroll); Cursor = hits.Any(h => h.Key.Contains(c)) ? Cursors.Hand : Cursors.Default;
        string t = ""; foreach (var h in tips) if (h.Key.Contains(c)) { t = h.Value; break; }
        if (t != lastTip) { lastTip = t; tip.SetToolTip(this, t); } Invalidate();
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hp = new Point(-1, -1); Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e); var c = new Point(e.X, e.Y + scroll);
        for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(c)) { if (Act != null) Act(hits[i].Value); return; }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(T.Bg); hits.Clear(); tips.Clear();
        int W = Width - Pad * 2, x = Pad, y = Pad;
        if (Data == null) { Txt(g, "Reading the harness…", T.Body, new Rectangle(x, y, W, 30), T.Muted, TextFormatFlags.Left); return; }
        var pend = J.A(J.G(J.G(Data, "requests"), "pending")); var msgs = pend.Where(r => J.Str(r, "kind") == "message").ToArray(); var perms = pend.Where(r => J.Str(r, "kind") == "worker_permission").ToArray();
        object agl = Data.ContainsKey("messages") ? Data["messages"] : null; var agents = J.A(agl); object wl = Data.ContainsKey("workers") ? Data["workers"] : null; var granted = J.A(wl);
        int nHeld = agents.Count(a => J.G(a, "held") is bool && (bool)J.G(a, "held")), nAuto = agents.Length - nHeld;
        animating = msgs.Length > 0 || nHeld > 0;
        // hero
        Txt(g, "Claude communication", T.Head, new Rectangle(x, y, W, 40), T.Text, TextFormatFlags.VerticalCenter); y += 44;
        Txt(g, "Every message one Claude session sends to another passes through you. A session starts on auto-accept; untick it and each message it sends waits for your decision.", T.Body, new Rectangle(x, y, Math.Min(W, 1100), 52), T.Muted, TextFormatFlags.WordBreak); y += 62;
        int tw = (W - 3 * 14) / 4;
        Tile(g, new Rectangle(x, y, tw, 116), "Messages waiting", msgs.Length.ToString(), msgs.Length > 0 ? T.Warn : T.Good, msgs.Length > 0 ? "Accept or Reject below" : "nothing is held");
        Tile(g, new Rectangle(x + (tw + 14), y, tw, 116), "Auto-accept", nAuto.ToString(), T.Good, "sessions that talk freely");
        Tile(g, new Rectangle(x + 2 * (tw + 14), y, tw, 116), "Held for you", nHeld.ToString(), nHeld > 0 ? T.Warn : T.Muted, "messages wait for your OK");
        Tile(g, new Rectangle(x + 3 * (tw + 14), y, tw, 116), "Worker permissions", granted.Length.ToString(), T.Peer, perms.Length + " waiting for you");
        y += 134;
        // the constellation
        int ch = 440; consRect = new Rectangle(x, y, W, ch); var cr = S(consRect);
        using (var path = T.Round(cr, 14)) { using (var b = new LinearGradientBrush(cr, T.Surface, T.Inset, 90f)) g.FillPath(b, path); using (var pn = new Pen(T.Border)) g.DrawPath(pn, path); }
        var ctr = new PointF(cr.X + cr.Width / 2f, cr.Y + ch / 2f); var old = g.Clip; g.SetClip(cr);
        for (int k = 1; k <= 3; k++) using (var pn = new Pen(Color.FromArgb(22, 255, 255, 255), 1)) g.DrawEllipse(pn, ctr.X - k * 130, ctr.Y - k * 52, k * 260, k * 104);
        int n = agents.Length; var pos = new Dictionary<string, PointF>(); var order = new List<object>(agents);
        for (int i = 0; i < n; i++)
        {
            double ang = -Math.PI / 2 + i * 2 * Math.PI / Math.Max(1, n); float rx = Math.Min(W * 0.36f, 520f), ry = 120f;
            var p = new PointF(ctr.X + (float)Math.Cos(ang) * rx, ctr.Y + (float)Math.Sin(ang) * ry); string sid = J.Str(order[i], "session"); pos[sid] = p;
            bool held = J.G(order[i], "held") is bool && (bool)J.G(order[i], "held"); bool alive = !(J.G(order[i], "live") is bool) || (bool)J.G(order[i], "live"); Color rc = held ? T.Warn : T.Good;
            using (var pn = new Pen(Color.FromArgb(held ? 150 : 60, rc), held ? 2.6f : 1.4f)) g.DrawLine(pn, p, ctr);
            if (held) for (int d = 0; d < 3; d++) { var q = Lerp(p, ctr, (phase + d / 3.0) % 1.0); using (var b = new SolidBrush(Color.FromArgb(220, T.Warn))) g.FillEllipse(b, q.X - 3.5f, q.Y - 3.5f, 7, 7); }
        }
        // waiting messages: an envelope from the sender towards YOU, stopping short of the gate
        foreach (var m in msgs)
        {
            string sn = Base(J.Str(m, "sender")); PointF sp = ctr; bool found = false;
            for (int i = 0; i < n; i++) if (Base(J.Str(order[i], "name")) == sn || (sn != "" && J.Str(order[i], "session").StartsWith(sn))) { sp = pos[J.Str(order[i], "session")]; found = true; break; }
            var q = found ? Lerp(sp, ctr, 0.18 + 0.62 * ((phase * 1.0) % 1.0)) : new PointF(ctr.X + (float)Math.Cos(phase * 6.28) * 60, ctr.Y + (float)Math.Sin(phase * 6.28) * 38);
            var env = new RectangleF(q.X - 11, q.Y - 8, 22, 16); using (var b = new SolidBrush(T.Peer)) g.FillRectangle(b, env);
            using (var pn = new Pen(T.Bg, 1.6f)) g.DrawLines(pn, new[] { new PointF(env.X, env.Y), new PointF(q.X, q.Y + 2), new PointF(env.Right, env.Y) });
        }
        for (int i = 0; i < n; i++)
        {
            string sid = J.Str(order[i], "session"), nm = J.Str(order[i], "name"); var p = pos[sid]; bool held = J.G(order[i], "held") is bool && (bool)J.G(order[i], "held"); bool alive = !(J.G(order[i], "live") is bool) || (bool)J.G(order[i], "live"); Color rc = held ? T.Warn : T.Good;
            var cb = new RectangleF(p.X - 28, p.Y - 28, 56, 56); bool hot = cb.Contains(hp);
            using (var b = new SolidBrush(Color.FromArgb(hot ? 70 : 34, rc))) g.FillEllipse(b, p.X - 36, p.Y - 36, 72, 72);
            using (var b = new SolidBrush(T.Surface3)) g.FillEllipse(b, cb); using (var pn = new Pen(rc, 3f) { DashStyle = alive ? DashStyle.Solid : DashStyle.Dash }) g.DrawEllipse(pn, cb);
            string ini = nm.Length >= 2 ? nm.Substring(0, 2).ToUpperInvariant() : (nm == "" ? "??" : nm.ToUpperInvariant()); TextRenderer.DrawText(g, ini, T.Bold, Rectangle.Round(cb), T.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            float ly = p.Y < ctr.Y - 30 ? p.Y - 28 - 48 : p.Y + 32;   // a session above YOU is labelled above its circle, so the label never covers YOU
            TextRenderer.DrawText(g, nm != "" ? nm : "session", T.Small, new Rectangle((int)p.X - 110, (int)ly, 220, 22), T.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, held ? "held for you" : "auto-accept", T.Small, new Rectangle((int)p.X - 110, (int)ly + 22, 220, 22), held ? T.Warn : T.Good, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            var hit = Rectangle.Round(new RectangleF(p.X - 60, Math.Min(p.Y - 40, ly), 120, Math.Abs(ly - p.Y) + 70)); hit.Offset(0, scroll);
            hits.Add(new KeyValuePair<Rectangle, string>(hit, "terminal:messages " + (held ? "auto " : "hold ") + sid));
            tips.Add(new KeyValuePair<Rectangle, string>(hit, (nm != "" ? nm : "session") + " (" + Sid(sid) + ")" + (alive ? "" : ", not running") + ": " + (held ? "click to auto-accept its messages again" : "click to hold its messages for your approval") + " (asks your sudo password in a terminal)"));
        }
        // YOU
        using (var b = new SolidBrush(Color.FromArgb(40, T.Peer))) g.FillEllipse(b, ctr.X - 52, ctr.Y - 52, 104, 104);
        using (var b = new SolidBrush(Color.FromArgb(70, T.Peer))) g.FillEllipse(b, ctr.X - 42, ctr.Y - 42, 84, 84);
        using (var b = new SolidBrush(T.Surface)) g.FillEllipse(b, ctr.X - 34, ctr.Y - 34, 68, 68); using (var pn = new Pen(T.Peer, 3f)) g.DrawEllipse(pn, ctr.X - 34, ctr.Y - 34, 68, 68);
        TextRenderer.DrawText(g, "YOU", T.Bold, new Rectangle((int)ctr.X - 34, (int)ctr.Y - 34, 68, 68), T.Peer, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        if (n == 0) TextRenderer.DrawText(g, agl == null ? "The harness has no 'messages' command yet: apply the CODE grant 'Revert grants and approve session messages' first." : "No Claude session is running.", T.Body, new Rectangle(cr.X + 40, cr.Bottom - 70, cr.Width - 80, 40), agl == null ? T.Warn : T.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, "green ring = auto-accept   ·   amber ring = held for you   ·   envelope = a message waiting   ·   click a session to flip it", T.Small, new Rectangle(cr.X + 16, cr.Bottom - 32, cr.Width - 32, 22), T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        g.Clip = old; y += ch + 26;
        // waiting messages
        Txt(g, "MESSAGES WAITING FOR YOU  (" + msgs.Length + ")", T.Small, new Rectangle(x, y, W, 26), T.Warn, TextFormatFlags.VerticalCenter); y += 34;
        foreach (var r in msgs)
        {
            string mid = J.Str(r, "id"), mtx = J.Str(r, "message") != "" ? J.Str(r, "message") : J.Str(r, "reason"), route = J.Str(r, "route"); bool deliver = J.Str(r, "deliver") != "";
            var when = T.When(DateTimeOffset.FromUnixTimeSeconds((long)J.Num(r, "ts", 0)).UtcDateTime.ToString("o"));
            int tx = W - 48, th = Math.Min(150, TextRenderer.MeasureText(g, mtx, T.Body, new Size(tx, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height);
            var rc = new Rectangle(x, y, W, 24 + 38 + 30 + th + 20 + 42 + 22); Card(g, rc, T.Peer);
            Txt(g, J.Str(r, "sender"), T.Bold, new Rectangle(x + 22, y + 16, W / 2 - 60, 34), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, "✉  →", T.Bold, new Rectangle(x + W / 2 - 40, y + 16, 80, 34), T.Peer, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            Txt(g, J.Str(r, "to"), T.Bold, new Rectangle(x + W / 2 + 50, y + 16, W / 2 - 80, 34), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, route + "  ·  asked " + (when.HasValue ? when.Value.ToString("h:mm tt") : "?") + "  ·  request " + mid + "  ·  " + (deliver ? "Accept: Claude Relay delivers it" : "Accept: the sender repeats the call once"), T.Small, new Rectangle(x + 22, y + 52, W - 44, 24), T.Muted, TextFormatFlags.EndEllipsis);
            Txt(g, mtx, T.Body, new Rectangle(x + 24, y + 84, tx, th + 4), T.Text, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            int by = y + rc.Height - 22 - 42; Btn(g, new Rectangle(x + 22, by, 200, 42), "Accept \U0001F512", T.Good, "terminal:grants decide"); Btn(g, new Rectangle(x + 236, by, 160, 42), "Reject", T.Bad, "quiet:grants decide " + mid + " rejected");
            tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(x + 22, by, 200, 42), "Opens a grant session in a terminal: your sudo password, then g for this request"));
            y += rc.Height + 12;
        }
        if (msgs.Length == 0) { Txt(g, "No message is waiting. Held sessions send their messages here first.", T.Body, new Rectangle(x, y, W, 30), T.Muted, TextFormatFlags.VerticalCenter); y += 44; }
        y += 14;
        // switches
        Txt(g, "SESSIONS  ·  switch on = auto-accept", T.Small, new Rectangle(x, y, W, 26), T.Peer, TextFormatFlags.VerticalCenter); y += 34;
        foreach (var ag in agents)
        {
            string sid = J.Str(ag, "session"), nm = J.Str(ag, "name"); bool held = J.G(ag, "held") is bool && (bool)J.G(ag, "held"), alive = !(J.G(ag, "live") is bool) || (bool)J.G(ag, "live");
            var rr = new Rectangle(x, y, W, 56); Card(g, rr, held ? T.Warn : T.Good);
            Txt(g, (nm != "" ? nm : "session") + "   " + Sid(sid) + (alive ? "" : "   ·  not running"), T.Body, new Rectangle(x + 24, y, W - 380, 56), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, held ? "HELD: each message waits for you" : "auto-accept", T.Small, new Rectangle(x + W - 330, y, 230, 56), held ? T.Warn : T.Good, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            Switch(g, new Rectangle(x + W - 84, y + 13, 62, 30), !held, T.Good);
            var hit = new Rectangle(x, y, W, 56); hits.Add(new KeyValuePair<Rectangle, string>(hit, "terminal:messages " + (held ? "auto " : "hold ") + sid));
            tips.Add(new KeyValuePair<Rectangle, string>(hit, held ? "Click to auto-accept this session's messages again (asks your sudo password in a terminal)" : "Click to hold this session's messages for your approval (asks your sudo password in a terminal)"));
            y += 64;
        }
        y += 20;
        // worker permissions
        Txt(g, "WORKER PERMISSIONS", T.Small, new Rectangle(x, y, W, 26), T.Peer, TextFormatFlags.VerticalCenter); y += 30;
        Txt(g, "A Workflow project's Creator asks for one permission (one tool class) of one Worker session. Only you grant or revoke it; the Creator cannot.", T.Body, new Rectangle(x, y, Math.Min(W, 1100), 52), T.Muted, TextFormatFlags.WordBreak); y += 58;
        Txt(g, "WAITING FOR YOU  (" + perms.Length + ")", T.Small, new Rectangle(x, y, W, 26), T.Warn, TextFormatFlags.VerticalCenter); y += 34;
        foreach (var r in perms)
        {
            string rid = J.Str(r, "id"), rsn = J.Str(r, "reason") != "" ? J.Str(r, "reason") : "(no reason given)", cls = J.Str(r, "permission"), ses = J.Str(r, "session");
            var asked = T.When(DateTimeOffset.FromUnixTimeSeconds((long)J.Num(r, "ts", 0)).UtcDateTime.ToString("o"));
            int tx = W - 48, rh = TextRenderer.MeasureText(g, rsn, T.Body, new Size(tx, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            var rc = new Rectangle(x, y, W, 16 + 34 + 28 + rh + 20 + 42 + 22); Card(g, rc, T.Peer);
            Txt(g, J.Str(r, "alias") + "  ·  session " + Sid(ses), T.Bold, new Rectangle(x + 22, y + 14, W - 300, 34), T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, cls.ToUpper() + " TOOLS", T.Small, new Rectangle(x + W - 260, y + 14, 240, 34), T.Peer, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            Txt(g, "asked " + (asked.HasValue ? asked.Value.ToString("h:mm tt") : "?") + "  ·  request " + rid + "  ·  lasts until you revoke it", T.Small, new Rectangle(x + 22, y + 50, W - 44, 24), T.Muted, TextFormatFlags.EndEllipsis);
            Txt(g, rsn, T.Body, new Rectangle(x + 24, y + 78, tx, rh + 4), T.Text, TextFormatFlags.WordBreak);
            int by = y + rc.Height - 22 - 42; Btn(g, new Rectangle(x + 22, by, 200, 42), "Grant \U0001F512", T.Good, "terminal:grants decide"); Btn(g, new Rectangle(x + 236, by, 160, 42), "Reject", T.Bad, "quiet:grants decide " + rid + " rejected");
            tips.Add(new KeyValuePair<Rectangle, string>(new Rectangle(x + 22, by, 200, 42), "Opens a grant session in a terminal: your sudo password, then g for this request"));
            y += rc.Height + 12;
        }
        if (perms.Length == 0) { Txt(g, "Nothing is waiting for you.", T.Body, new Rectangle(x, y, W, 30), T.Muted, TextFormatFlags.VerticalCenter); y += 44; }
        y += 10; Txt(g, "GRANTED  (" + granted.Length + ")", T.Small, new Rectangle(x, y, W, 26), T.Good, TextFormatFlags.VerticalCenter); y += 34;
        if (wl == null) { Txt(g, "The harness has no 'workers' command yet: apply the CODE grant 'Worker permissions' first.", T.Body, new Rectangle(x, y, W, 52), T.Warn, TextFormatFlags.WordBreak); y += 56; }
        foreach (var p in granted)
        {
            string proj = J.Str(p, "project"), ses = J.Str(p, "session"), cls = J.Str(p, "class"), al = J.Str(p, "alias") != "" ? J.Str(p, "alias") : Sid(proj); bool trusted = J.G(p, "trusted") is bool && (bool)J.G(p, "trusted");
            var rr = new Rectangle(x, y, W, 60); Card(g, rr, trusted ? T.Good : T.Bad);
            Txt(g, al + "  ·  session " + Sid(ses) + "  ·  " + cls + (trusted ? "" : "  ·  UNTRUSTED (not root-owned): ignored"), T.Body, new Rectangle(x + 24, y, W - 520, 60), trusted ? T.Text : T.Bad, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Txt(g, "since " + J.Str(p, "granted_at"), T.Small, new Rectangle(x + W - 480, y, 290, 60), T.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            Btn(g, new Rectangle(x + W - 22 - 160, y + 9, 160, 42), "Revoke \U0001F512", T.Bad, "terminal:workers revoke " + proj + "/" + ses + "/" + cls);
            y += 70;
        }
        if (wl != null && granted.Length == 0) { Txt(g, "No Worker holds a permission.", T.Body, new Rectangle(x, y, W, 30), T.Muted, TextFormatFlags.VerticalCenter); y += 44; }
        contentH = y + Pad; if (scroll > Math.Max(0, contentH - Height)) scroll = Math.Max(0, contentH - Height);
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest")
        {
            string outp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.txt");
            try { File.WriteAllText(outp, MainForm.SelfTest()); } catch (Exception e) { File.WriteAllText(outp, "FAILED " + e); }
            return;
        }
        // an EVENT from another process: `ClaudeRelay.exe --event requests` tells the running app and exits
        if (args.Length >= 2 && args[0] == "--event")
        {
            try { using (var c = new NamedPipeClientStream(".", "ClaudeRelay.events", PipeDirection.Out)) { c.Connect(1500); using (var w = new StreamWriter(c)) { w.WriteLine(args[1]); w.Flush(); } } } catch { }
            return;
        }
        // development: `ClaudeRelay.exe --demo-shot=DIR` paints the Commits and Claude communication screens with sample data into PNG files (no window, no WSL), then exits
        foreach (var a in args) if (a.StartsWith("--demo-shot="))
        {
            string dir = a.Substring("--demo-shot=".Length); Directory.CreateDirectory(dir); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            string iso1 = DateTime.UtcNow.AddMinutes(-3).ToString("o"), iso2 = DateTime.UtcNow.AddHours(-2).ToString("o"), iso3 = DateTime.UtcNow.AddDays(-1).ToString("o");
            Func<string, string, string, string, string, string, string, string> ap = (uuid, proj, sess, status, container, at, decided) =>
                "{\"uuid\":\"" + uuid + "\",\"project\":{\"alias\":\"" + proj + "\"},\"repo\":\"app\",\"container\":\"" + container + "\",\"description\":\"Checkout flow, step 2 of 3\",\"author_session\":\"" + sess + "\",\"status\":\"" + status + "\",\"created_at\":\"" + at + "\",\"decided_at\":" + (decided == "" ? "null" : "\"" + decided + "\"") + ",\"decided_by\":\"human (Claude Relay)\",\"result\":{" + (status == "failed" ? "\"error\":\"the sha is not reachable from main\"" : "") + "},\"summary\":["
                + "{\"sha\":\"7a37e3c317e82c294f2a2dd4e84db6b70de1c346\",\"subject\":\"Add the payment form and its validation\",\"author\":\"Coder A\",\"additions\":182,\"deletions\":14,\"files_total\":3,\"files\":[{\"path\":\"src/checkout/payment.ts\",\"add\":120,\"del\":9},{\"path\":\"src/checkout/validate.ts\",\"add\":52,\"del\":5},{\"path\":\"tests/payment.test.ts\",\"add\":10,\"del\":0}]},"
                + "{\"sha\":\"c04ed24aa11f0c1d2e3f4a5b6c7d8e9f00112233\",\"subject\":\"Wire the form to the order API\",\"author\":\"Coder A\",\"additions\":64,\"deletions\":3,\"files_total\":2,\"files\":[{\"path\":\"src/checkout/api.ts\",\"add\":60,\"del\":3},{\"path\":\"src/checkout/index.ts\",\"add\":4,\"del\":0}]}]}";
            string json = "{\"ok\":true,\"approvals\":[" + string.Join(",", new[] {
                ap("11111111-1111-4111-8111-111111111111", "payments-demo", "coder-a", "pending", "Payment form", iso1, ""),
                ap("22222222-2222-4222-8222-222222222222", "web-shop", "coder-c", "pending", "Rule sets overlay", iso2, ""),
                ap("33333333-3333-4333-8333-333333333333", "payments-demo", "coder-b", "approved", "Order API", iso3, iso3),
                ap("44444444-4444-4444-8444-444444444444", "ops-tools", "coder-a", "rejected", "Runner script", iso3, iso3),
                ap("55555555-5555-4555-8555-555555555555", "payments-demo", "coder-b", "failed", "Cart totals", iso3, iso3) }) + "]}";
            var cv = new CommitsView { Width = 1500, Height = 1000 }; var rows = new List<Approval>(); foreach (var o in J.A(J.G(J.Parse(json), "approvals"))) rows.Add(Approval.From(o)); cv.SetData(rows);
            cv.CreateControl(); using (var bmp = new Bitmap(cv.Width, cv.Height)) { cv.DrawToBitmap(bmp, new Rectangle(0, 0, cv.Width, cv.Height)); bmp.Save(Path.Combine(dir, "commits.png")); }
            cv.Width = 1180; cv.Height = 420; using (var bmp = new Bitmap(cv.Width, cv.Height)) { cv.DrawToBitmap(bmp, new Rectangle(0, 0, cv.Width, cv.Height)); bmp.Save(Path.Combine(dir, "commits-narrow.png")); }
            string hd = "{\"requests\":{\"pending\":[{\"kind\":\"message\",\"id\":\"153200-aaaa\",\"sender\":\"coder-a\",\"to\":\"lead\",\"route\":\"SendMessage\",\"message\":\"The payment form is ready for review. I changed validate.ts to reject empty card numbers; please check the edge case with spaces.\",\"ts\":" + (long)(DateTime.UtcNow.AddMinutes(-5) - new DateTime(1970, 1, 1)).TotalSeconds + "},{\"kind\":\"worker_permission\",\"id\":\"153201-bbbb\",\"alias\":\"payments-demo\",\"session\":\"abcdef0123456789\",\"permission\":\"note\",\"reason\":\"I need to log my attempts on the checkout node.\",\"ts\":" + (long)(DateTime.UtcNow.AddMinutes(-9) - new DateTime(1970, 1, 1)).TotalSeconds + "}]},"
                + "\"messages\":[{\"session\":\"aaaaaaaa11111111\",\"name\":\"lead\",\"held\":false,\"live\":true},{\"session\":\"bbbbbbbb22222222\",\"name\":\"coder-a\",\"held\":true,\"live\":true},{\"session\":\"cccccccc33333333\",\"name\":\"coder-b\",\"held\":false,\"live\":true},{\"session\":\"dddddddd44444444\",\"name\":\"reviewer\",\"held\":true,\"live\":false},{\"session\":\"eeeeeeee55555555\",\"name\":\"coder-c\",\"held\":false,\"live\":true}],"
                + "\"workers\":[{\"project\":\"d1d1955c\",\"alias\":\"payments-demo\",\"session\":\"abcdef0123456789\",\"class\":\"plan\",\"trusted\":true,\"granted_at\":\"2026-11-27 10:02\"}]}";
            var cm = new CommView { Width = 1500, Height = 1500, Data = J.D(J.Parse(hd)) };
            cm.CreateControl(); using (var bmp = new Bitmap(cm.Width, cm.Height)) { cm.DrawToBitmap(bmp, new Rectangle(0, 0, cm.Width, cm.Height)); bmp.Save(Path.Combine(dir, "communication.png")); }
            return;
        }
        foreach (var a in args) if (a.StartsWith("--demo-data=")) Wsl.DemoDir = a.Substring("--demo-data=".Length);
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
