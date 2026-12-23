using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace StickerLayout;

public partial class MainWindow : Window
{
    enum Tool { Move, Hand, Zoom }

    static readonly string[] Exts = [".pdf", ".ai", ".cdr", ".png", ".jpg", ".jpeg", ".svg", ProjectFile.Ext];
    readonly ObservableCollection<Sticker> items = [];
    readonly ScaleTransform zoom = new();
    readonly string[] startFiles;
    List<List<Placed>> sheets = [];
    List<double> sheetH = [];
    List<Canvas> canvases = [];
    double sheetW, panH, panV;
    Placed? sel;
    DragState? drag; // null = tidak sedang ditarik
    readonly HashSet<Placed> sels = [];   // semua stiker terpilih; sel = yang utama (panel info)
    System.Windows.Shapes.Rectangle? band; // kotak seret pilih (rubber-band)
    Point bandFrom;                        // titik awal rubber-band (koordinat kanvas lembar)
    List<(Sticker S, int Rot, double X, double Y, int Sheet)> clip = []; // stiker yang disalin; kosong dengan clipSheet terisi = kanvas
    int selSheet, tooBig, clipSheet = -1, sizing = -1, wrapCols = 1; // sizing: titik pojok yang sedang ditarik
    double sizeW, sizeH;
    Rect sizeBox;
    Vector sizeGrab;
    Border? sizeTip;
    readonly ScaleTransform unzoom = new(); // membatalkan zoom, supaya titik pojok dan angka ukuran tetap sama besar di layar
    Point dragGrab, panFrom; // dragGrab: titik yang dipegang, di lembar asal
    bool panning, space, altUsed; // altUsed: Alt dipakai saat menarik, jadi melepasnya tidak membuka menu
    Tool tool = Tool.Move;
    string status = "";

    bool syncingList;

    bool syncingSel;
    TextBox? typedBox; // kotak ukuran panel Pilihan yang isinya diketik operator dan belum diterapkan

    public MainWindow(string[] files)
    {
        startFiles = files;
        InitializeComponent();
        List.ItemsSource = items;
        PaperBox.ItemsSource = Paper.Sizes.Keys.Append("Custom").ToList();
        PaperBox.SelectedItem = "A3+"; // kertas stiker Develop (AP 55)
    }

    // max: salah ketik (32000 untuk 320) tidak menjadi kertas raksasa; angka yang sama ada di teks BadNumber.
    static double D(TextBox t, double def, double min = 0.01) => MmText.Parse(t.Text) is { } v && v >= min && v <= 5000 ? v : def;

    static string F(double v) => MmText.Show(v);

    static double ParseD(string t) => MmText.Parse(t) is { } v && v >= 0 ? v : 0;

    double CW => D(CanvasW, 297, 10);
    double CH => D(CanvasH, 420, 10);
    double MarginMm => D(MarginBox, 10, 0);
    // Garis cross (potong manual): kotak stiker = tepi artwork (kiss 0 mm, tanpa die) dan garis kiss/die tidak dicetak; celah memberi tempat garis.
    bool CrossOn => CrossBox.SelectedIndex > 0;
    double CrossMm => D(CrossMmBox, 1, 0.1);
    Cut Kiss => CrossOn ? new(true, 0, 0) : new(KissOn.IsChecked == true, D(KissOff, 2, 0), D(KissSm, 0, 0));
    Cut Die => CrossOn ? new(false, 0, 0) : new(DieOn.IsChecked == true, D(DieOff, 4, 0), D(DieSm, 0, 0));
    // Garis potong yang berlaku untuk satu desain: miliknya sendiri (Opsi garis potong, 2026-11-10) atau panel Garis potong. Dipakai saat desain
    // dimuat ulang oleh Rapikan dan Edit garis potong, supaya garis sendirinya tidak tertimpa panel.
    (Cut Kiss, Cut Die) CutsOf(Sticker s) => s.OwnCut ? (s.LoadedKiss, s.LoadedDie) : (Kiss, Die);
    double BleedMm => D(BleedBox, 0, 0);
    // Cross 1: satu garis di tengah celah, jadi celah = tebal garis. Cross 2: dua garis per celah dengan Jarak antar stiker di antaranya.
    double GapMm => CrossBox.SelectedIndex switch { 1 => CrossMm, 2 => D(GapBox, 2, 0) + 2 * CrossMm, _ => D(GapBox, 2, 0) };
    bool HasRegMarks => RegMarksToggleMenu.IsChecked;

    // Hijau = target bahan tercapai, kuning = dalam rentang target, merah = di bawah target.
    Brush UseBrush(double use, bool regular) => (Brush)FindResource(Yield.Level(use, regular) switch { 2 => "Good", 1 => "Mid", _ => "Warn" });
    Brush Dim => (Brush)FindResource("Dim");

    void Window_SourceInitialized(object s, EventArgs e) => App.DarkTitle(this);

