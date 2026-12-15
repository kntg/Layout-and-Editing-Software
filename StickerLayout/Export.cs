using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace StickerLayout;

public static class Export
{
    const double Pt = 72 / 25.4;

    // Kiss-cut = 100% magenta, die-cut = 100% cyan (CMYK): Cutting Master 5 memilih garis potong "By Color".
    static readonly XColor KissColor = XColor.FromCmyk(0, 1, 0, 0), DieColor = XColor.FromCmyk(1, 0, 0, 0);

    static Export() => GlobalFontSettings.UseWindowsFontsUnderWindows = true; // teks Print Ticket memakai font Windows

    // Tanda pada stream PDF yang hanya berisi garis buatan Printech (lihat Loader.StripLines).
    internal const string LinesKey = "/PrintechLines";

    // Print Ticket: ringkasan 1 halaman A4 untuk lampiran nota kasir/SPK.
    public static void Ticket(string path, string paper, IList<List<Placed>> sheets, double cw, IList<double> sheetH, double margin, IEnumerable<string> settings)
    {
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Width = XUnit.FromMillimeter(210);
        page.Height = XUnit.FromMillimeter(297);
        using var g = XGraphics.FromPdfPage(page);
        var opt = new XPdfFontOptions(PdfFontEncoding.Unicode);
        XFont[] fonts = [new("Arial", 10, XFontStyleEx.Regular, opt), new("Arial", 10, XFontStyleEx.Bold, opt), new("Arial", 16, XFontStyleEx.Bold, opt)];
        double y = 25; // mm, garis dasar baris berikutnya
        foreach (var (text, style, next) in TicketLines(paper, sheets, cw, sheetH, margin, settings))
        {
            if (text.Length > 0) g.DrawString(text, fonts[style], XBrushes.Black, 20 * Pt, y * Pt);
            y += next;
        }
        doc.Save(path);
    }

    // Isi Print Ticket per baris: teks, gaya (0 = biasa, 1 = tebal, 2 = judul), jarak ke baris berikutnya (mm).
    // Daftar lembar dan desain dipotong supaya tetap 1 halaman.
    public static List<(string Text, int Style, double Next)> TicketLines(string paper, IList<List<Placed>> sheets, double cw, IList<double> sheetH, double margin, IEnumerable<string> settings)
    {
        var lines = new List<(string, int, double)>();
        void Line(string text, int style = 0, double next = 6) => lines.Add((text, style, next));
        var all = Nest.Stickers(sheets.SelectMany(x => x)).ToList();
        double use = Yield.Use(sheets, cw, sheetH, margin);
        bool regular = Yield.Regular(all);
        var t = Yield.Target(regular);
        Line(App.Brand + " — Print Ticket", 2, 9);
        Line(Lang.T("TicketDate", DateTime.Now), 0, 9);
        Line(Lang.T("TicketPaper", paper, cw, sheetH.Max(), margin), 0, 9);
        Line(Lang.T("TicketSheets", sheets.Count), 1);
        Line(Lang.T("TicketPcs", all.Count), 1);
        Line(Lang.T("TicketUse", Yield.Shown(use), 1 - Yield.Shown(use)), 1);
        Line(Lang.T(regular ? "TargetReg" : "TargetIrr", t.Low, t.High, t.Green), 0, 11);

        const int MaxSheets = 10, MaxDesigns = 20;
        Line(Lang.T("TicketPerSheet"), 1);
        for (int i = 0; i < Math.Min(sheets.Count, MaxSheets); i++)
            Line(Lang.T("TicketSheetLine", i + 1, Nest.Stickers(sheets[i]).Count(), Yield.Shown(Yield.Use(sheets[i], cw, sheetH[i], margin))), 0, 5);
        if (sheets.Count > MaxSheets) Line(Lang.T("TicketMore", sheets.Count - MaxSheets), 0, 5);
        Line("", 0, 5);
        var designs = all.GroupBy(p => p.S).ToList();
        Line(Lang.T("TicketDesigns"), 1);
        foreach (var d in designs.Take(MaxDesigns))
        {
            var cuts = new List<string>();
            if (d.Key.OwnCut)
            {
                if (d.Key.LoadedKiss.On) cuts.Add($"{Lang.T("Kiss")} {d.Key.LoadedKiss.Off:0.#} mm");
                if (d.Key.LoadedDie.On) cuts.Add($"{Lang.T("Die")} {d.Key.LoadedDie.Off:0.#} mm");
            }
            string cutInfo = cuts.Count > 0 ? $" ({string.Join(", ", cuts)})" : "";
            Line($"{d.Key.Name} — {d.Key.ArtW:0.#} × {d.Key.ArtH:0.#} mm{cutInfo} — {d.Count()} pcs", 0, 5);
        }
        if (designs.Count > MaxDesigns) Line(Lang.T("TicketMore", designs.Count - MaxDesigns), 0, 5);
        Line("", 0, 5);
        Line(Lang.T("TicketSettings"), 1);
        foreach (var s in settings) Line(s, 0, 5);
        return lines;
    }

