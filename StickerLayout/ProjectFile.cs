using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace StickerLayout;

// Isi satu proyek: daftar desain, lembar, dan pengaturan panel. Teks pengaturan ditulis dalam satuan Unit (Units.Index).
// Origin: hanya di file sesi (Session), alamat proyek yang sedang dikerjakan saat sesi ditulis.
public sealed record Project(int Unit, int Cross, string CrossMm, string[] Settings, double SheetW, List<double> SheetH, int TooBig,
    List<Sticker> Items, List<List<Placed>> Sheets, string? Origin = null);

// File proyek (simpan pekerjaan, permintaan user 2026-12-23): zip berisi project.json dan artwork tiap desain (PDF atau gambar), jadi file asli
// boleh dipindah, diubah, atau dihapus sesudahnya. Garis potong tidak disimpan: dihitung ulang Loader.Load dari artwork dan pengaturan yang sama.
public static class ProjectFile
{
    public const string Ext = ".printech";
    const int Version = 1;
    const int SettingsCount = 15; // MainWindow.Settings
    const double MaxPaper = 5000; // sama dengan batas kotak angka (MainWindow.D)
    const string Manifest = "project.json";

    sealed record Pos(int S, double X, double Y, int Rot);
    // Pdf atau Image: nama entri artwork di zip. Svg: versi file SVG/CDR asal (Sticker.SvgStamp). Group: isi grup, GroupH: tinggi lembarnya.
    sealed record Design(string Name, int Copies, bool Hidden, bool OwnCut, double WidthMm, double LoadedW, string Source, int Page, string? Pdf, string? Image,
        long[]? Svg, Cut Kiss, Cut Die, double Bleed, double StretchY, List<Node[]>? ManualKiss, List<Node[]>? ManualDie, SmartPick? Smart,
        CutShape Shape, CutShape DieShape, bool Pack, Cmyk? Border, List<Pos>? Group, double GroupH);
    sealed record Data(int Version, int Unit, int Cross, string CrossMm, string[] Settings, double SheetW, List<double> SheetH, int TooBig,
        List<Design> Designs, List<int> Items, List<List<Pos>> Sheets, string? Origin = null);