    void Redraw(string? msg = null)
    {
        // ===== PENGAMAN GLOBAL =====
        sels.RemoveWhere(p => p.S == null);
        if (sel != null && sel.S == null) sel = null;
        // ===========================
        if (msg != null) status = msg;
        Status.Text = status;
        Status.ToolTip = status == "" ? null : status;
        canvases = [];
        var views = new List<UIElement>();
        double w = sheets.Count > 0 ? sheetW : CW;
        var paper = PaperBox.SelectedItem as string ?? "Custom";
        for (int i = 0; i < (items.Count == 0 ? 0 : Math.Max(1, sheets.Count)); i++)
        {
            double h = i < sheetH.Count ? sheetH[i] : CH;
            var ps = i < sheets.Count ? sheets[i] : [];
            var c = Nest.Sheet(ps, w, h, MarginMm, sels, i, HasRegMarks);
            c.LayoutTransform = zoom;
            if (sel != null && ps.Contains(sel) && sels.Count <= 1) AddHandles(c, sel); // di lembar stikernya, bukan lembar yang terakhir diklik
            canvases.Add(c);
            var head = new DockPanel { Margin = new Thickness(1, 0, 1, 7) };
            double su = Yield.Use(ps, w, h, MarginMm);
            var pct = new TextBlock { Text = ps.Count == 0 ? "" : $"{Lang.T("SheetYield", Nest.Stickers(ps).Count(), paper)} · {Yield.Shown(su):P0}", Foreground = UseBrush(su, Yield.Regular(ps)), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(pct, Dock.Right);
            head.Children.Add(pct);
            var title = new TextBlock { Text = Lang.T("SheetN", i + 1), Foreground = Dim, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(title, Dock.Left);
            head.Children.Add(title);
            if (ps.Count > 0)
            {
                int at = i;
                var dup = new Button { Content = Lang.T("DupSheet"), ToolTip = Lang.T("DupSheetTip"), Style = (Style)FindResource("Ghost"), Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(6, 0, 12, 0), HorizontalAlignment = HorizontalAlignment.Left };
                dup.Click += (_, _) => DuplicateSheet(at);
                head.Children.Add(dup);
            }
            var panel = new StackPanel { Margin = new Thickness(SheetPad), HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(head);
            panel.Children.Add(c);
            views.Add(panel);
        }
        LimitWrap();
        Sheets.ItemsSource = views;
        Dispatcher.BeginInvoke(new Action(UpdateRulers), DispatcherPriority.Loaded);
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FileCount.Text = items.Count > 0 ? items.Count.ToString(CultureInfo.InvariantCulture) : "";
        TabText.Text = $"{paper}   {F(w)} × {F(CH)} {Units.Name}";

        // Bahan terpakai terhadap area yang bisa diisi (kertas dikurangi margin), target reguler/irregular dari bentuk.
        double use = Yield.Use(sheets, sheetW, sheetH, MarginMm);
        bool regular = Yield.Regular(sheets.SelectMany(x => x));
        var target = Yield.Target(regular);
        UseBar.Width = 84 * Math.Clamp(use, 0, 1);
        UseBar.Background = UseBrush(use, regular);
        UseText.Text = sheets.Count > 0 ? Lang.T("UseWaste", Yield.Shown(use), 1 - Yield.Shown(use)) : "–";
        UseGroup.ToolTip = Lang.T(regular ? "TargetReg" : "TargetIrr", target.Low, target.High, target.Green);
        var warn = new List<string>();
        int bad = sheets.Sum(x => x.Count(p => p.Bad));
        if (bad > 0) warn.Add(Lang.T("Overlap", bad));
        if (tooBig > 0) warn.Add(Lang.T("TooBig", tooBig));
        var allDesigns = Nest.Flat([.. items.Select(x => new Placed { S = x })]).Select(p => p.S).Distinct().ToList(); // termasuk stiker di dalam grup
        int low = allDesigns.Count(i => i.LowDpi);
        if (low > 0) warn.Add(Lang.T("LowDpi", low));
        int ras = allDesigns.Count(i => i.PdfAsImage);
        if (ras > 0) warn.Add(Lang.T("PdfAsImage", ras));
        int cdr = allDesigns.Count(i => i.CdrAsImage);
        if (cdr > 0) warn.Add(Lang.T("CdrAsImage", cdr));
        WarnText.Text = string.Join("   ", warn);
        WarnPill.Visibility = warn.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        SelInfo.Visibility = sel == null ? Visibility.Collapsed : Visibility.Visible;
        
        if (sel != null && SelSizeBox != null && SelCopiesBox != null) // Tambahkan pengecekan
        {
            var (aw, ah) = sel.Rot % 180 == 0 ? (sel.S.ArtW, sel.S.ArtH) : (sel.S.ArtH, sel.S.ArtW);
            SelInfo.DataContext = sel.S; // tombol Rapikan: mati dan tooltip vektor untuk desain PDF/AI/CDR (CanClean)
            SelThumb.Source = sel.S.Preview;
            SelThumb.LayoutTransform = new ScaleTransform(1, sel.S.StretchY); // rasio bebas: gambar kecil ikut diregangkan
            SelName.Text = sels.Count > 1 ? Lang.T("NSelected", sels.Count) : sel.S.Name;

            // BLOKIR event TextChanged saat mengisi nilai
            syncingSel = true;
            SelSizeBox.Text = F(sel.S.WidthMm);
            SelHeightBox.Text = F(sel.S.ArtH);
            typedBox = null; // isi kotak baru saja diganti aplikasi
            SelCopiesBox.Text = sel.S.Copies.ToString();

            // Sinkronkan panel Opsi Garis Potong dari stiker terpilih
            if (OwnFollowBox != null && OwnKissOn != null && OwnDieOn != null)
            {
                var cuts = CutsOf(sel.S);   // (Kiss, Die) yang berlaku untuk desain ini
                OwnFollowBox.IsChecked = !sel.S.OwnCut;
                OwnKissOn.IsChecked   = cuts.Kiss.On;
                OwnKissOff.Text       = F(cuts.Kiss.Off);
                OwnKissSm.Text        = F(cuts.Kiss.Smooth);
                OwnDieOn.IsChecked    = cuts.Die.On;
                OwnDieOff.Text        = F(cuts.Die.Off);
                OwnDieSm.Text         = F(cuts.Die.Smooth);
                
                SyncCutOptPanel();
            }

            syncingSel = false;

            SelRot.Text = $"{sel.Rot}°";
            SelPos.Text = $"X {F(sel.X)}   Y {F(sel.Y)} {Units.Name}";

            // Sinkronkan ListBox panel kanan dengan pengaman
            if (sels.Count <= 1 && items.Contains(sel.S))
            {
                if (List.SelectedItem != sel.S)
                {
                    syncingList = true;
                    List.SelectedItem = sel.S;
                    List.ScrollIntoView(sel.S);
                    syncingList = false;
                }
            }
            else
            {
                if (List.SelectedItem != null)
                {
                    syncingList = true;
                    List.SelectedItem = null;
                    syncingList = false;
                }
            }
        }
        else
        {
            // Jika tidak ada yang dipilih, kosongkan ListBox
            if (List.SelectedItem != null)
            {
                syncingList = true;
                List.SelectedItem = null;
                syncingList = false;
            }
        }
    }

    string Summary() => Lang.T("Summary", Nest.Stickers(sheets.SelectMany(x => x)).Count(), sheets.Count);

    void CheckSheet(int i) => Nest.Check(sheets[i], sheetW, sheetH[i], MarginMm, HasRegMarks, GapMm);
    void CheckAll() { for (int i = 0; i < sheets.Count; i++) CheckSheet(i); }
    void CheckSel() { for (int i = 0; i < sheets.Count; i++) if (sheets[i].Any(sels.Contains)) CheckSheet(i); } // pilihan bisa lintas lembar

    // Jarak antar stiker atau margin berubah: stiker yang jadi terlalu dekat atau keluar margin langsung merah, sampai disusun ulang.
    void Spacing_Changed(object s, TextChangedEventArgs e) { if (!restoring && sheets.Count > 0) { CheckAll(); Redraw(); } }

    // Kotak angka pertama yang tidak terbaca atau di bawah batasnya, beserta batas itu.
    (TextBox? Box, double Min) BadNumber() => new (TextBox? Box, double Min)[]
        { (CanvasW, 10), (CanvasH, 10), (MarginBox, 0), (KissOff, 0), (KissSm, 0), (DieOff, 0), (DieSm, 0), (BleedBox, 0), (GapBox, 0), (WidthBox, 0.01), (CrossMmBox, 0.1) }
        .FirstOrDefault(n => double.IsNaN(D(n.Box!, double.NaN, n.Min)));

    // Angka yang salah ketik tidak diam-diam diganti nilai bawaan: operator diberi tahu lebih dulu.
    bool NumbersValid()
    {
        var (box, min) = BadNumber();
        if (box == null) return true;
        MessageBox.Show(Lang.T("BadNumber", box.Text, MmText.Show(min), MmText.Show(5000), Units.Name), App.Brand);
        box.Focus();
        box.SelectAll();
        return false;
    }

    bool CutsValid()
    {
        if (!NumbersValid()) return false;
        if (Cut.Error(Kiss, Die) is { } cutErr) { MessageBox.Show(Lang.T(cutErr), App.Brand); return false; }
        if (BleedMm > Cut.MaxMm) { MessageBox.Show(Lang.T("CutTooBig"), App.Brand); return false; }
        // Bleed tidak boleh melewati jarak antar stiker: warna tidak pernah masuk garis potong tetangga.
        if (BleedMm > GapMm) { MessageBox.Show(Lang.T("BleedGap"), App.Brand); return false; }
        // Warna border tanpa bleed diteruskan Sticker.BorderMin mm di luar garis potong: jarak antar stiker harus muat.
        if (BleedMm == 0 && GapMm < Sticker.BorderMin && items.Any(s => s.Border != null)) { MessageBox.Show(Lang.T("BorderGap"), App.Brand); return false; }
        return true;
    }

    void ClearLayout()
    {
        sheets = [];
        sheetH = [];
        ClearSel();
        drag = null;
        tooBig = 0;
        Redraw("");
    }

    // ---- Undo/redo global: satu langkah = keadaan dokumen setelah satu aksi operator ----
    sealed record Doc(List<(Sticker S, int Copies, double WidthMm, string Name, bool Hidden, bool OwnCut)> Items, List<List<(Sticker S, double X, double Y, int Rot)>> Sheets,
        List<double> SheetH, double SheetW, int TooBig, string[] Settings);
    const int UndoMax = 30; // snapshot memegang Sticker lama beserta pratinjaunya; batas ini menjaga RAM
    readonly List<Doc> undo = [], redo = [];
    Doc? saved;
    bool restoring;

    string[] Settings() => [PaperBox.SelectedItem as string ?? "", CanvasW.Text, CanvasH.Text, MarginBox.Text, GapBox.Text,
        $"{KissOn.IsChecked}", KissOff.Text, KissSm.Text, $"{DieOn.IsChecked}", DieOff.Text, DieSm.Text, BleedBox.Text, WidthBox.Text, $"{RowsBox.IsChecked}", $"{HasRegMarks}"];

    Doc Capture() => new([.. items.Select(s => (s, s.Copies, s.WidthMm, s.Name, s.Hidden, s.OwnCut))],
        [.. sheets.Select(sh => sh.Select(p => (p.S, p.X, p.Y, p.Rot)).ToList())], [.. sheetH], sheetW, tooBig, Settings());

    static bool Same(Doc a, Doc b) => a.SheetW == b.SheetW && a.TooBig == b.TooBig && a.Settings.SequenceEqual(b.Settings)
        && a.Items.SequenceEqual(b.Items) && a.SheetH.SequenceEqual(b.SheetH)
        && a.Sheets.Count == b.Sheets.Count && a.Sheets.Zip(b.Sheets).All(x => x.First.SequenceEqual(x.Second));

    // Dipanggil di akhir setiap aksi yang mengubah dokumen. Tidak berubah = bukan langkah baru.
    void Commit()
    {
        var now = Capture();
        if (saved != null && !Same(now, saved))
        {
            undo.Add(saved);
            if (undo.Count > UndoMax) undo.RemoveAt(0);
            redo.Clear();
        }
        saved = now;
    }

    void Step(List<Doc> from, List<Doc> to)
    {
        if (from.Count == 0 || saved == null || Mouse.OverrideCursor != null) return; // tidak saat file sedang dimuat
        to.Add(saved);
        saved = from[^1];
        from.RemoveAt(from.Count - 1);
        Restore(saved);
    }

    void Restore(Doc d)
    {
        restoring = true; // ganti kertas tidak boleh memicu susun ulang
        try
        {
            var v = d.Settings;
            PaperBox.SelectedItem = v[0];
            (CanvasW.Text, CanvasH.Text, MarginBox.Text, GapBox.Text) = (v[1], v[2], v[3], v[4]);
            (KissOn.IsChecked, KissOff.Text, KissSm.Text) = (v[5] == "True", v[6], v[7]);
            (DieOn.IsChecked, DieOff.Text, DieSm.Text) = (v[8] == "True", v[9], v[10]);
            (BleedBox.Text, WidthBox.Text, RowsBox.IsChecked, DenseBox.IsChecked) = (v[11], v[12], v[13] == "True", v[13] != "True");
            RegMarksToggleMenu.IsChecked = v[14] == "True";
        }
        finally { restoring = false; }
        items.Clear();
        foreach (var (s, copies, width, name, hidden, ownCut) in d.Items) { (s.Copies, s.WidthMm, s.Name, s.Hidden, s.OwnCut) = (copies, width, name, hidden, ownCut); items.Add(s); }
        List.Items.Refresh();
        sheets = [.. d.Sheets.Select(sh => sh.Select(p => new Placed { S = p.S, X = p.X, Y = p.Y, Rot = p.Rot }).ToList())];
        (sheetH, sheetW, tooBig) = ([.. d.SheetH], d.SheetW, d.TooBig);
        ClearSel();
        drag = null;
        CheckAll();
        Redraw(sheets.Count > 0 ? Summary() : "");
    }

    void Undo() => Step(undo, redo);
    void Redo() => Step(redo, undo);
    void Undo_Click(object s, RoutedEventArgs e) => Undo();
    void Redo_Click(object s, RoutedEventArgs e) => Redo();

    // ---- Simpan dan buka proyek (permintaan user 2026-12-23) ----
    string? projectPath;
    (Doc Doc, int Cross, string CrossMm)? onDisk; // keadaan saat terakhir disimpan atau dibuka

    (Doc Doc, int Cross, string CrossMm) State() => (Capture(), CrossBox.SelectedIndex, CrossMmBox.Text);
    bool Unchanged((Doc Doc, int Cross, string CrossMm) o) => Same(o.Doc, Capture()) && o.Cross == CrossBox.SelectedIndex && o.CrossMm == CrossMmBox.Text;
    bool Dirty => onDisk is { } o ? !Unchanged(o) : items.Count > 0;
    Project ToProject(string? origin = null) =>
        new(Units.Index, CrossBox.SelectedIndex, CrossMmBox.Text, Settings(), sheetW, sheetH, tooBig, [.. items], sheets, origin);

    // ---- Sesi: salinan otomatis untuk pemulihan sesudah crash (Session) ----
    // shortcut: seluruh artwork ditulis ulang tiap kali ada perubahan; tulis hanya yang berubah bila proyek ratusan MB terasa berat.
    static readonly TimeSpan SessionEvery = TimeSpan.FromSeconds(30);
    readonly DispatcherTimer sessionTimer = new() { Interval = SessionEvery };
    (Doc Doc, int Cross, string CrossMm)? inSession; // keadaan yang sudah ada di file sesi
    Task? sessionWrite;

    async void KeepSession(object? s, EventArgs e)
    {
        if (loading || sessionWrite is { IsCompleted: false }) return;
        if (!Dirty) { if (inSession != null) DropSession(); return; }
        if (inSession is { } o && Unchanged(o)) return;
        inSession = State();
        try { await (sessionWrite = Task.Run(Session.Prepare(ToProject(projectPath)))); }
        catch (Exception) { inSession = null; Status.Text = Lang.T("SessionFail"); } // dicoba lagi di putaran berikutnya
    }

    void DropSession()
    {
        try { sessionWrite?.Wait(); } catch (AggregateException) { } // penulisan yang masih jalan tidak boleh memunculkan lagi file yang dihapus
        inSession = null;
        Session.Drop();
    }

    // Saat aplikasi dibuka: pekerjaan dari Printech yang berhenti tidak wajar ditawarkan kembali.
    void RecoverSession()
    {
        if (Session.Claim() is not { } file) return;
        var when = File.GetLastWriteTime(file);
        if (MessageBox.Show(this, Lang.T("Recover", when), App.Brand, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { Session.Drop(); return; }
        if (ReadProject(file) is not { } p) { Session.Release(); return; }
        ShowProject(p);
        inSession = State();
        // Belum tersimpan (onDisk kosong). Ctrl+S menulis ke proyek asalnya, kecuali proyek itu sudah diubah sesudah sesi ini.
        if (p.Origin is { } origin && File.Exists(origin) && File.GetLastWriteTime(origin) <= when) SetPath(origin);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (sessionTimer.IsEnabled) { sessionTimer.Stop(); DropSession(); }
        base.OnClosed(e);
    }

    void OpenProject_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = $"{Lang.T("ProjFile")}|*{ProjectFile.Ext}" };
        if (dlg.ShowDialog() == true) OpenProject(dlg.FileName);
    }
    void SaveProject_Click(object s, RoutedEventArgs e) => SaveProject(false);
    void SaveProjectAs_Click(object s, RoutedEventArgs e) => SaveProject(true);

    // false = dibatalkan atau gagal: pemanggil tidak boleh membuang pekerjaan.
    bool SaveProject(bool saveAs)
    {
        if (loading) return false;
        CommitTyping();
        if (items.Count == 0 && projectPath == null) { MessageBox.Show(Lang.T("NestFirst"), App.Brand); return false; }
        var path = projectPath;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog { Filter = $"{Lang.T("ProjFile")}|*{ProjectFile.Ext}", FileName = Path.GetFileName(path) ?? Lang.T("ProjName") + ProjectFile.Ext };
            if (dlg.ShowDialog() != true) return false;
            path = dlg.FileName;
            if (!ProjectFile.Is(path)) // nama diketik dengan ekstensi lain (job.pdf): dialog simpan belum memeriksa nama akhirnya
            {
                path += ProjectFile.Ext;
                if (File.Exists(path) && MessageBox.Show(Lang.T("FilesExist", Path.GetFileName(path)), App.Brand, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
            }
        }
        return WriteProject(path);
    }

    // Dipisah dari dialog supaya bisa diuji.
    bool WriteProject(string path)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try { ProjectFile.Save(path, ToProject()); }
        catch (Exception ex) { MessageBox.Show(SaveFail(ex), App.Brand); return false; }
        finally { Mouse.OverrideCursor = null; }
        OnDisk(path);
        Redraw(Lang.T("Saved", path));
        return true;
    }

    void OnDisk(string path)
    {
        SetPath(path);
        onDisk = State();
        Session.LastProject = path;
        DropSession();
    }

    void SetPath(string path)
    {
        projectPath = path;
        Title = $"{Path.GetFileNameWithoutExtension(path)} — {App.Brand}";
    }

    // Sebelum pekerjaan di layar diganti atau ditutup. false = tetap di pekerjaan ini.
    bool KeepWork()
    {
        CommitTyping();
        return !Dirty || MessageBox.Show(Lang.T("KeepWork"), App.Brand, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
        {
            MessageBoxResult.Yes => SaveProject(false),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    // Tutup jendela, Alt+F4, atau menu Keluar. Jendela yang tidak tampil (pemeriksaan otomatis) tidak bertanya.
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (IsVisible && !KeepWork()) e.Cancel = true;
        base.OnClosing(e);
    }

    internal bool OpenProject(string path)
    {
        if (loading || !KeepWork() || ReadProject(path) is not { } p) return false;
        ShowProject(p);
        OnDisk(path);
        return true;
    }

    static Project? ReadProject(string path)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try { return ProjectFile.Load(path); }
        catch (Exception ex) { MessageBox.Show($"{Path.GetFileName(path)}: {ex.Message}", Lang.T("LoadFail")); return null; }
        finally { Mouse.OverrideCursor = null; }
    }

    void ShowProject(Project p)
    {
        Units.Index = p.Unit;
        foreach (var m in UnitMenu.Items.OfType<MenuItem>()) m.IsChecked = (string)m.Tag == $"{p.Unit}";
        Lang.Apply(Lang.Code); // label "(mm)" di panel
        restoring = true; // ganti garis cross tidak boleh memicu susun ulang
        try { (CrossBox.SelectedIndex, CrossMmBox.Text) = (p.Cross, p.CrossMm); }
        finally { restoring = false; }
        (Cross.Kind, Cross.Mm) = (CrossBox.SelectedIndex, CrossMm);
        ShowHome(false);
        Restore(new([.. p.Items.Select(s => (s, s.Copies, s.WidthMm, s.Name, s.Hidden, s.OwnCut))],
            [.. p.Sheets.Select(sh => sh.Select(q => (q.S, q.X, q.Y, q.Rot)).ToList())], p.SheetH, p.SheetW, p.TooBig, p.Settings));
        undo.Clear();
        redo.Clear();
        (clip, clipSheet, selSheet) = ([], -1, 0);
        saved = Capture();
        View.UpdateLayout();
        Fit();
        FreeMemory();
    }

    void DropEmpty()
    {
        for (int i = sheets.Count - 1; i >= 0; i--)
        {
            if (sheets[i].Count > 0) continue;
            sheets.RemoveAt(i);
            sheetH.RemoveAt(i);
            if (clip.Count == 0 && clipSheet == i) clipSheet = -1; // kanvas yang disalin sudah tidak ada
            Renumber(x => Math.Min(x > i ? x - 1 : x, sheets.Count - 1));
        }
    }

    // Lembar bertambah atau berkurang: nomor lembar yang disimpan (salinan, klik terakhir) ikut bergeser.
    void Renumber(Func<int, int> to)
    {
        clip = [.. clip.Select(c => (c.S, c.Rot, c.X, c.Y, to(c.Sheet)))];
        clipSheet = to(clipSheet);
        selSheet = to(selSheet);
    }

    void Add_Click(object s, RoutedEventArgs e) => OpenFileDialog();

    // Method public yang bisa dipanggil dari WelcomePanel
    public void OpenFileDialog()
    {
        var dlg = new OpenFileDialog { Filter = "PDF, AI, CDR, PNG, JPG, SVG, Printech|*.pdf;*.ai;*.cdr;*.png;*.jpg;*.jpeg;*.svg;*" + ProjectFile.Ext, Multiselect = true };
        if (dlg.ShowDialog() == true) AddFiles(dlg.FileNames);
    }

    // File baru langsung disusun: satu klik lebih sedikit untuk operator.
    bool loading; // AddFiles bisa menunggu CorelDRAW (await); cegah muat kedua berjalan bersamaan

    public async void AddFiles(IEnumerable<string> files)
    {
        if (loading) return;
        // File proyek (seret, Buka dengan, atau dialog tambah file) dibuka lebih dulu; file desain lainnya ditambahkan ke proyek itu.
        if (files.FirstOrDefault(ProjectFile.Is) is { } project)
        {
            files = files.Where(f => !ProjectFile.Is(f)).ToList();
            if (!OpenProject(project) || !files.Any()) return;
        }
        if (!CutsValid()) return;
        loading = true;
        int before = items.Count;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            foreach (var f in files)
                try
                {
                    // CDR: libcdr dulu, CorelDRAW hanya cadangan. Keduanya bekerja di proses terpisah, jadi tampilan tetap jalan selama menunggu,
                    // dan LoadAll sesudahnya memakai hasil yang sudah disimpan.
                    if (Path.GetExtension(f).Equals(".cdr", StringComparison.OrdinalIgnoreCase))
                    {
                        Status.Text = Lang.T("CdrOpen", Path.GetFileName(f));
                        if (await Task.Run(() => Libcdr.ToSvg(f)) == null)
                        {
                            Status.Text = Lang.T("CorelOpen", Path.GetFileName(f));
                            await Task.Run(() => Corel.ToPdf(f));
                        }
                    }
                    foreach (var st in Loader.LoadAll(f, D(WidthBox, 50), Kiss, Die, BleedMm)) items.Add(st);
                }
                catch (Exception ex) { MessageBox.Show($"{Path.GetFileName(f)}: {ex.Message}", Lang.T("LoadFail")); }
        }
        finally { Mouse.OverrideCursor = null; loading = false; }
        if (items.Count == before) { Status.Text = status; return; }
        bool first = sheets.Count == 0;
        ShowHome(false); // lebih dulu: selama halaman sambutan tampil, tampilan lembar belum punya ukuran untuk Pas layar
        Arrange();
        if (first) { View.UpdateLayout(); Fit(); }
    }

    void RemoveItem_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not Sticker st) return;
        // ponytail: dihitung dari selisih jumlah dan yang termuat. Jumlah yang baru diketik tanpa Susun ikut terhitung, sampai Susun berikutnya menghitung ulang.
        // Salinan desain ini yang tidak termuat ikut hilang dari peringatan. Desain tersembunyi tidak disusun, jadi tidak pernah dihitung di sana.
        if (!st.Hidden) tooBig -= Math.Clamp(st.Copies - sheets.Sum(sh => sh.Count(p => p.S == st)), 0, tooBig);
        items.Remove(st);
        foreach (var sh in sheets) sh.RemoveAll(p => p.S == st);
        DropEmpty();
        ClearSel();
        Redraw(sheets.Count > 0 ? Summary() : "");
        Commit();
    }

    void ResetItem_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is Sticker st)
        {
            if (st.Copies == 1) return;   // tidak ada yang berubah
            st.Copies = 1;
            List.Items.Refresh();
            Arrange();    
        }
    }

    void Thumb_Down(object s, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (s as FrameworkElement)?.DataContext is Sticker st) Clean(st);
    }

    void Clean(Sticker it)
    {
        if (Locked(it)) return;
        if (!it.CanClean) { Redraw(Lang.T("CleanVector")); return; }
        if (!CutsValid()) return;
        var w = new CleanupWindow(it.Edited ?? it.Raster, it.Name) { Owner = this };
        FitWorkArea(w);

        bool ok = w.ShowDialog() == true && w.Result != null;
        var result = w.Result;
        w = null;
        GC.Collect(); // jendela Rapikan memakai buffer gambar besar; kembalikan memorinya segera
        if (!ok) return;
        try
        {
            var cuts = CutsOf(it);
            Replace(it, Loader.Load(it.Source, it.Page, it.WidthMm, cuts.Kiss, cuts.Die, edited: result, bleed: BleedMm, shape: it.Shape, border: it.Border, dieShape: it.DieShape,
                stretchY: it.StretchY, pack: it.Pack));
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, App.Brand); return; }
        Arrange();
        Redraw(Lang.T("Cleaned", it.Name));
    }

    // Jendela Rapikan dan editor garis tidak lebih besar dari area kerja layar.
    static void FitWorkArea(Window w)
    {
        var workArea = SystemParameters.WorkArea;
        w.MaxWidth = workArea.Width - 40;
        w.MaxHeight = workArea.Height - 40;
        if (w.Width > w.MaxWidth) w.Width = w.MaxWidth;
        if (w.Height > w.MaxHeight) w.Height = w.MaxHeight;
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    // Editor garis potong: bentuk preset, node lurus/kurva yang bisa digeser, ditambah, dihapus. Berlaku untuk semua salinan desain.
    // Editor garis potong untuk satu desain: dari menu Lainnya, panel Pilihan, dan menu klik kanan.
    void CutItem(Sticker it)
    {
        if (Locked(it)) return;
        if (!CutsValid()) return;
        double k = it.WidthMm / it.LoadedW;
        var cuts = CutsOf(it);
        CutEditWindow? w;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            // Garis otomatis pada pengaturan sekarang: dasar garis baru, bentuk preset, slider Simplify, dan Reset otomatis.
            var auto = Loader.Load(it.Source, it.Page, it.WidthMm, cuts.Kiss, cuts.Die, edited: it.Frozen, loadedPdf: it.Pdf, stretchY: it.StretchY, pack: it.Pack);
            w = new CutEditWindow(auto, Curves.Scale(it.ManualKiss, k), Curves.Scale(it.ManualDie, k), it.Shape, it.Name, it.Border, it.DieShape, it.Smart?.Scale(k, k)) { Owner = this };
            FitWorkArea(w);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, App.Brand); return; }
        finally { Mouse.OverrideCursor = null; }
        bool ok = w.ShowDialog() == true;
        var (mk, md, shape, dieShape, border, smart) = (w.ManualKiss, w.ManualDie, w.Shape, w.DieShape, w.Border, w.Smart);
        w = null;
        FreeMemory(); // desain otomatis untuk editor memuat ulang gambar penuh
        if (!ok) return;
        try
        {
            Replace(it, Loader.Load(it.Source, it.Page, it.WidthMm, cuts.Kiss, cuts.Die, edited: it.Frozen, bleed: BleedMm, loadedPdf: it.Pdf,
                manualKiss: mk, manualDie: md, shape: shape, border: border, dieShape: dieShape, stretchY: it.StretchY, smart: smart, pack: it.Pack));
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, App.Brand); return; }
        Arrange();
        Redraw(Lang.T("CutSaved", it.Name));
    }

    // Ganti desain dengan hasil muat ulangnya; jumlah salinan dan nama tetap.
    void Replace(Sticker old, Sticker n)
    {
        if (old == null || n == null) return; // Pagar pengaman

        n.Copies = old.Copies;
        n.Name = old.Name;
        n.Hidden = old.Hidden;
        n.OwnCut = old.OwnCut;
        
        int idx = items.IndexOf(old);
        if (idx >= 0)
        {
            // Hanya ganti jika old masih ada di items. Daftar desain melepas baris yang diganti; tanpa syncingList, List_SelectionChanged ikut
            // melepas stiker terpilih (uji dengan mouse 2026-11-09). Redraw sesudahnya memilih desain baru di daftar.
            syncingList = true;
            items[idx] = n;
            syncingList = false;
        }
        
        clip = [.. clip.Select(c => c.S == old ? (n, c.Rot, c.X, c.Y, c.Sheet) : c)];
    }

    void Nest_Click(object s, RoutedEventArgs e) => Arrange();

    void Rows_Changed(object s, RoutedEventArgs e) { if (!restoring && items.Count > 0) Arrange(); }

    // Garis cross mengubah kotak stiker dan celahnya, jadi lembar langsung disusun ulang (seperti Hemat/Rapi).
    void Cross_Changed(object s, SelectionChangedEventArgs e) { if (IsLoaded && !restoring && items.Count > 0) Arrange(); }

    void Arrange()
    {
        CancelDrag(); // file CDR bisa selesai dimuat saat stiker sedang ditarik
        // Ctrl+L atau menu saat kursor masih di kotak lebar desain: angka yang baru diketik ikut dipakai.
        CommitTyping();
        wrapCols = 1;
        if (items.Count == 0) { Redraw(Lang.T("NestFirst")); return; }
        if (!CutsValid()) return;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            (Cross.Kind, Cross.Mm) = (CrossBox.SelectedIndex, CrossMm); // dipakai gambar lembar dan semua export
            Cut kiss = Kiss, die = Die;
            double bleed = BleedMm;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                Cut itKiss = it.OwnCut ? it.LoadedKiss : kiss;
                Cut itDie = it.OwnCut ? it.LoadedDie : die;
                if (it.WidthMm > 0 && (Math.Abs(it.LoadedW - it.WidthMm) > 1e-6 || it.LoadedKiss != itKiss || it.LoadedDie != itDie
                    || (it.Pdf == null && it.LoadedBleed != bleed)))
                {
                    var n = Loader.Reload(it, itKiss, itDie, bleed);
                    Replace(it, n);
                    Nest.SwapDesign(sheets, it, n);
                }
            }
            sheetW = CW;
            sheets = RowsBox.IsChecked == true ? Nest.Rows(items, sheetW, CH, MarginMm, GapMm, out tooBig, HasRegMarks) : Nest.Run(items, sheetW, CH, MarginMm, GapMm, out tooBig, HasRegMarks);
            sheetH = sheets.Select(_ => CH).ToList();
            CheckAll();
            ClearSel();
            clip = []; // posisi yang disalin tidak berlaku lagi
            clipSheet = -1;
            Redraw(sheets.Count > 0 ? Summary() : "");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, App.Brand); }
        finally { Mouse.OverrideCursor = null; }
        Commit();
        FreeMemory();
    }

    // Bitmap resolusi penuh dari Loader.Load sudah jadi sampah, tetapi GC tidak jalan sendiri saat aplikasi diam
    // (JPG 24 MP: RAM tetap ±220 MB). Bitmap WPF dilepas lewat finalizer; Aggressive mengembalikan memori heap besar
    // ke Windows saat itu juga. 19 desain uji: 395 -> 70 MB, ±40 ms (D4).
    static void FreeMemory() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Aggressive, true, true); }

    // Penuhi lembar: jumlah per desain ikut hasil, supaya daftar desain dan susun ulang memakai angka yang sama.
    // Ada stiker terpilih: hanya desain stiker itu yang ditambah (daftar tugas leader, keputusan user 2026-11-08); tanpa pilihan, semua desain bergiliran.
    void Compact_Click(object s, RoutedEventArgs e)
    {
        if (sheets.Count == 0) return;
        var only = sels.Select(p => p.S).ToHashSet();
        int added;
        if (RowsBox.IsChecked == true)
        {
            sheets = Nest.FillRows(items, sheetW, CH, MarginMm, GapMm, out added, HasRegMarks, only.Count > 0 ? only : null);
            sheetH = sheets.Select(_ => CH).ToList();
            ClearSel();
        }
        else added = Nest.Fill(sheets, only.Count > 0 ? only : items, sheetW, CH, MarginMm, GapMm, HasRegMarks);
        AfterAdd(only.Count > 0 ? Lang.T("FilledSel", added, string.Join(", ", only.Select(d => d.Name).Distinct())) : Lang.T("Filled", added));
    }

    // Akhir aksi yang menambah stiker: jumlah per desain ikut hasil, lalu periksa, gambar ulang, dan simpan langkah urungkan.
    void AfterAdd(string msg)
    {
        CountCopies();
        CheckAll();
        Redraw(msg + "  " + Summary());
        Commit();
    }

    void CountCopies()
    {
        foreach (var it in items) if (sheets.Sum(sh => sh.Count(p => p.S == it)) is > 0 and var n) it.Copies = n; // yang tidak muat sama sekali tetap
        List.Items.Refresh();
    }

    // Pilih satu stiker (buang pilihan lain). sel = primer untuk panel info.
    void SelectOne(Placed? p)
    {
        sels.Clear();
        sel = p;
        if (p != null) sels.Add(p);
    }

    // Tambah/buang satu stiker dari pilihan (Ctrl+klik). sel = yang terakhir disentuh.
    void Toggle(Placed p)
    {
        if (!sels.Add(p)) { sels.Remove(p); sel = sels.FirstOrDefault(); }
        else sel = p;
    }

    void ClearSel() { sels.Clear(); sel = null; }

    string SelWho => sels.Count > 1 ? Lang.T("NStickers", sels.Count) : sel!.S.Name;

    // Lembar yang berisi stiker terpilih: pilihan bisa lintas lembar.
    IEnumerable<Canvas> SelCanvases() => canvases.Where((_, i) => i < sheets.Count && sheets[i].Any(sels.Contains));

    // Duplikat kanvas: hasil edit ikut tersalin, beda dengan menaikkan jumlah lalu Susun. WrapPanel menaruh lembar baru di kanan lembar asal,
    // atau di bawah bila baris penuh.
    void DuplicateSheet(int i)
    {
        if (i < 0 || i >= sheets.Count || sheets[i].Count == 0) return;
        Nest.CopySheet(sheets, sheetH, i);
        Renumber(x => x > i ? x + 1 : x);
        ClearSel();
        AfterAdd(Lang.T("SheetDuped", i + 1, i + 2));
        var added = canvases[i + 1];
        Dispatcher.BeginInvoke(new Action(added.BringIntoView), DispatcherPriority.Loaded);
    }

    // Ctrl+C: semua stiker yang dipilih, urut dari kiri atas; bila tidak ada yang dipilih, kanvas yang terakhir diklik.
    void CopySel()
    {
        if (sheets.Count == 0) return;
        clipSheet = Math.Clamp(selSheet, 0, sheets.Count - 1);
        clip = SelItems();
        Redraw(sel == null ? Lang.T("SheetCopied", clipSheet + 1) : Lang.T("StickerCopied", SelWho));
    }

    // Ctrl+V: kanvas yang disalin diduplikat; stiker ditempel di kanan aslinya. Salinannya terpilih; untuk satu stiker, Ctrl+V berikutnya berlanjut dari sana.
    // Beberapa stiker: semua atau tidak sama sekali.
    void Paste()
    {
        if (clipSheet < 0 || clipSheet >= sheets.Count || clip.Any(c => c.Sheet >= sheets.Count || !items.Contains(c.S))) { Redraw(Lang.T("PasteEmpty")); return; }
        if (clip.Count == 0) { DuplicateSheet(clipSheet); return; }
        List<(Sticker S, int Rot, double X, double Y, int Sheet)> src = clip is [var one] && sel?.S == one.S ? [(one.S, one.Rot, sel.X, sel.Y, sheets.FindIndex(sh => sh.Contains(sel!)))] : clip;
        PasteItems(src, "PasteFull", "Pasted");
    }

    // Semua stiker terpilih, urut dari kiri atas, beserta lembarnya.
    List<(Sticker S, int Rot, double X, double Y, int Sheet)> SelItems() =>
        [.. sels.OrderBy(p => p.Y).ThenBy(p => p.X).Select(p => (p.S, p.Rot, p.X, p.Y, sheets.FindIndex(sh => sh.Contains(p))))];

    // Tiap salinan di kanan aslinya; satu saja tidak muat = tidak ada yang ditambahkan. Salinannya jadi pilihan baru, satu langkah urungkan.
    void PasteItems(List<(Sticker S, int Rot, double X, double Y, int Sheet)> src, string full, string done)
    {
        if (Nest.PasteAll(sheets, sheetH, src, sheetW, MarginMm, GapMm, HasRegMarks) is not { } added) { Redraw(Lang.T(full)); return; }
        sels.Clear();
        sels.UnionWith(added);
        sel = added[^1];
        selSheet = sheets.FindIndex(sh => sh.Contains(added[^1]));
        AfterAdd(Lang.T(done, SelWho));
    }

    // Ctrl+D: duplikat semua stiker terpilih, tiap salinan di lembar aslinya. Salinan pakai Sticker yang sama (artwork & geometri tidak digandakan). Asli tidak berubah.
    void DuplicateSel() { if (sels.Count > 0) PasteItems(SelItems(), "DupFull", "Duplicated"); }

    void Copy_Click(object s, RoutedEventArgs e) => CopySel();
    void Paste_Click(object s, RoutedEventArgs e) => Paste();

    void EditSel(Action<Placed> act)
    {
        if (sels.Count == 0) return;
        foreach (var p in sels) act(p);
        CheckSel();
        Redraw(Summary());
        Commit();
    }

    // Jadikan grup (permintaan Yansen 2026-12-07): isi lembar i menjadi satu desain seukuran lembar, lalu bisa disusun berulang di kertas lain
    // (mis. layout A5 ke A3+). Stiker di dalamnya keluar dari jumlah desainnya, supaya Susun otomatis tidak menaruhnya dua kali.
    // Grup diam di pojok lembar; di kertas yang sama ia keluar margin (merah) sampai kertas diganti.
    void GroupSheet(int i)
    {
        var ps = sheets[i];
        if (ps.Count == 0) return;
        if (ps.Any(p => p.Bad)) { Redraw(Lang.T("GroupBad")); return; } // di dalam grup, tanda merah tidak diperiksa lagi
        var g = Loader.GroupOf(ps, sheetW, sheetH[i], Lang.T("GroupName", PaperBox.SelectedItem as string ?? "Custom", i + 1));
        foreach (var d in ps.Select(p => p.S).Distinct().ToList()) d.Copies = Math.Max(0, d.Copies - ps.Count(p => p.S == d));
        items.Add(g);
        sheets[i] = [new Placed { S = g }];
        List.Items.Refresh();
        ClearSel();
        CheckAll();
        Redraw(Lang.T("GroupMade", ps.Count));
        Commit();
    }

    // Grup dikunci: editor garis, opsi garis, pisah item, dan ubah ukuran memuat ulang file sumber, yang tidak dimiliki grup.
    bool Locked(Sticker st)
    {
        if (st.Group == null) return false;
        Redraw(Lang.T("GroupLocked"));
        return true;
    }

    void DeleteSel()
    {
        if (sels.Count == 0) return;
        var designs = sels.Select(p => p.S).ToHashSet();
        foreach (var p in sels) foreach (var sh in sheets) sh.Remove(p); // pilihan bisa lintas lembar
        // Jumlah di daftar ikut, supaya Susun otomatis tidak mengembalikan stiker yang baru dihapus. Bisa menjadi 0; desainnya tetap di daftar.
        foreach (var d in designs) d.Copies = sheets.Sum(sh => sh.Count(p => p.S == d));
        List.Items.Refresh();
        ClearSel();
        DropEmpty();
        CheckAll();
        Redraw(sheets.Count > 0 ? Summary() : "");
        Commit();
    }

    // Putar 90°, lalu snap ke posisi kosong terdekat (tidak menabrak, jarak antar stiker tetap) di lembar tempat stiker berada: pilihan bisa lintas lembar.
    // Yang tidak punya tempat tetap seperti semula.
    void RotateSel()
    {
        Placed? stuck = null;
        foreach (var p in sels)
        {
            int i = sheets.FindIndex(sh => sh.Contains(p));
            if (!Nest.Turn(sheets[i], p, sheetW, sheetH[i], MarginMm, GapMm, HasRegMarks)) stuck = p;
        }
        EditSel(_ => { });
        if (stuck != null) Redraw(Lang.T("NoRoomTurn", stuck.S.Name));
    }
    void Rotate_Click(object s, RoutedEventArgs e) => RotateSel();

    void DeletePlaced_Click(object s, RoutedEventArgs e) => DeleteSel();
    void Exit_Click(object s, RoutedEventArgs e) => Close();

    // Ctrl+L, Ctrl+E, atau menu saat kursor masih di kotak isian: angka yang baru diketik ikut dipakai. Kotak lebar di daftar desain memakai binding;
    // kotak lebar dan tinggi di panel Pilihan baru berlaku saat ditinggalkan, jadi diterapkan di sini (temuan tinjauan rasio bebas 2026-11-07).
    void CommitTyping()
    {
        var box = FocusManager.GetFocusedElement(this) as TextBox;
        box?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (box == SelSizeBox) SelSize_LostFocus(box, new RoutedEventArgs());
        else if (box == SelHeightBox) SelHeight_LostFocus(box, new RoutedEventArgs());
    }

    // Sebelum file keluar: operator tahu bila ada stiker bertanda merah di lembar yang diexport.
    bool ReadyToExport(IEnumerable<List<Placed>> chosen) => !chosen.Any(x => x.Any(p => p.Bad))
        || MessageBox.Show(Lang.T("ExportBad"), App.Brand, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    // File tujuan terkunci (masih terbuka di program lain), disk penuh, atau folder tanpa izin: pesan untuk operator, bukan pesan teknis.
    internal static string SaveFail(Exception ex) => ex is IOException or UnauthorizedAccessException ? Lang.T("SaveFail") : ex.Message;

    // Satu tombol export (daftar tugas leader, keputusan user 2026-11-08): tombol Export dan Ctrl+E membuka dialog; Ctrl+Shift+E membuka dialog dengan
    // JPG terpilih. Dialog memilih format (PDF untuk cetak dan potong, SVG per layer untuk CorelDRAW, JPG untuk customer), isi file
    // (print + cutting, print saja, cutting saja), lembar, dan tanda registrasi (bawaan mati; di layar tetap mengikuti menu Tampilan).
    void Export_Click(object s, RoutedEventArgs e) => ExportDialog(ExportKind.Pdf);

    void ExportDialog(ExportKind start)
    {
        CommitTyping();
        if (sheets.Count == 0) { MessageBox.Show(Lang.T("NestFirst"), App.Brand); return; }
        if (!NumbersValid()) return;
        var w = new ExportWindow([.. sheets.Select(sh => Nest.Stickers(sh).Count())], start) { Owner = this };
        if (w.ShowDialog() != true) return;
        var chosen = w.Sheets;
        if (!ReadyToExport(chosen.Select(i => sheets[i]))) return;
        string ext = w.Kind switch { ExportKind.Svg => "svg", ExportKind.Jpg => "jpg", _ => "pdf" };
        string name = w.Kind == ExportKind.Jpg ? "preview" : !w.Cuts ? "print" : !w.Art ? "cutting" : "layout";
        var dlg = new SaveFileDialog { Filter = $"{ext.ToUpperInvariant()}|*.{ext}", FileName = $"{name}.{ext}" };
        if (dlg.ShowDialog() != true) return;
        // File per lembar (nama-3.svg) tidak ditanyakan dialog simpan, yang hanya memeriksa nama yang diketik: tanya sebelum menimpa job lain.
        if (w.Kind != ExportKind.Pdf)
        {
            var nums = SheetNumbers(chosen);
            var taken = chosen.Select((_, i) => Export.SheetFile(dlg.FileName, chosen.Count, i, nums)).Where(f => f != dlg.FileName && File.Exists(f)).ToList();
            if (taken.Count > 0 && MessageBox.Show(Lang.T("FilesExist", string.Join(", ", taken.Select(Path.GetFileName))), App.Brand,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        }
        RunExport(w.Kind, chosen, w.Art, w.Cuts, w.RegMarks, dlg.FileName);
    }

    // Nomor lembar asli untuk nama file (centang hanya lembar 3 dari 5: nama-3.svg); layout satu lembar memakai nama yang dipilih apa adanya.
    List<int>? SheetNumbers(List<int> chosen) => sheets.Count == 1 ? null : chosen.Select(i => i + 1).ToList();

    // Tulis file untuk lembar terpilih (indeks); file per lembar (SVG, JPG) memakai nomor lembar aslinya. Dipisah dari dialog supaya bisa diuji.
    void RunExport(ExportKind kind, List<int> chosen, bool art, bool cuts, bool marks, string path)
    {
        var pick = chosen.Select(i => sheets[i]).ToList();
        var hs = chosen.Select(i => sheetH[i]).ToList();
        var nums = SheetNumbers(chosen);
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            Redraw(kind switch
            {
                ExportKind.Pdf => string.Join("  ", Export.Pdf(path, pick, sheetW, hs, marks, MarginMm, art, cuts).Prepend(Lang.T("Saved", path))),
                ExportKind.Svg => Lang.T("FilesSaved", ExportSvg.Svg(path, pick, sheetW, hs, MarginMm, marks, art, cuts, nums).Count, Path.GetDirectoryName(path)!),
                _ => Lang.T("FilesSaved", Export.Preview(path, pick, sheetW, hs, MarginMm, marks, nums).Count, Path.GetDirectoryName(path)!),
            });
        }
        catch (Exception ex) { MessageBox.Show(SaveFail(ex), App.Brand); }
        finally { Mouse.OverrideCursor = null; }
    }

    void Paper_Changed(object s, SelectionChangedEventArgs e)
    {
        if (restoring) return;
        if (PaperBox.SelectedItem is string k && Paper.Sizes.TryGetValue(k, out var sz)) { CanvasW.Text = F(sz.W); CanvasH.Text = F(sz.H); }
        ClearLayout();
        if (IsLoaded && items.Count > 0) Arrange();
    }

    void PaperRot_Click(object s, RoutedEventArgs e)
    {
        (CanvasW.Text, CanvasH.Text) = (CanvasH.Text, CanvasW.Text);
        ClearLayout();
        if (items.Count > 0) Arrange();
    }

    // Satuan tampilan (daftar tugas 2026-11-20): angka di semua kotak panjang ditulis ulang dalam satuan baru; nilai mm di baliknya tetap.
    void Unit_Click(object s, RoutedEventArgs e)
    {
        int idx = int.Parse((string)((MenuItem)s).Tag);
        TextBox[] boxes = [CanvasW, CanvasH, MarginBox, KissOff, KissSm, DieOff, DieSm, GapBox, BleedBox, WidthBox, CrossMmBox,
            SelSizeBox, SelHeightBox, OwnKissOff, OwnKissSm, OwnDieOff, OwnDieSm];
        var mm = boxes.Select(b => MmText.Parse(b.Text)).ToList(); // dibaca dengan satuan lama
        Units.Index = idx;
        restoring = true; // TextChanged tidak menyusun atau menandai ulang: nilainya sama
        try { for (int i = 0; i < boxes.Length; i++) if (mm[i] is { } v) boxes[i].Text = F(v); }
        finally { restoring = false; }
        foreach (var m in UnitMenu.Items.OfType<MenuItem>()) m.IsChecked = m == s;
        Lang.Apply(Lang.Code); // label "(mm)" di panel
        List.Items.Refresh();
        Redraw(sheets.Count > 0 ? Summary() : "");
    }

    void Lang_Click(object s, RoutedEventArgs e)
    {
        var code = (string)((MenuItem)s).Tag;
        LangId.IsChecked = code == "id";
        LangEn.IsChecked = code == "en";
        Lang.Apply(code);
        List.Items.Refresh(); // penanda garis di daftar desain ditulis sekali saat barisnya dibuat
        Redraw(sheets.Count > 0 ? Summary() : "");
    }

    void RegMarksMenu_Click(object s, RoutedEventArgs e)
    {
        // IsCheckable: WPF sudah mengubah IsChecked saat diklik. Stiker di area pindai tanda jadi merah; Susun otomatis memindahkannya.
        CheckAll();
        Redraw(sheets.Count > 0 ? Summary() : "");
        Commit();
    }

    void Window_Loaded(object s, RoutedEventArgs e)
    {
        Redraw();
        Fit();
        Commit(); // keadaan awal (kosong) untuk undo

        // Tampilkan Home Page jika aplikasi dibuka tanpa file (startFiles kosong)
        ShowHome(startFiles.Length == 0);

        if (startFiles.Length > 0) AddFiles(startFiles);
        else RecoverSession();
        sessionTimer.Tick += KeepSession;
        sessionTimer.Start();
    }

    // ---- File: drag & drop ----
    internal static string[] Dropped(DragEventArgs e) => // juga dipakai area drop halaman depan
        e.Data.GetData(DataFormats.FileDrop) is string[] f ? f.Where(x => Exts.Contains(Path.GetExtension(x).ToLowerInvariant())).ToArray() : [];

    public void Window_DragOver(object s, DragEventArgs e)
    {
        // Jika WelcomePanel sedang tampil, jangan tampilkan efek drop di luar border
        if (HomePage.Visibility == Visibility.Visible)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        bool ok = Dropped(e).Length > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    public void Window_DragLeave(object s, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    public void Window_Drop(object s, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        
        // TAMBAHKAN INI: Jika WelcomePanel sedang tampil, abaikan drop di luar border
        if (HomePage.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            return;
        }

        var files = Dropped(e);
        if (files.Length > 0) AddFiles(files);
        e.Handled = true;
    }

    // ---- Tampilan: zoom & geser ----
    void Fit_Click(object s, RoutedEventArgs e) => Fit();
    void ZoomIn_Click(object s, RoutedEventArgs e) => ZoomAt(ZoomSlider.Value * 1.25);
    void ZoomOut_Click(object s, RoutedEventArgs e) => ZoomAt(ZoomSlider.Value / 1.25);

    void Fit()
    {
        double h = sheetH.Count > 0 ? sheetH.Max() : CH, w = sheets.Count > 0 ? sheetW : CW;
        double k = Math.Min((View.ViewportHeight - 110) / h, (View.ViewportWidth - 80) / w); // DIP per mm
        wrapCols = 1;
        if (k > 0) ZoomSlider.Value = Math.Clamp(k / (96 / 25.4) * 100, ZoomSlider.Minimum, ZoomSlider.Maximum);
        LimitWrap();
    }

    // Zoom dengan titik lembar di bawah kursor tetap di tempat. Titiknya diukur pada lembar, bukan dihitung dari offset gulir, karena saat zoom
    // lembar bisa pindah baris (WrapPanel) dan isi yang lebih kecil dari tampilan berada di tengah.
    void ZoomAt(double pct, Point? at = null)
    {
        pct = Math.Clamp(pct, ZoomSlider.Minimum, ZoomSlider.Maximum);
        var p = at ?? new Point(View.ViewportWidth / 2, View.ViewportHeight / 2);
        var c = SheetNear(p);
        var mm = c == null ? p : View.TransformToDescendant(c).Transform(p);
        ZoomSlider.Value = pct;
        View.UpdateLayout();
        if (c == null) return;
        var now = c.TransformToAncestor(View).Transform(mm);
        View.ScrollToHorizontalOffset(View.HorizontalOffset + now.X - p.X);
        View.ScrollToVerticalOffset(View.VerticalOffset + now.Y - p.Y);
    }

    // Lembar yang paling dekat dengan titik di tampilan. Lembar yang baru digambar dan belum masuk pohon tampilan dilewati.
    Canvas? SheetNear(Point p) => canvases.Where(c => c.IsLoaded).MinBy(c =>
    {
        var box = c.TransformToAncestor(View).TransformBounds(new Rect(0, 0, c.Width, c.Height));
        double dx = Math.Max(0, Math.Max(box.Left - p.X, p.X - box.Right)), dy = Math.Max(0, Math.Max(box.Top - p.Y, p.Y - box.Bottom));
        return dx * dx + dy * dy;
    });

    void Zoom_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        zoom.ScaleX = zoom.ScaleY = e.NewValue / 100 * 96 / 25.4; // 100% = ukuran asli
        unzoom.ScaleX = unzoom.ScaleY = 1 / zoom.ScaleX;
        LimitWrap();
        if (ZoomText != null) ZoomText.Text = $"{e.NewValue:0}%";
        if (HorizontalRuler != null) Dispatcher.BeginInvoke(new Action(UpdateRulers), DispatcherPriority.Loaded);
    }

    void Rulers_Click(object s, RoutedEventArgs e)
    {
        bool visible = RulerToggle.IsChecked == true;
        RulerRow.Height = visible ? new GridLength(22) : new GridLength(0);
        RulerColumn.Width = visible ? new GridLength(34) : new GridLength(0);
        RulerCorner.Visibility = HorizontalRuler.Visibility = VerticalRuler.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(new Action(UpdateRulers), DispatcherPriority.Loaded);
    }

    void View_ScrollChanged(object s, ScrollChangedEventArgs e)
    {
        LimitWrap();
        UpdateRulers();
        if (drag is { Moved: true }) DragToCursor(); // digulir atau di-zoom selagi menarik: kursor diam, tetapi lembarnya bergeser. Klik tanpa gerakan tetap bukan tarikan
    }

    // WrapPanel di dalam ScrollViewer mendapat lebar tak terbatas, jadi lembar tidak pernah turun ke bawah. Batasi selebar tampilan.
    // Jumlah lembar per baris hanya bertambah (saat zoom out dan muat), supaya zoom in tidak memindahkan lembar ke baris lain: lembar yang
    // melebihi tampilan digeser. Pas layar, Susun, dan perubahan lebar tampilan menghitungnya dari awal.
    // ViewportWidth baru terbarui setelah ini: LimitWrap dipanggil oleh ScrollChanged.
    void View_SizeChanged(object s, SizeChangedEventArgs e) { if (e.WidthChanged) wrapCols = 1; }

    const double SheetPad = 18;
    double headW;
    void LimitWrap()
    {
        if (Sheets == null || canvases.Count == 0) return;
        // Saat zoom kecil judul lembar lebih lebar dari lembarnya. Judul yang belum diukur (baru digambar) memakai ukuran terakhir.
        if (canvases.Max(c => ((Panel)c.Parent).Children[0].DesiredSize.Width) is > 0 and var head) headW = head;
        double room = View.ViewportWidth - Sheets.Margin.Left - Sheets.Margin.Right, cell = Math.Max(canvases[0].Width * zoom.ScaleX, headW) + 2 * SheetPad + 1; // + 1: lebar tepat bisa kalah oleh pembulatan piksel, lalu lembar turun baris
        wrapCols = Math.Max(wrapCols, (int)(room / cell));
        Sheets.MaxWidth = Math.Max(room, wrapCols * cell);
    }

    void UpdateRulers()
    {
        if (HorizontalRuler == null || VerticalRuler == null) return;
        HorizontalRuler.Scale = VerticalRuler.Scale = zoom.ScaleX;
        if (canvases.Count == 0 || !canvases[0].IsLoaded)
        {
            HorizontalRuler.Origin = VerticalRuler.Origin = 0;
            HorizontalRuler.InvalidateVisual();
            VerticalRuler.InvalidateVisual();
            return;
        }
        try
        {
            var origin = canvases[0].TransformToAncestor(View).Transform(new Point(0, 0));
            HorizontalRuler.Origin = origin.X;
            VerticalRuler.Origin = origin.Y;
        }
        catch (InvalidOperationException) { return; }
        HorizontalRuler.InvalidateVisual();
        VerticalRuler.InvalidateVisual();
    }

    void View_Wheel(object s, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        ZoomAt(ZoomSlider.Value * (e.Delta > 0 ? 1.1 : 1 / 1.1), e.GetPosition(View));
        e.Handled = true;
    }

    void Tool_Checked(object s, RoutedEventArgs e)
    {
        tool = s == ToolHand ? Tool.Hand : s == ToolZoom ? Tool.Zoom : Tool.Move;
        if (View != null) UpdateCursor();
    }

    void UpdateCursor() =>
        View.Cursor = panning || space || tool == Tool.Hand ? Cursors.SizeAll : tool == Tool.Zoom ? Cursors.Cross : null;

    static bool OnScrollBar(object src)
    {
        for (var d = src as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
            if (d is ScrollBar) return true;
        return false;
    }

    // Geser: alat Hand, tahan Spasi, atau tombol tengah mouse. Zoom: alat Zoom (Alt = perkecil).
    void View_PreviewDown(object s, MouseButtonEventArgs e)
    {
        if (OnScrollBar(e.OriginalSource)) return;
        var pos = e.GetPosition(View);
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && (space || tool == Tool.Hand)))
        {
            panning = true;
            panFrom = pos;
            (panH, panV) = (View.HorizontalOffset, View.VerticalOffset);
            View.CaptureMouse();
            UpdateCursor();
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Left && tool == Tool.Zoom)
        {
            ZoomAt(ZoomSlider.Value * (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? 1 / 1.25 : 1.25), pos);
            e.Handled = true;
        }
    }

    void View_PreviewMove(object s, MouseEventArgs e)
    {
        if (!panning) return;
        var d = e.GetPosition(View) - panFrom;
        View.ScrollToHorizontalOffset(panH - d.X);
        View.ScrollToVerticalOffset(panV - d.Y);
    }

    void View_PreviewUp(object s, MouseButtonEventArgs e)
    {
        if (!panning) return;
        panning = false;
        View.ReleaseMouseCapture();
        UpdateCursor();
        e.Handled = true;
    }

    // Capture hilang saat menggeser (Alt+Tab, dialog): tanpa ini tampilan terus mengikuti kursor walau tombol sudah dilepas.
    // Hanya capture milik View sendiri: tarikan stiker yang kalah oleh tombol tengah juga melapor lewat sini, dan saat itu geser baru mulai.
    void View_Lost(object s, MouseEventArgs e)
    {
        if (!panning || e.OriginalSource != View) return;
        panning = false;
        UpdateCursor();
    }

    // Alt+Tab saat Spasi atau Alt ditahan: lepas tombolnya tidak pernah sampai ke jendela ini. Mode geser dilepas di sini, dan Alt berikutnya
    // tidak lagi ditahan, jadi menu tetap terbuka dengan Alt seperti biasa.
    void Window_Deactivated(object s, EventArgs e)
    {
        altUsed = false;
        if (!space) return;
        space = false;
        UpdateCursor();
    }

    // ---- Keyboard, gaya Photoshop ----
    void Window_KeyDown(object s, KeyEventArgs e)
    {
        if (drag != null || sizing >= 0 || band != null) // mouse masih ditahan: Ctrl+Z, Delete, dan lainnya menunggu stiker dilepas; Esc membatalkan
        {
            if (e.Key == Key.Escape && CancelDrag()) Redraw();
            DragToCursor();
            e.Handled = true;
            return;
        }
        bool typing = Keyboard.FocusedElement is TextBox; // Ctrl+Z/Y di kotak teks = undo teks bawaan
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.E) ExportDialog(ExportKind.Jpg);
            else if (e.Key == Key.S) SaveProject(true);
            else if (e.Key == Key.O) OpenProject_Click(s, e);
            else if (e.Key == Key.Z && !typing) Redo();
            else return;
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.Z when !typing: Undo(); break;
                case Key.Y when !typing: Redo(); break;
                case Key.C when !typing: CopySel(); break;
                case Key.V when !typing: Paste(); break;
                case Key.D when !typing: DuplicateSel(); break;
                case Key.A when !typing: SelectAll(); break;
                case Key.O: case Key.I: Add_Click(s, e); break; // Ctrl+I = Import di CorelDRAW
                case Key.S: SaveProject(false); break;
                case Key.E: Export_Click(s, e); break;
                case Key.L: Arrange(); break;
                case Key.D0: case Key.NumPad0: Fit(); break;
                case Key.OemPlus: case Key.Add: ZoomAt(ZoomSlider.Value * 1.25); break;
                case Key.OemMinus: case Key.Subtract: ZoomAt(ZoomSlider.Value / 1.25); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        // Enter di kotak ukuran panel Pilihan langsung menerapkan.
        if (e.Key == Key.Enter && (e.OriginalSource == SelSizeBox || e.OriginalSource == SelHeightBox)) { CommitTyping(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBox) return;
        // Del di daftar desain = tombol tempat sampah di baris itu.
        if (e.Key == Key.Delete && e.OriginalSource is ListBoxItem { DataContext: Sticker } row) { RemoveItem_Click(row, e); e.Handled = true; return; }
        // Kotak pilihan kertas dan daftar desain (audit 2026-11-09, G4): panah, huruf, Spasi, dan Delete milik kontrol itu (Del pada baris desain sudah ditangani di atas). F4 tetap Pas layar di daftar desain;
        // di kotak pilihan F4 membuka daftarnya. Tombol biasa tidak dikecualikan, supaya Delete dan R tetap jalan sesudah tombol diklik.
        if (e.OriginalSource is ComboBox or ComboBoxItem || e.OriginalSource is ListBox or ListBoxItem && e.Key != Key.F4) return;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        switch (e.Key)
        {
            case Key.Space: if (!space) { space = true; UpdateCursor(); } break;
            case Key.V: ToolMove.IsChecked = true; break;
            case Key.H: ToolHand.IsChecked = true; break;
            case Key.Z: ToolZoom.IsChecked = true; break;
            case Key.F4 when Keyboard.FocusedElement is not ComboBox: Fit(); break; // F4 / Shift+F4 seperti CorelDRAW
            case Key.Delete when sel != null: DeleteSel(); break;
            case Key.R when sel != null: RotateSel(); break;
            case Key.Escape when sels.Count > 0: ClearSel(); Redraw(); break; // Esc melepas pilihan (G7); saat menarik, Esc membatalkan tarikan (di atas)
            case Key.Left when sel != null: EditSel(p => p.X -= step); break;
            case Key.Right when sel != null: EditSel(p => p.X += step); break;
            case Key.Up when sel != null: EditSel(p => p.Y -= step); break;
            case Key.Down when sel != null: EditSel(p => p.Y += step); break;
            default: return;
        }
        e.Handled = true;
    }

    void Window_KeyUp(object s, KeyEventArgs e)
    {
        if (drag != null && e.Key is Key.LeftShift or Key.RightShift) DragToCursor();
        if (altUsed && e.SystemKey is Key.LeftAlt or Key.RightAlt)
        {
            altUsed = false;
            TrackDrag();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Space || !space) return;
        space = false;
        UpdateCursor();
        e.Handled = true;
    }

    // ---- Pilih, seret, dan atur ukuran stiker (alat Move) ----
    const double HandlePx = 9;

    static Point Corner(Placed p, int corner) => new(corner is 1 or 2 ? p.X + p.BW : p.X, corner is 2 or 3 ? p.Y + p.BH : p.Y);

    void AddHandles(Canvas c, Placed p)
    {
        for (int i = 0; i < 4; i++)
        {
            var at = Corner(p, i);
            var h = new System.Windows.Shapes.Rectangle
            {
                Width = HandlePx, Height = HandlePx, Fill = Brushes.White, Stroke = (Brush)FindResource("Accent"), StrokeThickness = 1.5, Tag = i,
                Cursor = i % 2 == 0 ? Cursors.SizeNWSE : Cursors.SizeNESW, RenderTransform = unzoom, RenderTransformOrigin = new Point(0.5, 0.5)
            };
            Canvas.SetLeft(h, at.X - HandlePx / 2);
            Canvas.SetTop(h, at.Y - HandlePx / 2);
            c.Children.Add(h);
        }
    }

    void HideHandles()
    {
        foreach (var h in canvases[selSheet].Children.OfType<System.Windows.Shapes.Rectangle>()) if (h.Tag is int) h.Visibility = Visibility.Collapsed;
    }

    // Pratinjau selagi titik pojok ditarik: hanya stiker ini yang diskala. Garis potong dihitung ulang saat mouse dilepas (EndResize).
    void SizeTo(Point pt)
    {
        var (c, p) = (canvases[selSheet], sel!);
        if (sizeTip == null)
        {
            if ((pt - Corner(p, sizing)).Length * zoom.ScaleX < 2) return; // klik tanpa menarik tidak mengubah ukuran
            HideHandles();
            sizeTip = new Border
            {
                Background = (Brush)FindResource("Ink0"), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 2, 6, 2), IsHitTestVisible = false,
                RenderTransform = unzoom, Child = new TextBlock { Foreground = (Brush)FindResource("Text") }
            };
            c.Children.Add(sizeTip);
        }
        (sizeW, sizeH, sizeBox) = Nest.ResizeTo(p, sizing, pt.X, pt.Y, sheetW, sheetH[selSheet], MarginMm, LockRatio.IsChecked != true);
        foreach (var el in c.Children.OfType<FrameworkElement>()) if (el.Tag == p) el.RenderTransform = Nest.Xf(p, sizeBox.Width / p.BW, sizeBox.Height / p.BH, sizeBox.X, sizeBox.Y);
        var (aw, ah) = p.Rot % 180 == 0 ? (sizeW, sizeH) : (sizeH, sizeW);
        ((TextBlock)sizeTip.Child).Text = $"{F(aw)} × {F(ah)} {Units.Name}";
        sizeTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(sizeTip, Math.Clamp(pt.X + 12 * unzoom.ScaleX, 0, Math.Max(0, c.Width - sizeTip.DesiredSize.Width * unzoom.ScaleX)));
        Canvas.SetTop(sizeTip, Math.Clamp(pt.Y + 12 * unzoom.ScaleX, 0, Math.Max(0, c.Height - sizeTip.DesiredSize.Height * unzoom.ScaleX)));
    }

    // Mouse dilepas: ukuran hanya berlaku untuk stiker ini (ResizeSel).
    void EndResize()
    {
        bool changed = sizeTip != null && sel?.S != null && (Math.Abs(sizeW - sel.S.ArtW) >= 0.05 || Math.Abs(sizeH - sel.S.ArtH) >= 0.05);
        (sizing, sizeTip) = (-1, null);
        Sheets.ReleaseMouseCapture();
        if (!changed) { Redraw(); return; }
        var (box, w, h) = (sizeBox, sizeW, sizeH);
        ResizeSel([sel!], _ => (w, h), _ => box.TopLeft);
    }

    // Ubah lebar artwork stiker terpilih saja (keputusan user 2026-11-07): stiker lain dengan desain sama tidak ikut, karena desainnya dipisah menjadi baris
    // baru (Nest.Split). Garis potong dihitung ulang dengan offset, Halus, dan bleed yang dimuat, walau panel sudah diubah. Tiap stiker ditaruh di at(p).
    // Supaya tidak menumpuk (permintaan user 2026-11-09, Nest.MakeRoom): stiker yang ditarik (sel) diam; stiker yang ditimpanya dan sisa pilihan pindah ke
    // posisi kosong terdekat, atau ke lembar baru tepat sesudahnya. Stiker yang lebih besar dari area cetak tetap di dalam area cetak dan ditandai merah.
    // size: lebar dan tinggi artwork baru per desain; tinggi yang mengikuti proporsi sekarang berarti rasio tidak berubah.
    void ResizeSel(List<Placed> picked, Func<Sticker, (double W, double H)> size, Func<Placed, Point> at)
    {
        bool split = false, fits = true, done = false;
        int moved = 0;
        List<int> fresh = [];
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            foreach (var g in picked.GroupBy(p => p.S).ToList())
            {
                var old = g.Key;
                var (w, h) = size(old);
                var n = Loader.Reload(old, old.LoadedKiss, old.LoadedDie, old.LoadedBleed, w, h);
                if (Nest.Split(items, sheets, [.. g], old, n)) split = true;
                else { Replace(old, n); Nest.SwapDesign(sheets, old, n); }
                foreach (var p in g) (p.X, p.Y) = (at(p).X, at(p).Y);
            }
            (moved, fresh, bool tooBig) = Nest.MakeRoom(sheets, sheetH, [.. picked.OrderBy(p => p != sel)], sheetW, MarginMm, GapMm, HasRegMarks);
            fits = !tooBig;
            if (sel != null && sheets.FindIndex(sh => sh.Contains(sel)) is int at0 and >= 0) selSheet = at0; // lembar baru di depannya menggeser nomor lembar
            done = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { MessageBox.Show(ex.Message, App.Brand); }
        finally { Mouse.OverrideCursor = null; }
        List.Items.Refresh();
        CheckAll();
        var p0 = picked[0];
        var (aw, ah) = p0.Rot % 180 == 0 ? (p0.S.ArtW, p0.S.ArtH) : (p0.S.ArtH, p0.S.ArtW);
        Redraw((done ? Lang.T(fits ? "Resized" : "ResizedNoRoom", p0.S.Name, F(aw), F(ah), Units.Name) + (split ? "  " + Lang.T("ResizedSplit") : "")
            + (moved > 0 ? "  " + Lang.T("ResizedNewSheet", moved, string.Join(", ", fresh.Select(i => i + 1))) : "") + "  " : "") + Summary());
        Commit();
        FreeMemory();
    }

    void Sheets_Down(object s, MouseButtonEventArgs e)
    {
        Placed? hit = null;
        Canvas? sheet = null;
        int corner = -1;
        for (var d = e.OriginalSource as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
        {
            if (d is System.Windows.Shapes.Rectangle { Tag: int k }) corner = k;
            if (hit == null && d is FrameworkElement { Tag: Placed p }) hit = p;
            if (d is Canvas { Tag: int }) { sheet = (Canvas)d; break; }
        }
        View.Focus();
        // Fokus pindah dari kotak isian yang menggambar ulang lembar (lebar di panel Pilihan): klik ini hanya menerapkan isiannya.
        if (sheet != null && !canvases.Contains(sheet)) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        if (sheet == null) { ClearSel(); Redraw(); return; }
        selSheet = (int)sheet.Tag;

        // Klik titik pojok stiker terpilih: mulai ubah ukuran (fitur Welcome-UI).
        if (corner >= 0 && sel != null && sels.Count <= 1)
        {
            if (Locked(sel.S)) return;
            sizing = corner;
            sizeGrab = e.GetPosition(sheet) - Corner(sel, corner); // relatif terhadap pojok: stiker tidak melompat saat titiknya baru diklik
            Sheets.CaptureMouse();
            return;
        }

                if (hit != null)
        {
            if (ctrl) Toggle(hit);
            else if (!sels.Contains(hit)) SelectOne(hit);
            else sel = hit;

            if (sels.Count > 0)
            {
                dragGrab = e.GetPosition(sheet);
                drag = new DragState(sels, selSheet);
                Sheets.CaptureMouse();
            }
            
            // Pastikan Redraw dipanggil setelah sel di-set
            Redraw(); 
            return;
        }

                // Klik ruang kosong: mulai kotak seret-pilih (rubber-band) pada lembar ini.
        bool had = sels.Count > 0;
        
        bandFrom = e.GetPosition(sheet);

        if (!ctrl) ClearSel();
        
        // Panggil Redraw() untuk membersihkan seleksi lama (handles & frame)
        if (had) Redraw();

        // Kita tangkap referensi canvas yang BARU dibuat oleh Redraw()
        if (selSheet < 0 || selSheet >= canvases.Count) return;
        var activeCanvas = canvases[selSheet];

        band = new System.Windows.Shapes.Rectangle
        {
            Width = 0, Height = 0,
            Stroke = Nest.SelBrush, StrokeThickness = 0.4, StrokeDashArray = [3, 2],
            Fill = new SolidColorBrush(Color.FromArgb(32, 0, 120, 215)), IsHitTestVisible = false
        };
        Canvas.SetLeft(band, bandFrom.X);
        Canvas.SetTop(band, bandFrom.Y);
        
        // Kita gunakan Dispatcher untuk menunda penangkapan mouse (CaptureMouse)
        // sampai WPF selesai melakukan layout pada Canvas yang baru dibuat oleh Redraw().
        Dispatcher.BeginInvoke(new Action(() => 
        {
            if (band != null) Sheets.CaptureMouse();
        }), DispatcherPriority.Loaded);
    }

    void Sheets_Move(object s, MouseEventArgs e)
    {
        // Pengecekan validasi sebelum mengakses canvases
        if (sizing >= 0)
        {
            if (selSheet >= 0 && selSheet < canvases.Count)
                SizeTo(e.GetPosition(canvases[selSheet]) - sizeGrab);
            return;
        }
        
        if (band == null && drag == null) return;
        if (selSheet < 0 || selSheet >= canvases.Count) return;
        
        var c = canvases[selSheet];

        if (band != null)
        {
            var pt = e.GetPosition(c);
            
            double dx = Math.Abs(pt.X - bandFrom.X);
            double dy = Math.Abs(pt.Y - bandFrom.Y);

            // Threshold: Jangan buat kotak jika pergeseran kurang dari 3 mm
            if (band.Parent == null && dx < 3 && dy < 3) return; 

            double x = Math.Min(pt.X, bandFrom.X), y = Math.Min(pt.Y, bandFrom.Y);
            Canvas.SetLeft(band, x);
            Canvas.SetTop(band, y);
            band.Width = dx;
            band.Height = dy;
            
            // Masukkan band ke canvas yang aktif
            if (band.Parent == null && !c.Children.Contains(band)) c.Children.Add(band);
            return;
        }

        DragToCursor();
    }

    // Stiker mengikuti kursor. Satuannya mm dari lembar asal, jadi zoom dan gulir ikut terhitung; lewat lembar lain pun posisinya tetap di bawah kursor.
    void DragToCursor()
    {
        if (drag == null) return;
        var off = Mouse.GetPosition(canvases[drag.FromSheet]) - dragGrab;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) off = Nest.Straight(off); // Shift: hanya mendatar atau tegak (daftar tugas leader 2026-11-08)
        if (!drag.Moved && off != default)
        {
            HideHandles();
            // Selama ditarik, stiker terlihat di luar lembarnya dan di atas lembar lain. Redraw mengembalikan keduanya.
            foreach (var cv in SelCanvases()) { cv.ClipToBounds = false; Panel.SetZIndex((UIElement)cv.Parent, 1); }
        }
        drag.Offset = off;
        TrackDrag();
        foreach (var cv in SelCanvases()) // hanya tampilan yang bergeser: X dan Y stiker baru berubah saat dilepas
            foreach (var el in cv.Children.OfType<FrameworkElement>())
                if (el.Tag is Placed p && sels.Contains(p)) el.RenderTransform = Nest.Xf(p, 1, 1, p.X + off.X, p.Y + off.Y);
    }

    void Sheets_Up(object s, MouseButtonEventArgs e)
    {
        if (sizing >= 0) { EndResize(); return; }
        if (band != null)
        {
            var box = new Rect(Canvas.GetLeft(band), Canvas.GetTop(band), band.Width, band.Height);
            
            // Hapus band dari canvas yang aktif (jika ada)
            if (selSheet >= 0 && selSheet < canvases.Count) 
                canvases[selSheet].Children.Remove(band);
                
            band = null;
            Sheets.ReleaseMouseCapture();
            
            if (selSheet < 0 || selSheet >= sheets.Count) { Redraw(); return; }
            
            // Pilih stiker yang kotak batasnya beririsan dengan kotak seret.
            foreach (var p in sheets[selSheet])
                if (box.IntersectsWith(new Rect(p.X, p.Y, p.BW, p.BH))) sels.Add(p);
                
            sel = sels.LastOrDefault();
            Redraw();
            return;
        }

        if (drag == null) return;
        TrackDrag();
        var note = drag.Moved ? DropSelection(drag, e) : null;
        drag = null;
        Sheets.ReleaseMouseCapture();
        CheckSel();
        Redraw(note == null ? Summary() : note + "  " + Summary());
        Commit();
    }

    // Lembar tujuan dan mode mengikuti kursor dan tombol Alt; baris status memberi tahu operator.
    void TrackDrag()
    {
        if (drag == null) return;
        drag.ToSheet = Aim(Mouse.GetPosition(canvases[drag.FromSheet])).To;
        drag.Copy = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        altUsed |= drag.Copy;
        if (drag.Moved) Status.Text = Lang.T(drag.Copy ? "DragCopy" : "DragMove", (drag.ToSheet >= 0 ? drag.ToSheet : drag.FromSheet) + 1);
    }

    // Snap magnet: stiker yang dilepas pindah ke posisi kosong terdekat (tidak menabrak, jarak tetap), di lembar lain bila dilepas di atasnya.
    // Alt: salinannya yang ditaruh di sana, stiker asal tetap. Satu saja tidak punya tempat: tidak ada yang berubah. Mengembalikan pesan untuk operator.
    string? DropSelection(DragState d, MouseEventArgs e)
    {
        (d.ToSheet, d.Offset) = Aim(e.GetPosition(canvases[d.FromSheet])); // dari kursor saat dilepas
        string who = SelWho;
        int to = d.ToSheet >= 0 ? d.ToSheet : d.FromSheet;
        if (d.Drop(sheets, sheetH, sheetW, MarginMm, GapMm, HasRegMarks) is not { } placed)
            return d.Copy ? Lang.T("CopyFull", to + 1, who) : d.Away ? Lang.T("SheetFull", to + 1, who) : Lang.T("NoRoom", who);
        if (d.Copy)
        {
            sels.Clear();
            sels.UnionWith(placed);
            sel = placed[^1];
            selSheet = to;
            CountCopies();
            return Lang.T("CopiedTo", who, to + 1);
        }
        if (!d.Away) return null;
        CheckAll(); // lembar asal ikut berubah
        DropEmpty();
        selSheet = sheets.FindIndex(sh => sh.Contains(sel!));
        return Lang.T("MovedTo", who, selSheet + 1);
    }

    // Lembar tujuan dan geseran untuk kursor di koordinat lembar asal (Nest.Aim). Kotak lembar dan tampilan diubah ke koordinat itu; tampilan
    // dihitung karena saat zoom besar lembar bisa berlanjut di bawah panel kanan.
    (int To, Vector Offset) Aim(Point cursor)
    {
        var from = canvases[drag!.FromSheet];
        Rect Box(UIElement e, double w, double h) => new(e.TranslatePoint(new Point(), from), e.TranslatePoint(new Point(w, h), from));
        return Nest.Aim(cursor, dragGrab, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), [.. canvases.Select(c => Box(c, c.Width, c.Height))],
            Box(View, View.ViewportWidth, View.ViewportHeight), drag.FromSheet);
    }

    // Tarikan dibatalkan: dokumen tidak berubah, karena posisi sementara hanya ada di tampilan. Pemanggil menggambar ulang. false = tidak ada yang sedang ditarik.
    bool CancelDrag()
    {
        if (drag == null && sizing < 0 && band == null) return false;
        (band?.Parent as Canvas)?.Children.Remove(band);
        (drag, band, sizing, sizeTip) = (null, null, -1, null);
        Sheets.ReleaseMouseCapture();
        return true;
    }

    // Capture hilang di tengah tarikan (Alt+Tab, dialog, tombol tengah mouse): tanpa ini stiker mengikuti kursor walau tombol sudah dilepas.
    void Sheets_Lost(object s, MouseEventArgs e) { if (CancelDrag()) Redraw(); }

    void ShowHome(bool home)
    {
        HomePage.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        EditorDock.Visibility = home ? Visibility.Collapsed : Visibility.Visible;

        // Matikan AllowDrop di Window saat di Home, nyalakan saat di Editor
        AllowDrop = !home;
    }

    // Tombol ⋮ di baris desain: isinya sama dengan bagian atas menu klik kanan stiker (DesignItems).
    void MoreItem_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { DataContext: Sticker st } btn) return;
        var m = new ContextMenu { PlacementTarget = btn, Placement = PlacementMode.Right };
        DesignItems(m, st);
        m.IsOpen = true;
    }

    void StepCopies_Click(object s, RoutedEventArgs e)
    {
        if (s is not FrameworkElement fe || fe.DataContext is not Sticker st) return;

        int delta = int.TryParse(fe.Tag?.ToString(), out int d) ? d : 1;
        if (delta < 0 && st.Copies <= 1) return; // paling kecil 1; 0 pcs tidak naik saat tombol turun
        int next = st.Copies + delta;

        st.Copies = next;

        // 1) Paksa baris ListBox menampilkan nilai baru segera
        syncingList = true;
        List.Items.Refresh();

        // 2) Kalau stiker ini yang sedang terpilih, sinkronkan kotak qty di panel Pilihan
        if (sel?.S == st && SelCopiesBox != null)
        {
            syncingSel = true;
            SelCopiesBox.Text = st.Copies.ToString();
            syncingSel = false;
        }
        syncingList = false;

        // 3) Simpan langkah undo. Lembar baru berubah saat Susun otomatis, seperti angka yang diketik.
        Commit();
    }

    void HideItem_Click(object s, RoutedEventArgs e)
    {
        // CutsValid dulu: Arrange berhenti bila ada angka salah, dan tanda tersembunyi tidak boleh berubah tanpa lembarnya ikut disusun ulang.
        if (s is not FrameworkElement fe || fe.DataContext is not Sticker st || !CutsValid()) return;
        st.Hidden = !st.Hidden;
        if (st.Hidden && sel?.S == st) ClearSel();
        Arrange();
        List.Items.Refresh();
        Redraw(Lang.T(st.Hidden ? "ItemHidden" : "ItemShown", st.Name) + "  " + Summary());
        Commit();
    }

    void SetCuts(Sticker st, (Cut Kiss, Cut Die, bool Pack)? custom)
    {
        if (st == null || Locked(st)) return;

        if (custom is { } c)
        {
            string? err = Cut.Error(c.Kiss, c.Die, c.Pack);
            if (err != null) { MessageBox.Show(Lang.T(err), App.Brand); return; }
            var n = Loader.Reload(st, c.Kiss, c.Die, BleedMm, pack: c.Pack);
            Replace(st, n);
            n.OwnCut = true;
            Nest.SwapDesign(sheets, st, n);
        }
        else
        {
            var n = Loader.Reload(st, Kiss, Die, BleedMm, pack: false); // pack butuh garis sendiri: kembali ke panel = bukan pack
            Replace(st, n);
            n.OwnCut = false;
            Nest.SwapDesign(sheets, st, n);
        }

        // Simpan referensi desain (Sticker) yang sedang terpilih
        var savedDesigns = sels.Select(p => p.S).ToHashSet();
        var savedMainDesign = sel?.S;

        Arrange(); // Ini akan menghapus seleksi lama (ClearSel) dan membuat objek Placed baru

        // Kembalikan seleksi dengan mencari objek Placed baru berdasarkan desain yang sama
        if (savedDesigns.Count > 0)
        {
            sels.Clear();
            var allNewPlaced = sheets.SelectMany(sh => sh).ToList();
            
            foreach (var p in allNewPlaced)
            {
                if (p.S != null && savedDesigns.Contains(p.S))
                    sels.Add(p);
            }
            
            if (savedMainDesign != null)
            {
                sel = allNewPlaced.FirstOrDefault(p => p.S == savedMainDesign);
            }
            
            // Sinkronkan ke UI
            if (sels.Count > 0 && sel != null) {
                syncingList = true;
                List.SelectedItem = sel.S;
                syncingList = false;
            }
        }

        Redraw(Lang.T("CutOptSaved", st.Name) + "  " + Summary());
        Commit();
    }

    void CutOptItem(Sticker st)
    {
        if (Locked(st)) return;
        if (!CutsValid()) return; // seperti Edit garis potong: Simpan menyusun ulang lembar, jadi angka di panel harus benar
        var w = new CutOptWindow(st, Kiss, Die) { Owner = this };
        if (w.ShowDialog() != true) return;
        SetCuts(st, w.Result);
    }
    // Pisah jadi item (permintaan 2026-11-14): desain yang berisi grid item terpisah dipecah menjadi beberapa desain,
    // masing-masing 1 pcs, lalu lembar disusun ulang. Tiap item kemudian disusun sendiri, jadi jarak antar item mengikuti
    // panel Garis potong > Jarak antar stiker. Vektor (PDF/AI/CDR yang ditempel vektor) tidak dipisah.
    void SplitItem(Sticker it)
    {
        if (Locked(it)) return;
        if (!CutsValid()) return;
        List<(byte[] Png, double WidthMm, Point At)> parts;
        Mouse.OverrideCursor = Cursors.Wait;
        try { parts = Loader.Split(it); }
        catch (Exception ex) { Mouse.OverrideCursor = null; MessageBox.Show(ex.Message, App.Brand); return; }
        var cuts = CutsOf(it);
        var made = new List<Sticker>();
        try
        {
            for (int i = 0; i < parts.Count; i++)
            {
                var n = Loader.Load(it.Source, it.Page, parts[i].WidthMm, cuts.Kiss, cuts.Die, edited: parts[i].Png, bleed: BleedMm);
                n.Name = $"{it.Name} #{i + 1}";
                n.OwnCut = it.OwnCut;
                made.Add(n);
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, App.Brand); return; }
        finally { Mouse.OverrideCursor = null; }

        int idx = items.IndexOf(it);
        if (idx < 0) return;
        // Semua salinan desain asal yang sudah terpasang (per lembar), untuk menaruh item di tempat yang sama.
        var where = sheets.Select((sh, sheet) => sh.Where(p => p.S == it).Select(p => (sheet, p.X, p.Y, p.Rot)).ToList()).SelectMany(x => x).ToList();

        syncingList = true;
        items.RemoveAt(idx);
        for (int i = 0; i < made.Count; i++) items.Insert(idx + i, made[i]);
        syncingList = false;
        foreach (var sh in sheets) sh.RemoveAll(p => p.S == it);
        clip = [.. clip.Where(c => c.S != it)];
        ClearSel();

        // Taruh tiap item di posisi semula: pojok kiri-atas artwork item = pojok kiri-atas artwork desain asal + offset item.
        // Hanya untuk salinan yang tidak diputar (Rot 0); salinan terputar jarang untuk file yang baru diimport.
        bool placed = false;
        foreach (var (sheet, px, py, rot) in where)
        {
            if (rot != 0) continue;
            for (int i = 0; i < made.Count; i++)
            {
                var n = made[i];
                double bx = px + it.Off + parts[i].At.X - n.Off, by = py + it.Off + parts[i].At.Y - n.Off;
                sheets[sheet].Add(new Placed { S = n, X = bx, Y = by, Rot = 0 });
            }
            placed = true;
        }

        if (placed)
        {
            CountCopies();
            CheckAll();
            Redraw(Lang.T("SplitDone", it.Name, made.Count) + "  " + Summary());
            Commit();
        }
        else
        {
            // Tidak ada salinan Rot 0 (mis. desain tersembunyi atau semua terputar): susun ulang seperti biasa.
            Arrange();
            Redraw(Lang.T("SplitDone", it.Name, made.Count));
        }
    }

    void Duplicate_Click(object s, RoutedEventArgs e) => DuplicateSel();
    void SelectAll_Click(object s, RoutedEventArgs e) => SelectAll();

    // Ctrl+A atau menu Edit (audit 2026-11-09, G8): semua stiker di lembar yang terakhir diklik.
    void SelectAll()
    {
        if (sheets.Count == 0) return;
        selSheet = Math.Clamp(selSheet, 0, sheets.Count - 1);
        sels.Clear();
        sels.UnionWith(sheets[selSheet]);
        sel = sheets[selSheet].LastOrDefault();
        Redraw(Lang.T("NSelected", sels.Count));
    }

    // Klik kanan di kanvas (audit 2026-11-09, G1): menu aksi yang sudah ada, untuk stiker di bawah kursor atau untuk lembarnya bila kosong.
    // Stiker yang belum terpilih dipilih dulu; pilihan banyak tetap bila stiker itu termasuk di dalamnya. Tombol kanan tidak dipakai untuk hal lain di kanvas.
    void Sheets_RightUp(object s, MouseButtonEventArgs e)
    {
        if (drag != null || sizing >= 0 || band != null) return;
        Placed? hit = null;
        Canvas? sheet = null;
        for (var d = e.OriginalSource as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
        {
            if (hit == null && d is FrameworkElement { Tag: Placed p }) hit = p;
            if (d is Canvas { Tag: int }) { sheet = (Canvas)d; break; }
        }
        if (sheet == null || !canvases.Contains(sheet)) return;
        selSheet = (int)sheet.Tag;
        if (hit == null) ClearSel();
        else if (!sels.Contains(hit)) SelectOne(hit);
        else sel = hit;
        Redraw();
        var menu = SheetMenu(hit != null);
        menu.PlacementTarget = Sheets;
        menu.IsOpen = true;
        e.Handled = true;
    }

    // Isi menu klik kanan: stiker terpilih, atau lembar selSheet. Setiap item memanggil method yang sama dengan tombol, menu, dan shortcut-nya.
    ContextMenu SheetMenu(bool onSticker)
    {
        var m = new ContextMenu();
        if (onSticker && sel?.S is Sticker st)
        {
            DesignItems(m, st);
            m.Items.Add(new Separator());
            AddItem(m, "RotSel", RotateSel, keys: "R");
            AddItem(m, "DupSel", DuplicateSel, keys: "Ctrl+D");
            AddItem(m, "CopySel", CopySel, keys: "Ctrl+C");
            AddItem(m, "DelSel", DeleteSel, keys: "Del");
        }
        else
        {
            AddItem(m, "PasteSel", Paste, clipSheet >= 0, "Ctrl+V");
            AddItem(m, "DupThisSheet", () => DuplicateSheet(selSheet), sheets[selSheet].Count > 0);
            AddItem(m, "GroupSheet", () => GroupSheet(selSheet), sheets[selSheet].Count > 0);
            m.Items.Add(new Separator());
            AddItem(m, "Compact", () => Compact_Click(this, new RoutedEventArgs()));
            AddItem(m, "Nest", Arrange, keys: "Ctrl+L");
            AddItem(m, "Fit", Fit, keys: "Ctrl+0");
        }
        return m;
    }

    // Aksi untuk satu desain: dipakai tombol ⋮ dan klik kanan stiker, supaya keduanya tidak berbeda (tinjauan 2026-12-15).
    void DesignItems(ContextMenu m, Sticker st)
    {
        bool plain = st.Group == null, split = plain && Loader.CanSplit(st); // grup tidak bisa diedit
        string? locked = plain ? null : "GroupLocked";
        AddItem(m, "CutEdit", () => CutItem(st), plain, tip: locked, glyph: "\xE70F");
        AddItem(m, "CutOpt", () => CutOptItem(st), plain, tip: locked, glyph: "\xE713");
        AddItem(m, "Clean", () => Clean(st), st.CanClean, tip: locked ?? (st.CanClean ? "CleanTip" : "CleanVector"), glyph: "\xE75C");
        AddItem(m, "Split", () => SplitItem(st), split, tip: locked ?? (split ? "SplitTip" : "SplitVector"), glyph: "\xE8B9");
    }

    void AddItem(ContextMenu m, string key, Action act, bool on = true, string keys = "", string? tip = null, string? glyph = null)
    {
        var item = new MenuItem { Header = Lang.T(key), InputGestureText = keys, IsEnabled = on };
        if (glyph != null) item.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13 };
        if (tip != null) { item.ToolTip = Lang.T(tip); ToolTipService.SetShowOnDisabled(item, true); } // alasan menu mati tetap terbaca
        item.Click += (_, _) => { m.IsOpen = false; act(); }; // tutup dulu: editor dan Rapikan membuka jendela dialog
        m.Items.Add(item);
    }

    void CleanSel_Click(object s, RoutedEventArgs e)
    {
        if (sel?.S is Sticker st) Clean(st);
    }

    void CutSel_Click(object s, RoutedEventArgs e)
    {
        if (sel?.S is Sticker st) CutItem(st);
    }

    void SelCopies_Changed(object s, TextChangedEventArgs e)
    {
        if (restoring || syncingList || syncingSel || sel == null) return; // Tambah syncingSel
        if (int.TryParse(SelCopiesBox.Text, out int newCopies) && newCopies > 0 && sel.S.Copies != newCopies)
        {
            sel.S.Copies = newCopies;
            syncingList = true;
            List.Items.Refresh();
            Redraw();
            syncingList = false;
        }
    }
    
    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingList || restoring) return; // Abaikan jika sedang sinkronisasi

        if (List.SelectedItem is Sticker st)
        {
            // Jika desain ini sudah ada di dalam sels (multi-select), jangan ganggu.
            if (sels.Any(p => p.S == st)) return;

            // Cari salinan pertama dari desain ini di kanvas
            var target = sheets.SelectMany(x => x).FirstOrDefault(p => p.S == st);
            
            if (target != null)
            {
                SelectOne(target);
                selSheet = sheets.FindIndex(sh => sh.Contains(target));
                Redraw();
            }
            else
            {
                ClearSel();
                Redraw();
            }
        }
        else if (List.SelectedItem == null)
        {
            if (sels.Count > 0) { ClearSel(); Redraw(); }
        }
    }

    // Kotak pcs di daftar dan di panel Pilihan: angka ketikan jadi satu langkah Urungkan saat kotaknya ditinggalkan, seperti tombol ▲▼.
    void Copies_Done(object s, RoutedEventArgs e)
    {
        if (sel != null) Redraw();
        Commit();
    }

    void SelBox_Typed(object s, TextChangedEventArgs e) { if (!syncingSel) typedBox = (TextBox)s; }

    // Lebar dan tinggi di panel Pilihan: hanya stiker terpilih yang berubah, seperti titik pojok (keputusan user 2026-11-07). Pojok kiri-atas tetap.
    // Kunci rasio menyala: sisi lainnya ikut sebanding. Dilepas (rasio bebas): sisi lainnya tetap.
    // Hanya angka yang diketik yang diterapkan, walaupun sama dengan yang tampil: itu menyamakan semua stiker terpilih.
    void SelSize_LostFocus(object s, RoutedEventArgs e)
    {
        if (typedBox != SelSizeBox || sel == null || MmText.Parse(SelSizeBox.Text) is not { } w || w <= 0 || sels.Any(p => Locked(p.S))) return;
        typedBox = null;
        bool free = LockRatio.IsChecked != true;
        var picked = sels.Where(p => Math.Abs(p.S.ArtW - w) >= 0.05).ToList();
        if (picked.Count > 0) ResizeSel(picked, d => (w, free ? d.ArtH : d.ArtH * w / d.ArtW), p => new Point(p.X, p.Y));
    }

    void SelHeight_LostFocus(object s, RoutedEventArgs e)
    {
        if (typedBox != SelHeightBox || sel == null || MmText.Parse(SelHeightBox.Text) is not { } h || h <= 0 || sels.Any(p => Locked(p.S))) return;
        typedBox = null;
        bool free = LockRatio.IsChecked != true;
        var picked = sels.Where(p => Math.Abs(p.S.ArtH - h) >= 0.05).ToList();
        if (picked.Count > 0) ResizeSel(picked, d => (free ? d.ArtW : d.ArtW * h / d.ArtH, h), p => new Point(p.X, p.Y));
    }

    // Panel Opsi Garis Potong: saat "ikuti panel" dicentang, kotak custom dinonaktifkan dan disembunyikan.
    void SyncCutOptPanel()
    {
        // PAGAR PENGAMAN: Hanya cek elemen yang memang ada di XAML
        if (OwnFollowBox == null || OwnKissOn == null || OwnDieOn == null) return;
        
        bool follow = OwnFollowBox.IsChecked == true;
        var vis = follow ? Visibility.Collapsed : Visibility.Visible;

        OwnKissOn.Visibility = vis;
        if (KissGrid != null) KissGrid.Visibility = vis;
        
        OwnDieOn.Visibility = vis;
        if (DieGrid != null) DieGrid.Visibility = vis;

        OwnKissOff.IsEnabled = !follow;
        OwnKissSm.IsEnabled = !follow;
        OwnDieOff.IsEnabled = !follow;
        OwnDieSm.IsEnabled = !follow;
    }

    void OwnFollow_Changed(object s, RoutedEventArgs e)
    {
        SyncCutOptPanel();
        
        if (restoring || syncingSel || sel?.S is not Sticker st) return;
        
        if (OwnFollowBox.IsChecked == true)
        {
            SetCuts(st, null); // Panggil SetCuts untuk balik ke global
        }
        else
        {
            OwnCuts_Changed(s, e); // Terapkan custom
        }
    }

    void OwnCuts_Changed(object s, RoutedEventArgs e)
    {
        if (restoring || syncingSel || sel?.S is not Sticker st) return;
        if (OwnFollowBox.IsChecked == true) return; 

        if (OwnKissOff == null || OwnDieOff == null) return;
        // Salah ketik tidak diam-diam menjadi 0, sama dengan panel Garis potong.
        if (new[] { OwnKissOff, OwnKissSm, OwnDieOff, OwnDieSm }.FirstOrDefault(b => MmText.Parse(b.Text) is not >= 0) is { } bad)
        {
            Redraw(Lang.T("BadNumber", bad.Text, MmText.Show(0), MmText.Show(5000), Units.Name));
            return;
        }

        // Kotak menampilkan angka yang dibulatkan (mis. inci). Teks yang tidak diubah tetap memakai nilai aslinya.
        var now = CutsOf(st);
        double Val(TextBox b, double v) => b.Text == F(v) ? v : ParseD(b.Text);
        var kiss = new Cut(OwnKissOn.IsChecked == true, Val(OwnKissOff, now.Kiss.Off), Val(OwnKissSm, now.Kiss.Smooth));
        var die  = new Cut(OwnDieOn.IsChecked  == true, Val(OwnDieOff, now.Die.Off),   Val(OwnDieSm, now.Die.Smooth));
        // Fokus pindah tanpa perubahan: jangan muat ulang dan susun ulang lembar. "Ikuti panel" yang baru dilepas tetap jadi garis sendiri.
        if (st.OwnCut && kiss == st.LoadedKiss && die == st.LoadedDie) return;

        // Gunakan st yang sudah divalidasi di atas
        if (Cut.Error(kiss, die, st.Pack) is { } err)
        {
            Redraw(Lang.T(err));
            return;
        }

        SetCuts(st, (kiss, die, st.Pack));
    }
}