    // Satu halaman per lembar. Artwork PDF/AI/CDR ditempel sebagai vektor (warna asli), PNG/JPG apa adanya,
    // di-clip ke garis potong terluar; garis potong digambar di atasnya. Mengembalikan peringatan per file.
    // Dialog Export (2026-11-08): art = false untuk file cutting (garis potong saja), cuts = false untuk file print (tanpa garis potong).
    public static List<string> Pdf(string path, IList<List<Placed>> sheets, double cw, IList<double> sheetH, bool regMarks = false, double margin = 0,
        bool art = true, bool cuts = true)
    {
        var warn = new List<string>();
        using var doc = new PdfDocument();
        doc.Options.ColorMode = PdfColorMode.Cmyk; // tanpa ini PDFsharp menulis garis potong sebagai RGB
        var forms = new Dictionary<string, XPdfForm?>();
        var images = new Dictionary<Sticker, XImage>();
        for (int i = 0; i < sheets.Count; i++)
        {
            var page = doc.AddPage();
            page.Width = XUnit.FromMillimeter(cw);
            page.Height = XUnit.FromMillimeter(sheetH[i]);
            using (var g = XGraphics.FromPdfPage(page))
            {
                g.ScaleTransform(Pt); // satuan gambar = mm
                foreach (var p in art ? Nest.Flat(sheets[i]) : [])
                {
                    var s = p.S;
                    if (s.Group != null) continue; // artwork grup = stiker di dalamnya (Nest.Flat)
                    var st = g.Save();
                    Place(g, p);
                    if (s.BorderGeo is { } bgeo) g.DrawPath(new XSolidBrush(XColor.FromCmyk(s.Border!.Value.C, s.Border.Value.M, s.Border.Value.Y, s.Border.Value.K)), ToPath(bgeo));
                    g.IntersectClip(ToPath(s.ArtClip));
                    var form = s.Pdf == null ? null : Form(forms, s.Pdf, warn);
                    if (form != null)
                    {
                        form.PageIndex = s.Page;
                        g.DrawImage(form, s.Full.X, s.Full.Y, s.Full.Width, s.Full.Height);
                    }
                    else if (s.Pdf == null)
                    {
                        if (!images.TryGetValue(s, out var img)) images[s] = img = XImage.FromStream(new MemoryStream(s.BleedPng ?? s.Raster));
                        var r = s.BleedPng != null ? s.BleedRect : s.Full;
                        g.DrawImage(img, r.X, r.Y, r.Width, r.Height);
                    }
                    else
                    {
                        // PDF gagal diimpor PDFsharp: tempel render layar (resolusi lebih rendah, warna RGB)
                        if (!images.TryGetValue(s, out var img)) images[s] = img = XImage.FromStream(new MemoryStream(Loader.Png(s.Preview)));
                        g.DrawImage(img, s.Off, s.OffY, s.ArtW, s.ArtH);
                    }
                    g.Restore(st);
                }
            }
            // Garis (potong, cross, tanda registrasi) ditulis di stream sendiri yang bertanda, supaya Loader bisa membuangnya bila file ini
            // dimasukkan lagi sebagai desain (temuan leader: bekas garis ikut menjadi gambar).
            using (var g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                g.ScaleTransform(Pt);
                foreach (var p in cuts && !Cross.On ? Nest.Flat(sheets[i]) : [])
                {
                    var st = g.Save();
                    Place(g, p);
                    if (p.S.KissGeo is { } k) g.DrawPath(new XPen(KissColor, 0.1), ToPath(k));
                    if (p.S.DieGeo is { } d) g.DrawPath(new XPen(DieColor, 0.1), ToPath(d));
                    g.Restore(st);
                }
                // Garis cross dicetak bersama artwork (potong manual), hitam 100%.
                if (art)
                {
                    var crossPen = new XPen(XColor.FromCmyk(0, 0, 0, 1), Cross.Mm);
                    foreach (var (a, b) in Cross.Lines(sheets[i])) g.DrawLine(crossPen, a.X, a.Y, b.X, b.Y);
                }
                if (regMarks)
                {
                    // Satu XGraphicsPath per siku (A → C → B) agar tiap tanda jadi satu subpath:
                    // titik sudut C muncul sekali, sehingga di vektor PDF garis benar-benar menyambung.
                    var pen = new XPen(XColor.FromCmyk(0, 0, 0, 1), RegistrationMarks.Stroke);
                    foreach (var (a, c, b) in RegistrationMarks.Corners(cw, sheetH[i], margin))
                    {
                        var mark = new XGraphicsPath();
                        mark.AddLine(new XPoint(a.X, a.Y), new XPoint(c.X, c.Y));
                        mark.AddLine(new XPoint(c.X, c.Y), new XPoint(b.X, b.Y));
                        g.DrawPath(pen, mark);
                    }
                }
            }
            if (page.Contents.Elements[page.Contents.Elements.Count - 1] is PdfReference { Value: PdfDictionary lines }) lines.Elements.SetBoolean(LinesKey, true);
        }
        doc.Save(path);
        return warn;
    }