    static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };

    public static bool Is(string path) => Path.GetExtension(path).Equals(Ext, StringComparison.OrdinalIgnoreCase);

    // Ditulis ke file sementara di folder yang sama, lalu ditukar: disk penuh atau aplikasi mati di tengah jalan tidak merusak proyek lama.
    public static void Save(string path, Project p) => Prepare(path, p)();

    // Isi proyek dibaca sekarang (thread tampilan). Penulisan filenya, yang lama untuk artwork besar, ada di hasil method ini dan boleh jalan di thread lain.
    public static Action Prepare(string path, Project p)
    {
        var write = Pack(p);
        return () => Replace(path, write);
    }

    static void Replace(string path, Action<ZipArchive> write)
    {
        var tmp = path + ".tmp";
        try
        {
            using (var file = File.Create(tmp))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true)) write(zip);
                file.Flush(true); // sampai ke disk sebelum ditukar: mati listrik tidak menyisakan file kosong
            }
            File.Move(tmp, path, true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    static Action<ZipArchive> Pack(Project p)
    {
        var designs = new List<Design>();
        var index = new Dictionary<Sticker, int>();
        var files = new List<(string Name, Func<Stream> Open)>();
        var art = new Dictionary<object, string>(); // salinan PDF (path) atau gambar (byte[], per referensi) yang dipakai beberapa desain ditulis sekali

        string Entry(object key, string ext, Func<Stream> open)
        {
            if (art.TryGetValue(key, out var name)) return name;
            art[key] = name = $"art/{art.Count}{ext}";
            files.Add((name, open));
            return name;
        }
        List<Pos> Positions(List<Placed> ps) => [.. ps.Select(q => new Pos(Index(q.S), q.X, q.Y, q.Rot))];
        // Isi grup ditulis sebelum grupnya, jadi saat dibaca setiap desain hanya menunjuk ke desain sebelumnya.
        int Index(Sticker s)
        {
            if (index.TryGetValue(s, out int at)) return at;
            var group = s.Group == null ? null : Positions(s.Group);
            string? pdf = s.Pdf == null ? null : Entry(s.Pdf, ".pdf", () => File.OpenRead(s.Pdf)); // salinan milik aplikasi (App.Temp), isinya tidak berubah
            var raster = s.Edited ?? s.Raster;
            string? image = pdf != null || group != null ? null : Entry(raster, ".img", () => new MemoryStream(raster));
            long[]? svg = s.Edited == null && s.SvgStamp is { } v ? [v.Item1.Ticks, v.Item2] : null;
            designs.Add(new Design(s.Name, s.Copies, s.Hidden, s.OwnCut, s.WidthMm, s.LoadedW, s.Source, s.Page, pdf, image, svg, s.LoadedKiss, s.LoadedDie,
                s.LoadedBleed, s.StretchY, s.ManualKiss, s.ManualDie, s.Smart, s.Shape, s.DieShape, s.Pack, s.Border, group, s.ArtH));
            return index[s] = designs.Count - 1;
        }

        var items = p.Items.Select(Index).ToList();
        var sheets = p.Sheets.Select(Positions).ToList();
        var json = JsonSerializer.SerializeToUtf8Bytes(new Data(Version, p.Unit, p.Cross, p.CrossMm, p.Settings, p.SheetW, p.SheetH, p.TooBig, designs, items, sheets, p.Origin), Json);
        return zip =>
        {
            foreach (var (name, open) in files.Append((Manifest, () => new MemoryStream(json))))
            {
                using var from = open();
                using var to = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                from.CopyTo(to);
            }
        };
    }

    // Seluruh proyek dibaca dan diperiksa dulu; gagal = exception, dan pekerjaan yang sedang terbuka tidak tersentuh.
    public static Project Load(string path)
    {
        using var file = File.OpenRead(path);
        Data d;
        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            using (var json = zip.GetEntry(Manifest)!.Open()) d = JsonSerializer.Deserialize<Data>(json, Json)!;
            if (d.Version <= Version) return Read(zip, d);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or IOException or UnauthorizedAccessException)) { throw new InvalidDataException(Lang.T("BadProject"), ex); }
        throw new NotSupportedException(Lang.T("NewerProject"));
    }

    static Project Read(ZipArchive zip, Data d)
    {
        // File proyek bisa datang dari orang lain: angka di luar batas aplikasi ditolak, supaya tidak membekukan atau menghabiskan memori.
        static void Need(bool ok) { if (!ok) throw new InvalidDataException(); }
        static void CutOk(Cut c) => Need(c.Off >= 0 && c.Smooth >= 0 && c.Off + c.Smooth <= Cut.MaxMm);
        Need(d.Unit >= 0 && d.Unit < Units.All.Length && d.Cross is >= 0 and <= 2 && d.Settings.Length == SettingsCount && d.Sheets.Count == d.SheetH.Count
            && d.SheetW is >= 0 and <= MaxPaper && d.SheetH.All(h => h is > 0 and <= MaxPaper));

        var pdfs = new Dictionary<string, string>();
        var images = new Dictionary<string, byte[]>();
        string Pdf(string name)
        {
            if (pdfs.TryGetValue(name, out var copy)) return copy;
            Directory.CreateDirectory(App.Temp);
            copy = Path.Combine(App.Temp, Guid.NewGuid() + ".pdf"); // nama entri tidak dipakai sebagai path
            using var from = zip.GetEntry(name)!.Open();
            using var to = File.Create(copy);
            from.CopyTo(to);
            return pdfs[name] = copy;
        }
        byte[] Image(string name)
        {
            if (images.TryGetValue(name, out var b)) return b;
            using var from = zip.GetEntry(name)!.Open();
            using var ms = new MemoryStream();
            from.CopyTo(ms);
            return images[name] = ms.ToArray();
        }

        var all = new List<Sticker>();
        List<Placed> Place(List<Pos> ps) => [.. ps.Select(q =>
        {
            Need(q.Rot is 0 or 90 or 180 or 270 && Math.Abs(q.X) <= 2 * MaxPaper && Math.Abs(q.Y) <= 2 * MaxPaper);
            return new Placed { S = all[q.S], X = q.X, Y = q.Y, Rot = q.Rot };
        })];
        foreach (var x in d.Designs)
        {
            Need(x.LoadedW is > 0 and <= MaxPaper && x.StretchY > 0);
            Sticker s;
            if (x.Group != null)
            {
                Need(x.GroupH is > 0 and <= MaxPaper);
                s = Loader.GroupOf(Place(x.Group), x.LoadedW, x.GroupH, x.Name);
            }
            else
            {
                CutOk(x.Kiss);
                CutOk(x.Die);
                s = Loader.Load(x.Source, x.Page, x.LoadedW, x.Kiss, x.Die, edited: x.Pdf == null ? Image(x.Image!) : null, bleed: x.Bleed,
                    loadedPdf: x.Pdf == null ? null : Pdf(x.Pdf), manualKiss: x.ManualKiss, manualDie: x.ManualDie, shape: x.Shape, border: x.Border,
                    dieShape: x.DieShape, stretchY: x.StretchY, smart: x.Smart, pack: x.Pack);
                // SVG yang file aslinya masih sama digambar ulang dari file itu saat lebarnya diubah, supaya tetap tajam (Sticker.Frozen). Path jaringan (\\)
                // dari file proyek tidak dibuka; gambar yang tersimpan tetap dipakai.
                if (x.Svg is [var ticks, var size] && !x.Source.StartsWith(@"\\", StringComparison.Ordinal) && !x.Source.StartsWith("//", StringComparison.Ordinal))
                    (s.Edited, s.SvgStamp) = (null, (new DateTime(ticks, DateTimeKind.Utc), size));
            }
            (s.Name, s.Copies, s.Hidden, s.OwnCut, s.WidthMm) = (x.Name, x.Copies, x.Hidden, x.OwnCut, x.WidthMm);
            all.Add(s);
        }
        return new Project(d.Unit, d.Cross, d.CrossMm, d.Settings, d.SheetW, d.SheetH, d.TooBig, [.. d.Items.Select(i => all[i])], [.. d.Sheets.Select(Place)], d.Origin);
    }
}

// Sesi (permintaan user 2026-12-23): salinan otomatis pekerjaan yang belum disimpan, supaya crash atau mati listrik tidak menghilangkannya.
// Satu file per proses di folder data pengguna Windows; dihapus begitu pekerjaan disimpan atau aplikasi ditutup biasa. File yang masih ada tanpa
// proses pemiliknya berarti aplikasi berhenti tidak wajar.
public static class Session
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), App.Brand, "Sesi");
    static readonly string Last = Path.Combine(Dir, "terakhir.txt");
    // Waktu di belakang nomor proses: nomor yang dipakai ulang Windows tidak menimpa sesi lama.
    public static readonly string Own = Path.Combine(Dir, $"{Environment.ProcessId}-{DateTime.Now.Ticks}{ProjectFile.Ext}");

    static bool DiskError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    public static Action Prepare(Project p)
    {
        Directory.CreateDirectory(Dir);
        return ProjectFile.Prepare(Own, p);
    }

    public static void Drop() { try { File.Delete(Own); } catch (Exception ex) when (DiskError(ex)) { } }

    // Ambil alih sesi terbaru yang ditinggalkan (menjadi Own, jadi tidak ditawarkan juga oleh jendela Printech lain). null = tidak ada.
    public static string? Claim()
    {
        try
        {
            if (!Directory.Exists(Dir)) return null;
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            var alive = System.Diagnostics.Process.GetProcessesByName(me.ProcessName).Select(p => p.Id).Where(id => id != me.Id).Select(id => $"{id}").ToHashSet();
            var left = new DirectoryInfo(Dir).GetFiles().Where(f => f.FullName != Last && !alive.Contains(f.Name.Split('-')[0])).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var f in left)
                try
                {
                    if (!ProjectFile.Is(f.Name)) { f.Delete(); continue; } // .tmp: berhenti di tengah penulisan
                    File.Move(f.FullName, Own);
                    return Own;
                }
                catch (Exception ex) when (DiskError(ex)) { } // sudah diambil jendela lain
        }
        catch (Exception ex) when (DiskError(ex)) { }
        return null;
    }

    // Sesi yang gagal dibuka (misalnya disk penuh) dikembalikan, supaya ditawarkan lagi saat aplikasi dibuka berikutnya.
    public static void Release() { try { File.Move(Own, Path.Combine(Dir, $"0-{DateTime.Now.Ticks}{ProjectFile.Ext}")); } catch (Exception ex) when (DiskError(ex)) { } }

    // Proyek yang terakhir disimpan atau dibuka, untuk tombol Lanjutkan di halaman sambutan.
    public static string? LastProject
    {
        get { try { return File.ReadAllText(Last) is var path && File.Exists(path) ? path : null; } catch (Exception ex) when (DiskError(ex)) { return null; } }
        set { try { Directory.CreateDirectory(Dir); File.WriteAllText(Last, value); } catch (Exception ex) when (DiskError(ex)) { } }
    }
}