    static XPdfForm? Form(Dictionary<string, XPdfForm?> forms, string pdf, List<string> warn)
    {
        if (forms.TryGetValue(pdf, out var f)) return f;
        try { f = XPdfForm.FromFile(pdf); }
        catch (Exception ex) { warn.Add(Lang.T("PdfRaster", Path.GetFileName(pdf), ex.Message)); }
        return forms[pdf] = f;
    }

    static void Place(XGraphics g, Placed p)
    {
        var (tx, ty) = p.T;
        g.TranslateTransform(p.X + tx, p.Y + ty);
        g.RotateTransform(p.Rot);
    }

    // Satu JPG per lembar (nama-1.jpg, nama-2.jpg, ...), sisi panjang +-2000 px: cukup tajam, ringan dikirim lewat WhatsApp.
    // numbers: nomor lembar aslinya bila hanya sebagian lembar yang dipilih di dialog Export; tanpa numbers 1, 2, ...
    public static List<string> Preview(string path, IList<List<Placed>> sheets, double cw, IList<double> sheetH, double margin, bool regMarks = false,
        IList<int>? numbers = null)
    {
        var files = new List<string>();
        for (int i = 0; i < sheets.Count; i++)
        {
            double h = sheetH[i];
            var file = SheetFile(path, sheets.Count, i, numbers);
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(Snapshot(Nest.Sheet(sheets[i], cw, h, margin, null, i, regMarks), cw, h, 2000 / Math.Max(cw, h))));
            using (var fs = File.Create(file)) enc.Save(fs);
            files.Add(file);
        }
        return files;
    }

    // Nama file per lembar: nama-<nomor lembar asli>.ext. Tanpa nomor (layout satu lembar) dan satu file saja: nama yang dipilih di dialog simpan.
    internal static string SheetFile(string path, int count, int i, IList<int>? numbers) => count == 1 && numbers == null ? path
        : Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{numbers?[i] ?? i + 1}{Path.GetExtension(path)}");

    // Render elemen WPF (satuan mm) ke bitmap; k = pixel per mm.
    public static BitmapSource Snapshot(FrameworkElement el, double w, double h, double k)
    {
        el.Measure(new Size(w, h));
        el.Arrange(new Rect(0, 0, w, h));
        el.UpdateLayout();
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(k, k));
            dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, w, h));
        }
        var rt = new RenderTargetBitmap((int)Math.Round(w * k), (int)Math.Round(h * k), 96, 96, PixelFormats.Pbgra32);
        rt.Render(v);
        rt.Freeze();
        return rt;
    }

    static XGraphicsPath ToPath(Geometry geo)
    {
        var path = new XGraphicsPath();
        foreach (var f in PathGeometry.CreateFromGeometry(geo).Figures)
        {
            path.StartFigure();
            var a = f.StartPoint;
            foreach (var seg in f.Segments)
                switch (seg)
                {
                    case LineSegment l: path.AddLine(X(a), X(l.Point)); a = l.Point; break;
                    case PolyLineSegment pl: foreach (var q in pl.Points) { path.AddLine(X(a), X(q)); a = q; } break;
                    case BezierSegment b: path.AddBezier(X(a), X(b.Point1), X(b.Point2), X(b.Point3)); a = b.Point3; break;
                    case PolyBezierSegment pb:
                        for (int i = 0; i + 2 < pb.Points.Count; i += 3)
                        {
                            path.AddBezier(X(a), X(pb.Points[i]), X(pb.Points[i + 1]), X(pb.Points[i + 2]));
                            a = pb.Points[i + 2];
                        }
                        break;
                }
            if (f.IsClosed) path.CloseFigure();
        }
        return path;
    }

    static XPoint X(Point p) => new(p.X, p.Y);
}